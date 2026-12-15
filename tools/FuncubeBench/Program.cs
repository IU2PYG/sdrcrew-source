using System.Numerics;
using SDRCrew.Web.Services.Satellite;
if (args[0] == "--iq")
{
    // IQ path test: the audio of a SatNOGS recording is turned into a 2.048 MS/s 8-bit IQ stream (carrier at +300 Hz), as the dongle would deliver it
    var wavb = File.ReadAllBytes(args[1]); var fcA = double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
    var r0 = BitConverter.ToInt32(wavb, 24); var o0 = 12; while (System.Text.Encoding.ASCII.GetString(wavb, o0, 4) != "data") o0 += 8 + BitConverter.ToInt32(wavb, o0 + 4); o0 += 8;
    var n0 = (wavb.Length - o0) / 2; var secs = args.Length > 4 ? int.Parse(args[4]) : 120; n0 = Math.Min(n0, r0 * secs);
    const int Fs = 2_048_000; var iqRx = new FuncubeIqReceiver(Fs); var got = new List<byte[]>(); var truthIq = new HashSet<string>();
    if (args.Length > 3) foreach (var f in Directory.GetFiles(args[3])) truthIq.Add(Convert.ToHexString(File.ReadAllBytes(f)));
    iqRx.FrameDecoded += (fr, c) => got.Add(fr);
    var total = (long)n0 * Fs / r0; var blk = 65536; var bufIq = new byte[blk * 2]; long pos = 0; double ph = 0; var rnd = new Random(1);
    double cs(double v) => v;
    while (pos < total)
    {
        var m = (int)Math.Min(blk, total - pos);
        for (var k = 0; k < m; k++)
        {
            var t = (pos + k) / (double)Fs; var x = (pos + k) * (double)r0 / Fs; var i0 = (int)x; var fr = x - i0;
            double a0 = BitConverter.ToInt16(wavb, o0 + 2 * i0) / 32768.0, a1 = i0 + 1 < n0 ? BitConverter.ToInt16(wavb, o0 + 2 * (i0 + 1)) / 32768.0 : a0;
            var a = (a0 + (a1 - a0) * fr) * 25;
            var ang = -2 * Math.PI * fcA * t + 2 * Math.PI * 300 * t;
            var iv = a * Math.Cos(ang) + (rnd.NextDouble() - 0.5) * 0.02; var qv = a * Math.Sin(ang) + (rnd.NextDouble() - 0.5) * 0.02;
            bufIq[2 * k] = (byte)Math.Clamp(Math.Round(iv * 127.5 + 127.5), 0, 255); bufIq[2 * k + 1] = (byte)Math.Clamp(Math.Round(qv * 127.5 + 127.5), 0, 255);
        }
        iqRx.ProcessIq(bufIq, m); pos += m;
    }
    var distinct = got.Select(Convert.ToHexString).Distinct().ToList();
    Console.WriteLine($"IQ path: {got.Count} frames ({distinct.Count} distinct){(truthIq.Count > 0 ? ", equal to SatNOGS: " + distinct.Count(truthIq.Contains) : "")}, symbols {iqRx.Symbols}");
    return;
}

// FuncubeBench file.wav carrierHz [framesFolder]  - real audio WAV (16 bit mono) holding the FUNcube BPSK on a subcarrier
var wav = args[0]; var fc = double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
var truth = new HashSet<string>();
if (args.Length > 2) foreach (var f in Directory.GetFiles(args[2])) truth.Add(Convert.ToHexString(File.ReadAllBytes(f)));
var b = File.ReadAllBytes(wav); var rate = BitConverter.ToInt32(b, 24);
var off = 12; while (off + 8 < b.Length && System.Text.Encoding.ASCII.GetString(b, off, 4) != "data") off += 8 + BitConverter.ToInt32(b, off + 4);
off += 8; var n = (b.Length - off) / 2;
var dec = new FuncubeDecoder(rate, fc); dec.Log = Console.WriteLine;
var col = new FuncubeTelemetry.Collector(); var shown = 0;
col.OnWholeOrbit = (id, w) => { Console.WriteLine($"== Orbita intera ({id}): {w.Count} campioni"); foreach (var x in w.Take(3).Concat(w.TakeLast(2))) Console.WriteLine($"   telaio nero {x.BlackChassis:F1} argento {x.SilverChassis:F1} °C · pannello nero {x.BlackPanel:F1} argento {x.SilverPanel:F1} · X+ {x.XpTemp:F1} · batteria {x.BatterymV} mV · sistema {x.SystemmA} mA · pannelli {x.PhotoCurrentmA} mA"); };
col.OnHighRes = (id, h) => { Console.WriteLine($"== Alta risoluzione ({id}): {h.Count} campioni"); foreach (var x in h.Take(4)) Console.WriteLine($"   sole X+ {x.SunXp} Y+ {x.SunYp} Y- {x.SunYm} Z+ {x.SunZp} Z- {x.SunZm} · corrente {x.PhotoCurrentmA} mA · batteria {x.BatterymV} mV"); };
var seen = new HashSet<string>(); var good = 0; var matched = 0;
dec.OnFrame = (fr, c) =>
{
    var h = Convert.ToHexString(fr); good++; var m = truth.Contains(h); if (m) matched++; seen.Add(h);
    col.Add(fr); if (shown++ < 3) foreach (var l in FuncubeTelemetry.Describe(fr)) Console.WriteLine("   " + l);
    Console.WriteLine($"frame {good}: corrected {c} bytes{(truth.Count > 0 ? (m ? ", equals a SatNOGS frame" : ", NOT in SatNOGS list") : "")}  {System.Text.Encoding.ASCII.GetString(fr.Select(x => x >= 32 && x < 127 ? x : (byte)'.').ToArray(), 8, 40)}");
};
var buf = new Complex[4800];
for (var i = 0; i < n; i += buf.Length)
{
    var m = Math.Min(buf.Length, n - i);
    for (var k = 0; k < m; k++) buf[k] = BitConverter.ToInt16(b, off + 2 * (i + k)) / 32768.0;
    dec.Push(buf.AsSpan(0, m));
}
Console.WriteLine($"symbols {dec.Symbols}, sync attempts {dec.Attempts}, frames {dec.Frames} ({seen.Count} distinct), equal to SatNOGS: {matched}");

if (args.Length > 2)
{
    Console.WriteLine("--- telemetria dai frame di riferimento SatNOGS (tutti i 54)");
    var c2 = new FuncubeTelemetry.Collector { OnWholeOrbit = col.OnWholeOrbit, OnHighRes = col.OnHighRes };
    foreach (var f in Directory.GetFiles(args[2]).OrderBy(x => x)) c2.Add(File.ReadAllBytes(f));
}
