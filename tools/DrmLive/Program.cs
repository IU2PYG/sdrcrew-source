// Live DRM check with the real dongle (same chain as DrmEngine): tunes the dongle, records the 48 kS/s IQ to a WAV and runs the native receiver on it.
//   dotnet run -c Release --project tools/DrmLive -- <freqKHz> <seconds> <out.wav> [directSampling 0|1|2 = Q] [gainTenthsDb|auto] [device] [ppm]
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Dsp;
using SDRCrew.Web.Services.Drm;

var freqKhz = double.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture); var seconds = int.Parse(args[1]); var outPath = args[2];
var direct = args.Length > 3 ? int.Parse(args[3]) : 2; var gain = args.Length > 4 ? args[4] : "auto"; var device = args.Length > 5 ? int.Parse(args[5]) : 0; var ppm = args.Length > 6 ? int.Parse(args[6]) : 0;
const int hubRate = 240_000, nativeRate = 48000; const double offset = 100_000;

void Send(NetworkStream s, byte cmd, long p) { var b = new byte[5]; b[0] = cmd; var u = (uint)p; b[1] = (byte)(u >> 24); b[2] = (byte)(u >> 16); b[3] = (byte)(u >> 8); b[4] = (byte)u; s.Write(b, 0, 5); }
void ReadExact(NetworkStream s, byte[] b, int n) { var o = 0; while (o < n) { var r = s.Read(b, o, n - o); if (r == 0) throw new EndOfStreamException(); o += r; } }

var port = await RtlTcpHub.Instance.EnsureAsync(device);
using var client = new TcpClient(); await client.ConnectAsync(IPAddress.Loopback, port); client.NoDelay = true;
var st = client.GetStream(); ReadExact(st, new byte[12], 12);
Send(st, 0x02, hubRate); Send(st, 0x03, gain == "auto" ? 0 : 1); if (gain != "auto") Send(st, 0x04, int.Parse(gain)); Send(st, 0x08, 1);
Send(st, 0x09, direct); Send(st, 0x05, ppm); Send(st, 0x01, (long)Math.Round(freqKhz * 1000 - offset));

var rx = new DrmReceiver(nativeRate); var pl = new DrmAudioPipeline(rx); var t0 = DateTime.UtcNow;
rx.Log += m => { if (!m.StartsWith("DRM FAC")) Console.WriteLine($"  [{(DateTime.UtcNow - t0).TotalSeconds,5:0}s] {m}"); };
var down = new ChannelDownconverter(hubRate, offset, boxcar: 5, firDecimation: 1, cutoffHz: 6000, taps: 63);
const int frames = 12000; var buf = new byte[frames * 2]; var re = new float[frames / 5 + 4]; var im = new float[re.Length];
var pcm = new MemoryStream(); float peakAll = 0; var total = seconds * nativeRate; var got = 0; var lastReport = 0;
while (got < total)
{
    ReadExact(st, buf, buf.Length); var n = down.Process(buf, frames, re, im); var block = new Complex[n];
    for (var i = 0; i < n; i++) { block[i] = new Complex(re[i], im[i]); var m = Math.Max(Math.Abs(re[i]), Math.Abs(im[i])); if (m > peakAll) peakAll = m; }
    foreach (var c in block) { pcm.Write(BitConverter.GetBytes((short)Math.Clamp(c.Real * 100000, -32768, 32767))); pcm.Write(BitConverter.GetBytes((short)Math.Clamp(c.Imaginary * 100000, -32768, 32767))); }
    rx.Push(block); got += n;
    if (got / nativeRate >= lastReport + 10) { lastReport = got / nativeRate; Console.WriteLine($"{lastReport,4}s peak {peakAll:0.000}  locked {rx.Locked}  mode {rx.Mode}  SNR {rx.SnrDb:0.0} dB  FAC {rx.FacValid}/{rx.FacTotal}  audio units {pl.AudioUnits}  {pl.ServiceLabel}"); peakAll = 0; }
}
RtlTcpHub.Instance.Shutdown(device);
var data = pcm.ToArray(); using (var f = File.Create(outPath))
using (var w = new BinaryWriter(f))
{
    w.Write("RIFF"u8); w.Write(36 + data.Length); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(nativeRate); w.Write(nativeRate * 4); w.Write((short)4); w.Write((short)16); w.Write("data"u8); w.Write(data.Length); w.Write(data);
}
Console.WriteLine($"saved {outPath} ({data.Length / 1024} KB). Result: locked {rx.Locked}, FAC {rx.FacValid}/{rx.FacTotal}, SNR {rx.SnrDb:0.0} dB, audio units {pl.AudioUnits}, text '{pl.Text}'");
Console.WriteLine(rx.Sdc != null ? rx.Sdc.ToString() : "no SDC"); Console.WriteLine(pl.ServiceDetails);
