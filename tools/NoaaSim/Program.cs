using System.Globalization;
using SDRCrew.Web.Services.Satellite;

// NoaaSim file.raw16 startFrame nFrames esN0Db fsHz out.cu8 [offsetHz=20000]   SIMULATED RADIO LINK: real NOAA-19 HRPT words are re-encoded as Manchester BPSK (665.4 kbit/s) -> noise, carrier offset -> cu8 -> NoaaHrptDemod -> compared.
var inv = CultureInfo.InvariantCulture; var path = args[0]; var start = int.Parse(args[1]); var nf = int.Parse(args[2]); var snr = double.Parse(args[3], inv); var fs = double.Parse(args[4], inv); var outPath = args[5]; var offHz = args.Length > 6 ? double.Parse(args[6], inv) : 20000;
var bytes = File.ReadAllBytes(path); var words = new List<ushort>(); for (var i = start * NoaaHrpt.FrameWords; i + 1 < bytes.Length / 2 && words.Count < nf * NoaaHrpt.FrameWords; i++) words.Add((ushort)((bytes[2 * i] | (bytes[2 * i + 1] << 8)) & 0x3FF));
Console.WriteLine($"parole {words.Count} ({words.Count / NoaaHrpt.FrameWords} frame)");
var bits = new List<int>(); foreach (var w in words) for (var k = 9; k >= 0; k--) bits.Add((w >> k) & 1);
var tb = fs / NoaaHrptDemod.BitRate; var ns = (int)(bits.Count * tb) + 64; var x = new double[ns];
for (var n = 0; n < ns; n++) { var bi = (int)(n / tb); if (bi >= bits.Count) break; var half = (n / tb - bi) < 0.5; var level = bits[bi] == 1 ? 1 : -1; x[n] = half ? level : -level; }
// band-limit the rectangular half bits (moving average of 3 samples twice) so that the spectrum resembles the real transmitter
{ var y = new double[ns]; for (var n = 1; n < ns - 1; n++) y[n] = (x[n - 1] + 2 * x[n] + x[n + 1]) / 4; x = y; }
var es = Math.Pow(10, snr / 10); var sigma = Math.Sqrt(tb / (2 * es)) ; var rnd = new Random(5); double G() { var u1 = 1 - rnd.NextDouble(); var u2 = rnd.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
var raw = new byte[ns * 2]; var scale = 0.25;
for (var k = 0; k < ns; k++) { var rot = System.Numerics.Complex.FromPolarCoordinates(1, 2 * Math.PI * offHz * k / fs + 0.4); var z = x[k] * rot; var a = z.Real + sigma * G(); var b = z.Imaginary + sigma * G(); raw[2 * k] = (byte)Math.Clamp((int)Math.Round(127.5 + a * scale * 127.5 / 1.0), 0, 255); raw[2 * k + 1] = (byte)Math.Clamp((int)Math.Round(127.5 + b * scale * 127.5 / 1.0), 0, 255); }
File.WriteAllBytes(outPath, raw); Console.WriteLine($"scritto {ns} campioni a {fs / 1e6} Ms/s, Es/N0 {snr} dB, offset {offHz} Hz");
var re2 = new float[ns]; var im2 = new float[ns]; for (var k = 0; k < ns; k++) { re2[k] = (raw[2 * k] - 127.5f) / 127.5f; im2[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
var fr = NoaaHrptDemod.Frames(NoaaHrptDemod.Bits(re2, im2, fs)); var ok = 0; for (var f = 0; f < fr.Count; f++) { var idx = -1; var cand = start + f; /* compare with the transmitted frame of the same index */ }
var truth = new List<ushort[]>(); for (var f = 0; f < words.Count / NoaaHrpt.FrameWords; f++) truth.Add(words.Skip(f * NoaaHrpt.FrameWords).Take(NoaaHrpt.FrameWords).ToArray());
var wrongWords = 0; var matched = 0; foreach (var d in fr) { var best = int.MaxValue; foreach (var t in truth) { var diff = 0; for (var k = 0; k < t.Length && diff < best; k++) if (t[k] != d[k]) diff++; if (diff < best) best = diff; } if (best < 600) matched++; wrongWords += Math.Min(best, 2000); }
Console.WriteLine($"frame rilevati {fr.Count} su {truth.Count} trasmessi, simili al vero (meno di 600 parole su 11090 sbagliate) {matched}, parole sbagliate in totale {wrongWords}");

{
    var rb = NoaaHrptDemod.Bits(re2, im2, fs); Console.WriteLine($"bit recuperati {rb.Length}, trasmessi {bits.Count}");
    // best alignment (offset and polarity) over a window
    var win = 20000; double bestErr = 1; var bo = 0; var bp = 0;
    for (var off = -200; off <= 400; off++) for (var pol = 0; pol < 2; pol++) { var err = 0; var cnt = 0; for (var i = 1000; i < 1000 + win; i++) { var j = i + off; if (j < 0 || j >= rb.Length) continue; if ((rb[j] ^ pol) != bits[i]) err++; cnt++; } if (cnt > 0 && err / (double)cnt < bestErr) { bestErr = err / (double)cnt; bo = off; bp = pol; } }
    Console.WriteLine($"miglior allineamento: offset {bo}, polarita {bp}, errore sui bit {bestErr:0.0000} (finestra {win} bit)");
    // error rate in consecutive windows at that alignment
    var line = new System.Text.StringBuilder(); for (var w0 = 0; w0 < 10; w0++) { var err = 0; var cnt = 0; for (var i = 1000 + w0 * 60000; i < 1000 + (w0 + 1) * 60000; i++) { var j = i + bo; if (j < 0 || j >= rb.Length || i >= bits.Count) continue; if ((rb[j] ^ bp) != bits[i]) err++; cnt++; } line.Append($"{(cnt > 0 ? err / (double)cnt : -1):0.000} "); }
    Console.WriteLine("errore per finestra da 60000 bit: " + line);
}
