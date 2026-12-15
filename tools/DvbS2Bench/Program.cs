using System.Numerics;
using SDRCrew.Web.Services.Satellite;
List<byte[]> got2Dbg = new();

// DvbS2Bench [rate=2/5] [snrDb=3] [freqOffset=0.002]   SIMULATED ONLY: own DVB-S2 QPSK transmitter (PL header, scrambler, LDPC encoder, RRC 0.25, 4 sps)
// -> noise and carrier offset -> DvbS2Receiver. Also checks the CALC test vectors of the standard facts (PLSC, PL scrambler, BB scrambler).
var rate = args.Length > 0 ? args[0] : "2/5"; var snr = args.Length > 1 ? double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 3.0; var foff = args.Length > 2 ? double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 0.002;
Console.WriteLine($"PLSC modcod3 = {DvbS2.Plsc(3, false, false):X16} (atteso 719D7C36ACBD2DFA), modcod10 = {DvbS2.Plsc(10, false, false):X16} (atteso 7E9273395C4DDD0A)");
Console.WriteLine("R0(0..31) = " + string.Join(" ", DvbS2.ScrambleSequence().Take(32)) + "  (atteso 0 1 1 1 1 3 1 3 1 3 1 3 1 3 3 3 1 3 1 2 2 2 2 0 0 0 1 3 3 3 2 3)");
var bs = DvbS2.BbSequence(64); var bb8 = new byte[8]; for (var i = 0; i < 64; i++) bb8[i / 8] |= (byte)(bs[i] << (7 - i % 8)); Console.WriteLine("BB scrambler = " + Convert.ToHexString(bb8) + " (atteso 03F6083430B8A393)");

