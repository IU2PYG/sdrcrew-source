// Live digital-voice check with the real dongle, same chain as DigitalVoiceEngine (hub 1.152 Msps, channel 100 kHz away, boxcar 12 + FIR 2 -> 48 kHz):
// runs the native pipeline in real time, reports calls / audio / gaps, and writes the FM-demodulated channel (<out>_fm.wav) and the raw baseband (<out>_bb.wav)
// so the same signal can be given to dsd-neo.   dotnet run -c Release --project tools/DvLive -- <freqMHz> <seconds> <outPrefix> [gain dB, 0=auto] [device] [ppm]
using System.Net;
using System.Net.Sockets;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Dsp;
using SDRCrew.Web.Services.DigitalVoice;

if (args[0] == "sweep")
{
    // sweep <startMHz> <endMHz> <stepKHz> <gain> <ppm> <minutes>: the app's own frequency sweep on the real dongle, with what it says, until one round is done or the time is up
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    var scan = new DvFrequencySweepScanner(new EventBroadcaster(), new DmrUserDirectory());
    var clock = System.Diagnostics.Stopwatch.StartNew(); var done = new ManualResetEventSlim();
    void Say(string m) => Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0} s  {m}");
    scan.StatusChanged += m => Say(m); scan.Tuning += hz => Say($"ascolto {hz / 1e6:0.0000}");
    scan.ProgressChanged += (hz, _, text) => Say($"SENTITO {hz / 1e6:0.0000}: {text}");
    scan.RoundCompleted += () => Say("giro completo"); scan.Failed += m => { Say("errore: " + m); done.Set(); };
    scan.Start(0, (long)(double.Parse(args[1], inv) * 1e6), (long)(double.Parse(args[2], inv) * 1e6), (long)(double.Parse(args[3], inv) * 1e3), int.Parse(args[4]), int.Parse(args[5]));
    done.Wait(TimeSpan.FromMinutes(double.Parse(args[6], inv)));
    scan.Stop(); await Task.Delay(3000);
    foreach (var l in AppLog.GetText().Split('\n').Where(l => l.Contains("sonda") || l.Contains("interrotta"))) Console.WriteLine(l.TrimEnd());
    return;
}

if (args[0] == "replay")
{
    // replay <bb.wav>: the saved 48 kHz baseband through the pipeline, to compare versions of the decoder on the same live capture
    var d = File.ReadAllBytes(args[1]); var rn = (d.Length - 44) / 4; var rre = new float[rn]; var rim = new float[rn];
    for (var i = 0; i < rn; i++) { rre[i] = BitConverter.ToInt16(d, 44 + 4 * i) / 32767f; rim[i] = BitConverter.ToInt16(d, 46 + 4 * i) / 32767f; }
    double rt = 0; var ra = new List<(double t, int n)>(); var rc = new List<string>();
    var rp = new NativeDvPipeline(_ => { }, (sl, t, sr) => { if (sr != 0) rc.Add($"TG {t} SRC {sr}"); }, pcm => ra.Add((rt, pcm.Length)));
    int vs = 0, vv = 0, vcc = 0; var cc = new Dictionary<int, int>();
    var hd = new AmbePlus2DecoderProbe(); var hist = new Dictionary<string, int>();
    rp.Dmr.VoiceBurstReceived += b => { foreach (var f in b.VocoderBits) { hd.Dec.Decode(f); var k = $"cc{(b.ColourCode == 1 ? "1" : b.ColourCode < 0 ? "?" : "x")} st{hd.Dec.LastStatus} e{Math.Min(hd.Dec.LastErrors, 6)}"; hist[k] = hist.GetValueOrDefault(k) + 1; } if (b.Index == 0) vs++; else { vv++; cc[b.ColourCode] = cc.GetValueOrDefault(b.ColourCode) + 1; } };
    for (var o = 0; o + 4800 <= rn; o += 4800) { rt = o / 48000.0; rp.Process(rre.AsSpan(o, 4800), rim.AsSpan(o, 4800)); }
    double rtot = ra.Sum(x => x.n) / 8000.0; var rg = new List<double>(); var re0 = ra.Count > 0 ? ra[0].t + ra[0].n / 8000.0 : 0;
    for (var i = 1; i < ra.Count; i++) { var g = ra[i].t - re0; if (g > 0.02 && g < 1.5) rg.Add(g); re0 = Math.Max(re0, ra[i].t) + ra[i].n / 8000.0; }
    Console.WriteLine("frames by (cc, status, errors): " + string.Join("; ", hist.OrderBy(k => k.Key).Select(k => k.Key + "=" + k.Value)));
    var ccs = string.Join(",", cc.OrderByDescending(k => k.Value).Take(4).Select(k => k.Key + ":" + k.Value));
    Console.WriteLine($"voice superframe syncs {vs}, other voice bursts {vv}, by colour code {ccs}");
    Console.WriteLine($"replay: DMR frames {rp.DmrFrames}, audio {rtot:0.0} s, calls {string.Join("; ", rc.Distinct())}");
    return;
}
var freq = (long)Math.Round(double.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture) * 1e6); var seconds = int.Parse(args[1]); var prefix = args[2];
var gain = args.Length > 3 ? int.Parse(args[3]) : 0; var device = args.Length > 4 ? int.Parse(args[4]) : 0; var ppm = args.Length > 5 ? int.Parse(args[5]) : 0;
const int hubRate = 1_152_000; const double offset = 100_000;
void Send(NetworkStream s, byte cmd, long p) { var b = new byte[5]; b[0] = cmd; var u = (uint)p; b[1] = (byte)(u >> 24); b[2] = (byte)(u >> 16); b[3] = (byte)(u >> 8); b[4] = (byte)u; s.Write(b, 0, 5); }
void ReadExact(NetworkStream s, byte[] b, int n) { var o = 0; while (o < n) { var r = s.Read(b, o, n - o); if (r == 0) throw new EndOfStreamException(); o += r; } }

