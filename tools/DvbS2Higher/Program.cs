using System.Globalization;
using System.Numerics;
using SDRCrew.Web.Services.Satellite;

// DvbS2Higher modcod short(0/1) pilots(0/1) esN0Db [offsetCyclesPerSymbol=0.0005] [frames=4] [rolloff=0.25]
// SIMULATED ONLY: own DVB-S2 transmitter for 8PSK/16APSK/32APSK (BBFRAME -> scrambler -> LDPC -> bit interleaver -> mapping -> PL header, pilots, PL scrambler -> RRC 4 sps) -> noise, carrier offset
// -> DvbS2Receiver (symbol timing + the 8PSK/APSK path) -> compared with the transmitted transport packets.
var inv = CultureInfo.InvariantCulture; var mc = int.Parse(args[0]); var shortF = args[1] == "1"; var pil = args[2] == "1"; var snr = double.Parse(args[3], inv);
var foff = args.Length > 4 ? double.Parse(args[4], inv) : 0.0005; var nFrames = args.Length > 5 ? int.Parse(args[5]) : 4; var alpha = args.Length > 6 ? double.Parse(args[6], inv) : 0.25;
var info = DvbS2Mod.Info(mc, shortF) ?? throw new Exception("modcod non valido"); var rate = info.Rate; var mod = info.Mod; var ldpc = new DvbS2.Ldpc(rate, shortF);
var kbch = shortF ? DvbS2.ShortKldpc[info.RateIdx] - 168 : DvbS2.Kbch[info.RateIdx]; var nBits = shortF ? DvbS2.NShort : DvbS2.N; var scr = DvbS2.ScrambleSequence();
var rnd = new Random(9); var tx = new List<Complex>(); var sent = new List<byte[]>();
for (var fr = 0; fr < nFrames; fr++)
{
    var npk = (kbch - 80) / 1504; var data = new byte[npk * 188]; rnd.NextBytes(data); for (var p = 0; p < npk; p++) data[p * 188] = 0;
    var bytes = new byte[kbch / 8]; bytes[0] = 0xF1; bytes[2] = 0x05; bytes[3] = 0xE0; var dfl = npk * 188 * 8; bytes[4] = (byte)(dfl >> 8); bytes[5] = (byte)dfl; bytes[6] = 0x47; bytes[9] = DvbS2.Crc8(bytes.AsSpan(0, 9));
    Array.Copy(data, 0, bytes, 10, data.Length); for (var p = 0; p < npk; p++) { var pk = new byte[188]; Array.Copy(data, p * 188, pk, 0, 188); pk[0] = 0x47; sent.Add(pk); }
    var seq = DvbS2.BbSequence(kbch); var infoBits = new byte[ldpc.K]; for (var i = 0; i < kbch; i++) infoBits[i] = (byte)((bytes[i / 8] >> (7 - i % 8) & 1) ^ seq[i]);
    var cw = ldpc.Encode(infoBits); var il = DvbS2Mod.Interleave(cw, mod, rate, shortF); var syms = DvbS2Mod.Map(il, mod, rate);
    tx.AddRange(DvbS2.HeaderSymbols(DvbS2.Plsc(mc, shortF, pil)));
    var pay = new List<Complex>(); for (var i = 0; i < syms.Length; i++) { if (pil && i > 0 && i % 1440 == 0 && (i / 1440) <= (syms.Length / 90 - 1) / 16) for (var q = 0; q < 36; q++) pay.Add(new Complex(1, 1) / Math.Sqrt(2)); pay.Add(syms[i]); }
    for (var k = 0; k < pay.Count; k++) { var s = pay[k]; tx.Add(scr[k] switch { 0 => s, 1 => new Complex(-s.Imaginary, s.Real), 2 => -s, _ => new Complex(s.Imaginary, -s.Real) }); }
}
const int Sps = 4; var taps = 12 * Sps + 1; var h = new double[taps]; double sum = 0;
for (var k = 0; k < taps; k++) { var t = (k - taps / 2) / (double)Sps; double v; if (Math.Abs(t) < 1e-9) v = 1 + alpha * (4 / Math.PI - 1); else if (Math.Abs(Math.Abs(t) - 1 / (4 * alpha)) < 1e-6) v = alpha / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * alpha)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * alpha))); else v = (Math.Sin(Math.PI * t * (1 - alpha)) + 4 * alpha * t * Math.Cos(Math.PI * t * (1 + alpha))) / (Math.PI * t * (1 - Math.Pow(4 * alpha * t, 2))); h[k] = v; sum += v * v; }
for (var k = 0; k < taps; k++) h[k] /= Math.Sqrt(sum);
var nS = tx.Count * Sps; var re = new float[nS]; var im = new float[nS];
for (var s = 0; s < tx.Count; s++) for (var k = 0; k < taps; k++) { var idx = s * Sps + k - taps / 2 + 1; if (idx < 0 || idx >= nS) continue; re[idx] += (float)(tx[s].Real * h[k]); im[idx] += (float)(tx[s].Imaginary * h[k]); }
var es = Math.Pow(10, snr / 10); var sigma = Math.Sqrt(Sps / (2 * es)) / Math.Sqrt(Sps) * Math.Sqrt(Sps) / Math.Sqrt(Sps); var g = new Random(3);
double Gauss() { var u1 = 1 - g.NextDouble(); var u2 = g.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
var oi = new float[nS]; var oq = new float[nS];
for (var k = 0; k < nS; k++) { var rot = Complex.FromPolarCoordinates(1, 2 * Math.PI * foff * k / Sps + 0.7); var z = new Complex(re[k], im[k]) * rot; oi[k] = (float)(z.Real + sigma * Gauss()); oq[k] = (float)(z.Imaginary + sigma * Gauss()); }
Console.WriteLine($"modcod {mc} {mod} {rate}{(shortF ? " corto" : "")}{(pil ? " pilot" : "")}, Es/N0 {snr} dB, offset {foff} cicli/simbolo, {tx.Count} simboli");
var y = DvbS2Receiver.Symbols(oi, oq, Sps, 1, alpha);
var rx = new DvbS2Receiver { Log = Environment.GetEnvironmentVariable("LOG") == "1" ? Console.WriteLine : null }; var got = new List<byte[]>(); var res = rx.Decode(y, p => got.Add(p));
var same = got.Count(p => sent.Any(s => s.AsSpan().SequenceEqual(p)));
Console.WriteLine($"trame {res.Frames}, valide {res.GoodFrames} su {nFrames}, pacchetti TS {got.Count} (inviati {sent.Count}), identici {same}");