var mc = Array.IndexOf(DvbS2.QpskRates, rate) + 1; var kbch = DvbS2.Kbch[mc]; var ldpc = new DvbS2.Ldpc(rate);
var truth = new List<byte[]>(); var rnd = new Random(7); var nFrames = 6; var tx = new List<Complex>(); var sentPackets = new List<byte[]>();
for (var fr = 0; fr < nFrames; fr++)
{
    var npk = (kbch - 80) / 1504; var data = new byte[npk * 188]; rnd.NextBytes(data); for (var p = 0; p < npk; p++) data[p * 188] = 0;
    var bytes = new byte[kbch / 8]; bytes[0] = 0xF1; bytes[2] = 0x05; bytes[3] = 0xE0; var dfl = npk * 188 * 8; bytes[4] = (byte)(dfl >> 8); bytes[5] = (byte)dfl; bytes[6] = 0x47; bytes[7] = 0; bytes[8] = 0; bytes[9] = DvbS2.Crc8(bytes.AsSpan(0, 9));
    Array.Copy(data, 0, bytes, 10, data.Length);
    for (var p = 0; p < npk; p++) { var pk = new byte[188]; Array.Copy(data, p * 188, pk, 0, 188); pk[0] = 0x47; sentPackets.Add(pk); }
    var seq = DvbS2.BbSequence(kbch); var info = new byte[ldpc.K];
    for (var i = 0; i < kbch; i++) info[i] = (byte)((bytes[i / 8] >> (7 - i % 8) & 1) ^ seq[i]);
    var cw = ldpc.Encode(info); truth.Add(cw);
    tx.AddRange(DvbS2.HeaderSymbols(DvbS2.Plsc(mc, false, false)));
    var scr = DvbS2.ScrambleSequence(); var a = 1 / Math.Sqrt(2);
    for (var k = 0; k < 32400; k++)
    {
        var s = new Complex(cw[2 * k] == 0 ? a : -a, cw[2 * k + 1] == 0 ? a : -a);
        tx.Add(scr[k] switch { 0 => s, 1 => new Complex(-s.Imaginary, s.Real), 2 => -s, _ => new Complex(s.Imaginary, -s.Real) });
    }
}
// RRC pulse shaping at 4 sps
const int Sps = 4; var alpha = 0.25; var taps = 12 * Sps + 1; var h = new double[taps]; double sum = 0;
for (var k = 0; k < taps; k++)
{
    var t = (k - taps / 2) / (double)Sps; double v;
    if (Math.Abs(t) < 1e-9) v = 1 + alpha * (4 / Math.PI - 1);
    else if (Math.Abs(Math.Abs(t) - 1 / (4 * alpha)) < 1e-6) v = alpha / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * alpha)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * alpha)));
    else v = (Math.Sin(Math.PI * t * (1 - alpha)) + 4 * alpha * t * Math.Cos(Math.PI * t * (1 + alpha))) / (Math.PI * t * (1 - Math.Pow(4 * alpha * t, 2)));
    h[k] = v; sum += v * v;
}
for (var k = 0; k < taps; k++) h[k] /= Math.Sqrt(sum);
var nS = tx.Count * Sps; var re = new float[nS]; var im = new float[nS];
for (var s = 0; s < tx.Count; s++) for (var k = 0; k < taps; k++) { var idx = s * Sps + k - taps / 2 + 1; if (idx < 0 || idx >= nS) continue; re[idx] += (float)(tx[s].Real * h[k]); im[idx] += (float)(tx[s].Imaginary * h[k]); }
// noise (Es/N0 in dB, symbol energy 1, 4 samples per symbol -> noise variance per sample component = Sps/(2*10^(snr/10)) / Sps ... = 1/(2 EsN0) per symbol-rate bandwidth, scaled to sample rate)
var es = Math.Pow(10, snr / 10); var sigma = Math.Sqrt(Sps / (2 * es)) / Math.Sqrt(Sps) * Math.Sqrt(Sps) / Math.Sqrt(Sps); var g = new Random(3);
double Gauss() { var u1 = 1 - g.NextDouble(); var u2 = g.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
var outI = new float[nS]; var outQ = new float[nS];
for (var k = 0; k < nS; k++)
{
    var rot = Complex.FromPolarCoordinates(1, 2 * Math.PI * foff * k / Sps + 0.7); var z = new Complex(re[k], im[k]) * rot;
    outI[k] = (float)(z.Real + sigma * Gauss() / Math.Sqrt(2) * Math.Sqrt(2)); outQ[k] = (float)(z.Imaginary + sigma * Gauss() / Math.Sqrt(2) * Math.Sqrt(2));
}
Console.WriteLine($"{rate}, Es/N0 {snr} dB, offset portante {foff} cicli/simbolo, {tx.Count} simboli");
DvbS2Receiver.TimingSign = double.Parse(Environment.GetEnvironmentVariable("TS") ?? "1", System.Globalization.CultureInfo.InvariantCulture); DvbS2Receiver.TimingBias = double.Parse(Environment.GetEnvironmentVariable("TB") ?? "2", System.Globalization.CultureInfo.InvariantCulture);
DvbS2Receiver.LoopAlpha = double.Parse(Environment.GetEnvironmentVariable("LA") ?? "0.005", System.Globalization.CultureInfo.InvariantCulture); DvbS2Receiver.LoopBeta = double.Parse(Environment.GetEnvironmentVariable("LB") ?? "0.00001", System.Globalization.CultureInfo.InvariantCulture);
var y = DvbS2Receiver.Symbols(outI, outQ, Sps, 1, alpha);
Console.WriteLine($"simboli recuperati: {y.Length}");
DvbS2Receiver.DebugTruth = truth;
var rx = new DvbS2Receiver { Log = Console.WriteLine }; var got = new List<byte[]>();
var res = rx.Decode(y, p => got.Add(p));
var same = got.Count(p => sentPackets.Any(s => s.AsSpan().SequenceEqual(p)));
Console.WriteLine($"trame trovate {res.Frames}, decodificate {res.GoodFrames}, pacchetti TS {res.Packets}, identici a quelli trasmessi {same}");
Console.WriteLine("mag |y| campioni 1000..1011: " + string.Join(" ", y.Skip(1000).Take(12).Select(v => v.Magnitude.ToString("0.00"))));
for (var sh = -3; sh <= 3; sh++) { Complex a = 0; for (var k = 100; k < 3000; k++) a += y[k + sh] * Complex.Conjugate(tx[k]); Console.WriteLine($"corr tx/y shift {sh}: {a.Magnitude / 2900:0.00}"); }
// LDPC alone: AWGN LLRs at the given Es/N0 on a random codeword
{
    var info = new byte[ldpc.K]; for (var i = 0; i < info.Length; i++) info[i] = (byte)rnd.Next(2); var cw = ldpc.Encode(info);
    var sg = 1 / Math.Sqrt(2 * Math.Pow(10, snr / 10)); var a = 1 / Math.Sqrt(2); var llr = new float[DvbS2.N]; var errs = 0;
    for (var i = 0; i < DvbS2.N; i++) { var v = (cw[i] == 0 ? a : -a) + sg * Gauss(); llr[i] = (float)v * 4; if ((v < 0) != (cw[i] == 1)) errs++; }
    var ok = ldpc.Decode(llr, 50, out var dec, out var it); var bad = 0; for (var i = 0; i < DvbS2.N; i++) if (dec[i] != cw[i]) bad++;
    Console.WriteLine($"LDPC da solo: BER grezzo {errs / (double)DvbS2.N:0.0000}, convergenza {ok} in {it} iter, bit errati dopo {bad}");
}
{
    Complex g0 = 0; var nn = 20000; for (var k = 100; k < 100 + nn; k++) g0 += y[k] * Complex.Conjugate(tx[k]); g0 /= nn;
    double ev = 0; for (var k = 100; k < 100 + nn; k++) { var dlt = y[k] * Complex.FromPolarCoordinates(1, -2 * Math.PI * foff * k) / g0 - tx[k]; ev += dlt.Real * dlt.Real + dlt.Imaginary * dlt.Imaginary; }
    Console.WriteLine($"EVM (rotazione ignorata solo se offset 0): rumore misurato {ev / nn:0.000} (atteso N0 = {1 / Math.Pow(10, snr / 10):0.000})");
}
for (var f = 0; f < 5; f++)
{
    double ev = 0; var cnt = 0; Complex g0 = 0; for (var k = f * 32490 + 90; k < (f + 1) * 32490 - 10; k++) g0 += y[k] * Complex.Conjugate(tx[k]); g0 /= 32390;
    for (var k = f * 32490 + 90; k < (f + 1) * 32490 - 10; k++) { var dlt = y[k] / g0 - tx[k]; ev += dlt.Real * dlt.Real + dlt.Imaginary * dlt.Imaginary; cnt++; }
    Console.WriteLine($"frame {f}: guadagno {g0.Magnitude:0.00} fase {Math.Atan2(g0.Imaginary, g0.Real):0.00}, rumore {ev / cnt:0.000}");
}
// FY-4 CADU extractor, SIMULATED: random VCDUs -> RS 4x(255,223) interleaved -> randomized -> ASM -> split into 184-byte TS payloads
{
    var rs = new Ccsds.ReedSolomon(); var stream = new List<byte>(); var sentV = new List<byte[]>();
    for (var n = 0; n < 5; n++)
    {
        var v = new byte[892]; rnd.NextBytes(v); v[0] = (byte)(0x40 | (v[0] & 0x3F)); sentV.Add(v); var blk = new byte[1020];
        for (var c = 0; c < 4; c++) { var d223 = new byte[223]; for (var i = 0; i < 223; i++) d223[i] = v[i * 4 + c]; var cw = rs.Encode(d223); for (var i = 0; i < 255; i++) blk[i * 4 + c] = cw[i]; }
        Ccsds.Randomize(blk); stream.AddRange(new byte[] { 0x1A, 0xCF, 0xFC, 0x1D }); stream.AddRange(blk); stream.AddRange(new byte[40]);
    }
    var ex = new Fy4Lrit.CaduExtractor(); var got2 = new List<byte[]>(); ex.OnVcdu = got2.Add; got2Dbg = got2; Console.WriteLine("primo VCDU inviato: " + Convert.ToHexString(sentV[0].AsSpan(0, 12)));
    for (var i = 0; i < stream.Count; i += 184) ex.Push(stream.Skip(i).Take(184).ToArray());
    Console.WriteLine($"CADU simulati: {ex.Cadus} trovati, {ex.Good} validi, identici {got2.Count(g => sentV.Any(s => s.AsSpan().SequenceEqual(g)))} su {sentV.Count}");
}
Console.WriteLine("primo VCDU ricevuto: " + (got2Dbg.Count > 0 ? Convert.ToHexString(got2Dbg[0].AsSpan(0, 12)) : "-"));
{
    var rs2 = new Ccsds.ReedSolomon(); var v = new byte[892]; new Random(1).NextBytes(v); var blk = new byte[1020];
    for (var c = 0; c < 4; c++) { var d223 = new byte[223]; for (var i = 0; i < 223; i++) d223[i] = v[i * 4 + c]; var cw = rs2.Encode(d223); for (var i = 0; i < 255; i++) blk[i * 4 + c] = cw[i]; }
    foreach (var dual in new[] { false, true }) { var b2 = (byte[])blk.Clone(); var okc = rs2.DecodeInterleaved(b2, 4, dual, out var er); Console.WriteLine($"RS prova dual={dual}: {okc}/4 ok, errori {er}, dati uguali {b2.AsSpan(0, 892).SequenceEqual(v)}"); }
}
{
    var rs3 = new Ccsds.ReedSolomon(); var v = new byte[892]; new Random(2).NextBytes(v); var blk = new byte[1020];
    for (var c = 0; c < 4; c++) { var d223 = new byte[223]; for (var i = 0; i < 223; i++) d223[i] = v[i * 4 + c]; var cw = rs3.Encode(d223); for (var i = 0; i < 255; i++) blk[i * 4 + c] = cw[i]; }
    Ccsds.Randomize(blk);
    for (var m = 0; m < 4; m++) { var b3 = (byte[])blk.Clone(); if ((m & 1) == 1) Ccsds.Randomize(b3); var okc = rs3.DecodeInterleaved(b3, 4, (m & 2) != 0, out var er); Console.WriteLine($"modo {m}: {okc}/4, errori {er}, uguali {b3.AsSpan(0, 892).SequenceEqual(v)}"); }
}
