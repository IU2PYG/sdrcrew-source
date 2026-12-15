using System.Globalization;
using SDRCrew.Web.Services.Satellite;

// Fy3Sim file.cadu startFrame nFrames esN0Db out.cu8 [offsetHz=3000]   SIMULATED RADIO LINK: real FY-3C CADU frames are re-encoded (CCSDS randomiser, K=7 code punctured to 3/4, QPSK, RRC 0.5 at 2 samples/symbol,
// noise, carrier offset) -> cu8 -> Fy3Virr.DecodeCu8 -> compared with the original frames.
var inv = CultureInfo.InvariantCulture; var path = args[0]; var start = int.Parse(args[1]); var nf = int.Parse(args[2]); var snr = double.Parse(args[3], inv); var outPath = args[4]; var offHz = args.Length > 5 ? double.Parse(args[5], inv) : 3000;
var frames = new List<byte[]>(); using (var f = File.OpenRead(path)) { f.Seek((long)start * 1024, SeekOrigin.Begin); var buf = new byte[1024]; while (frames.Count < nf && f.Read(buf, 0, 1024) == 1024) { if (buf[0] == 0x1A && buf[1] == 0xCF && buf[2] == 0xFC && buf[3] == 0x1D) frames.Add((byte[])buf.Clone()); } }
Console.WriteLine($"frame letti {frames.Count}");
// bit stream: ASM + randomised body
var bits = new List<byte>(frames.Count * 8192);
foreach (var fr in frames) { var body = fr.AsSpan(4).ToArray(); Ccsds.Randomize(body); var all = new byte[1024]; Array.Copy(fr, all, 4); Array.Copy(body, 0, all, 4, 1020); foreach (var b in all) for (var k = 7; k >= 0; k--) bits.Add((byte)((b >> k) & 1)); }
var coded = Ccsds.Conv.Encode(bits.ToArray());                  // two bits per input bit: branch 1, branch 2 (inverted)
var tx = new List<byte>(); for (var k = 0; k + 2 < bits.Count; k += 3) { tx.Add(coded[2 * k]); tx.Add(coded[2 * k + 1]); tx.Add(coded[2 * k + 3]); tx.Add(coded[2 * k + 4]); }   // X1 Y1 Y2 X3
var nsym = tx.Count / 2; var sym = new (float I, float Q)[nsym]; for (var s = 0; s < nsym; s++) sym[s] = (tx[2 * s] == 1 ? 0.7071f : -0.7071f, tx[2 * s + 1] == 1 ? 0.7071f : -0.7071f);
const int Sps = 2; const double Roll = 0.5; var taps = 12 * Sps + 1; var h = new double[taps]; double sum = 0;
for (var k = 0; k < taps; k++) { var t = (k - taps / 2) / (double)Sps; double v; if (Math.Abs(t) < 1e-9) v = 1 + Roll * (4 / Math.PI - 1); else if (Math.Abs(Math.Abs(t) - 1 / (4 * Roll)) < 1e-6) v = Roll / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * Roll)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * Roll))); else v = (Math.Sin(Math.PI * t * (1 - Roll)) + 4 * Roll * t * Math.Cos(Math.PI * t * (1 + Roll))) / (Math.PI * t * (1 - Math.Pow(4 * Roll * t, 2))); h[k] = v; sum += v * v; }
for (var k = 0; k < taps; k++) h[k] /= Math.Sqrt(sum);
var ns = nsym * Sps; var re = new float[ns]; var im = new float[ns];
for (var s = 0; s < nsym; s++) for (var k = 0; k < taps; k++) { var idx = s * Sps + k - taps / 2 + 1; if (idx < 0 || idx >= ns) continue; re[idx] += (float)(sym[s].I * h[k]); im[idx] += (float)(sym[s].Q * h[k]); }
var fs = 2_800_000.0 * Sps; var es = Math.Pow(10, snr / 10); var sigma = Math.Sqrt(Sps / (2 * es)); var rnd = new Random(11);
double G() { var u1 = 1 - rnd.NextDouble(); var u2 = rnd.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
var raw = new byte[ns * 2]; var scale = 0.25;
for (var k = 0; k < ns; k++)
{
    var rot = System.Numerics.Complex.FromPolarCoordinates(1, 2 * Math.PI * offHz * k / fs + 0.9); var z = new System.Numerics.Complex(re[k], im[k]) * rot; var a = z.Real + sigma * G(); var b = z.Imaginary + sigma * G();
    raw[2 * k] = (byte)Math.Clamp((int)Math.Round(127.5 + a * scale * 127.5 / 0.7), 0, 255); raw[2 * k + 1] = (byte)Math.Clamp((int)Math.Round(127.5 + b * scale * 127.5 / 0.7), 0, 255);
}
File.WriteAllBytes(outPath, raw); Console.WriteLine($"scritto {outPath}: {ns} campioni a {fs / 1e6} Ms/s, Es/N0 {snr} dB, offset {offHz} Hz");
var outDir = Path.Combine(Path.GetDirectoryName(outPath)!, "sim_out");
var r = Fy3Virr.DecodeCu8(outPath, fs, outDir, 2_800_000, 30, null, Console.WriteLine);
Console.WriteLine($"VCDU decodificati {r.Vcdus} su {frames.Count} trasmessi, righe VIRR {r.Lines}");