var port = await RtlTcpHub.Instance.EnsureAsync(device);
using var client = new TcpClient(); await client.ConnectAsync(IPAddress.Loopback, port); client.NoDelay = true;
var st = client.GetStream(); ReadExact(st, new byte[12], 12);
Send(st, 0x02, hubRate); Send(st, 0x03, gain > 0 ? 1 : 0); if (gain > 0) Send(st, 0x04, gain * 10); Send(st, 0x08, 0); Send(st, 0x09, 0); Send(st, 0x05, ppm); Send(st, 0x01, freq - (long)offset);

var t0 = DateTime.UtcNow; var au = new List<(double t, int n)>(); var lines = new Dictionary<string, int>(); var calls = new List<string>();
var pipe = new NativeDvPipeline(l => { lock (lines) { var k = l.Length > 70 ? l[..70] : l; lines[k] = lines.GetValueOrDefault(k) + 1; } }, (s, t, sr) => { if (sr != 0) calls.Add($"TG {t} SRC {sr} slot {s}"); }, pcm => au.Add(((DateTime.UtcNow - t0).TotalSeconds, pcm.Length)));
var down = new ChannelDownconverter(hubRate, offset, boxcar: 12, firDecimation: 2, cutoffHz: 7_500, taps: 63);
const int frames = 24_000; var buf = new byte[frames * 2]; var re = new float[frames / 24 + 4]; var im = new float[re.Length];
var fm = new MemoryStream(); var bb = new MemoryStream(); double pre = 0, pim = 0; var total = (long)seconds * hubRate; long got = 0; double levelSum = 0; long levelN = 0;
while (got < total)
{
    ReadExact(st, buf, buf.Length); got += frames;
    for (var i = 0; i < buf.Length; i++) { var v = (buf[i] - 127.5) / 127.5; levelSum += v * v; levelN++; }
    var n = down.Process(buf, frames, re, im);
    for (var i = 0; i < n; i++)
    {
        var d = Math.Atan2(im[i] * pre - re[i] * pim, re[i] * pre + im[i] * pim); pre = re[i]; pim = im[i];
        var s = (short)Math.Clamp(d / (2 * Math.PI) * 48000 / 12000 * 32767, -32767, 32767); fm.WriteByte((byte)(s & 255)); fm.WriteByte((byte)(s >> 8));
        var a = (short)Math.Clamp(re[i] * 32767, -32767, 32767); var b2 = (short)Math.Clamp(im[i] * 32767, -32767, 32767);
        bb.WriteByte((byte)(a & 255)); bb.WriteByte((byte)(a >> 8)); bb.WriteByte((byte)(b2 & 255)); bb.WriteByte((byte)(b2 >> 8));
    }
    pipe.Process(re.AsSpan(0, n), im.AsSpan(0, n));
}
RtlTcpHub.Instance.Shutdown(device);
void Wav(string path, byte[] pcm, int ch) { using var f = File.Create(path); using var w = new BinaryWriter(f); w.Write("RIFF"u8); w.Write(36 + pcm.Length); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)ch); w.Write(48000); w.Write(48000 * 2 * ch); w.Write((short)(2 * ch)); w.Write((short)16); w.Write("data"u8); w.Write(pcm.Length); w.Write(pcm); }
Wav(prefix + "_fm.wav", fm.ToArray(), 1); Wav(prefix + "_bb.wav", bb.ToArray(), 2);
Console.WriteLine($"raw 8-bit rms {Math.Sqrt(levelSum / levelN):0.000} (full scale 1.0)");
double tot = au.Sum(x => x.n) / 8000.0; var gaps = new List<double>(); if (au.Count > 0) { var end = au[0].t + au[0].n / 8000.0; for (var i = 1; i < au.Count; i++) { var g = au[i].t - end; if (g > 0.02 && g < 1.5) gaps.Add(g); end = Math.Max(end, au[i].t) + au[i].n / 8000.0; } }
Console.WriteLine($"ours: DMR frames {pipe.DmrFrames}, D-STAR {pipe.DStarFrames}, P25 {pipe.P25Frames}, NXDN {pipe.NxdnFrames}, YSF {pipe.YsfFrames}; audio {tot:0.0} s; inner gaps {gaps.Count} total {gaps.Sum():0.0} s");
foreach (var c in calls.Distinct().Take(10)) Console.WriteLine("  call " + c);
foreach (var kv in lines.OrderByDescending(k => k.Value).Take(8)) Console.WriteLine($"  {kv.Value,4} x {kv.Key}");

class AmbePlus2DecoderProbe { public SDRCrew.Web.Services.DigitalVoice.Native.AmbePlus2Decoder Dec = new(); }
