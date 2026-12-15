using SDRCrew.Web.Services.Satellite;

// AeroMskBench file.f32 [bitrate=600] [carrierHz=1000]   Real Inmarsat Aero P channel 600/1200 bps audio (48 kHz mono float32) -> analytic signal -> LrptDemod (per-branch rate = bitrate/2)
// -> UW search (0xE15AE893) on the merged branch stream -> 1200-bit cycles. Exploratory.
var inv = System.Globalization.CultureInfo.InvariantCulture;
var path = args[0]; var bitrate = args.Length > 1 ? double.Parse(args[1], inv) : 600; var fc = args.Length > 2 ? double.Parse(args[2], inv) : 1000;
var bytes = File.ReadAllBytes(path); var n0 = bytes.Length / 4; var x = new float[n0]; Buffer.BlockCopy(bytes, 0, x, 0, n0 * 4);
const double Fs = 48000; var BAND = args.Length > 3 ? double.Parse(args[3], inv) : 1500; var tone = args.Length > 4 && args[4] == "tone";
var N = 1; while (N < n0) N <<= 1; var re = new double[N]; var im = new double[N]; for (var i = 0; i < n0; i++) re[i] = x[i];
Fft(re, im);
// analytic: zero negative frequencies, double positive; keep only +-(fc +- 900 Hz) band
for (var k = 0; k < N; k++)
{
    var f = k <= N / 2 ? k * Fs / N : (k - N) * Fs / N;
    if (f < fc - BAND || f > fc + BAND) { re[k] = 0; im[k] = 0; } else { re[k] *= 2; im[k] *= 2; }
}
// inverse FFT through conjugation
for (var k = 0; k < N; k++) im[k] = -im[k]; Fft(re, im);
var iq = new float[2 * n0];
for (var i = 0; i < n0; i++) { var a = re[i] / N; var b = -im[i] / N; iq[2 * i] = (float)a; iq[2 * i + 1] = (float)b; }
double pw = 0; for (var i = 0; i < n0; i++) pw += iq[2 * i] * iq[2 * i] + iq[2 * i + 1] * iq[2 * i + 1]; pw = Math.Sqrt(pw / n0); for (var i = 0; i < iq.Length; i++) iq[i] /= (float)pw;
if (Environment.GetEnvironmentVariable("AEROMSK_SIM") == "1")
{
    // own transmitter: R packet burst (19 bytes with CRC) at the given bitrate, MSK, noise, carrier offset; decoded with AeroRtBurst
    var rnd = new Random(5); double snrDb = double.Parse(Environment.GetEnvironmentVariable("AEROMSK_SNR") ?? "8", inv); double off = 37; var okc = 0; const int trials = 6;
    for (var tr = 0; tr < trials; tr++)
    {
        var info = new byte[19]; for (var i = 0; i < 17; i++) info[i] = (byte)rnd.Next(256);
        var c = 0xFFFF; for (var i = 0; i < 17; i++) { c ^= info[i]; for (var q = 0; q < 8; q++) c = (c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1; } c ^= 0xFFFF; info[17] = (byte)(c & 255); info[18] = (byte)(c >> 8);
        var ib = new int[160]; for (var i = 0; i < 152; i++) ib[i] = (info[i / 8] >> (i % 8)) & 1;
        var sc = new byte[200]; var st = new[] { 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 1, 0, 0, 1 }; for (var k = 0; k < sc.Length; k++) { var fb2 = st[0] ^ st[14]; sc[k] = (byte)fb2; for (var q = 14; q > 0; q--) st[q] = st[q - 1]; st[0] = fb2; }
        var bitsU = new byte[160]; for (var i = 0; i < 160; i++) bitsU[i] = (byte)(i < 152 ? ib[i] ^ sc[i] : 0);
        var enc = Ccsds.Conv.Encode(bitsU); var dd = new int[320]; for (var k = 0; k < 320; k++) dd[k] = (k & 1) == 1 ? 1 - enc[k] : enc[k];
        var ch = new int[320]; for (var j = 0; j < 5; j++) for (var i = 0; i < 64; i++) ch[(27 * i % 64) * 5 + j] = dd[j * 64 + i];
        var tx = new List<int>(); for (var i = 0; i < 40; i++) tx.Add(i & 1); for (var k = 0; k < 32; k++) tx.Add((int)((0xE15AE893u >> (31 - k)) & 1)); tx.AddRange(ch); for (var i = 0; i < 20; i++) tx.Add(i & 1);
        var LL = (int)Math.Round(48000 / bitrate); var lead = 48000; var N2 = lead * 2 + tx.Count * LL; var zz = new float[2 * N2]; double phs = 0;
        var sig = 1.0; var sd = sig * Math.Pow(10, -snrDb / 20) * Math.Sqrt(48000 / (2 * bitrate)); // noise per sample for Es/N0-like figure
        for (var n = 0; n < N2; n++)
        {
            var bi = (n - lead) / LL; if (n >= lead && bi < tx.Count) phs += 2 * Math.PI * ((tx[bi] == 1 ? 1 : -1) * bitrate / 4 + off) / 48000; else phs += 2 * Math.PI * off / 48000;
            var a = (n >= lead && bi < tx.Count) ? 1.0 : 0.0;
            double u1 = 1 - rnd.NextDouble(), u2 = rnd.NextDouble(); var g = Math.Sqrt(-2 * Math.Log(u1)); zz[2 * n] = (float)(a * Math.Cos(phs) + sd * g * Math.Cos(2 * Math.PI * u2) / Math.Sqrt(2)); zz[2 * n + 1] = (float)(a * Math.Sin(phs) + sd * g * Math.Sin(2 * Math.PI * u2) / Math.Sqrt(2));
        }
        if (tr == 0) { var sx = AeroRtBurst.Soft(zz, off, bitrate); var best = 0; double bcv = 0; for (var p = 0; p + 32 < sx.Length; p++) { double cc = 0; for (var k = 0; k < 32; k++) cc += (((0xE15AE893u >> (31 - k)) & 1) != 0 ? 1 : -1) * Math.Sign(sx[p + k]); if (Math.Abs(cc) > Math.Abs(bcv)) { bcv = cc; best = p; } }
            var bad = 0; for (var k = 0; k < 320; k++) { var sv = sx[best + 32 + k] * (bcv > 0 ? 1 : -1); if ((sv > 0 ? 1 : 0) != ch[k]) bad++; } Console.WriteLine("  err pos: " + string.Join(",", Enumerable.Range(0, 320).Where(k => ((sx[best + 32 + k] * (bcv > 0 ? 1 : -1)) > 0 ? 1 : 0) != ch[k]))); Console.WriteLine($"  UW at {best} corr {bcv}, data bit errors {bad}/320, tx bits {tx.Count}, soft bits {sx.Length}"); }
        var rr2 = AeroRtBurst.DecodeBaseband(zz, bitrate, 0, 120, 5); if (rr2.RPackets > 0) okc++;
    }
    Console.WriteLine($"simulato {bitrate} bit/s, SNR {snrDb} dB: R decodificati {okc}/{trials}");
    return;
}
if (Environment.GetEnvironmentVariable("AEROMSK_COH") == "1")
{
    if (Environment.GetEnvironmentVariable("AEROMSK_DBG") == "1")
        for (var df = -120; df <= 120; df += 10)
        {
            var ss = AeroRtBurst.Soft(iq, fc + df, bitrate); double bc = 0; var bp = 0;
            for (var p = 0; p + 32 < ss.Length; p++) { double c = 0; for (var k = 0; k < 32; k++) c += (((0xE15AE893u >> (31 - k)) & 1) != 0 ? 1 : -1) * Math.Sign(ss[p + k]); if (Math.Abs(c) > Math.Abs(bc)) { bc = c; bp = p; } }
            if (df == 0) { for (var p = 0; p + 32 < ss.Length; p++) { double c = 0; for (var k = 0; k < 32; k++) c += (((0xE15AE893u >> (31 - k)) & 1) != 0 ? 1 : -1) * Math.Sign(ss[p + k]); if (Math.Abs(c) >= 22) { { var aft = new float[64 * 12]; for (var k = 0; k < aft.Length; k++) aft[k] = ss[p + 32 + k] * (c > 0 ? 1 : -1); foreach (var nb in new[] { 5, 8, 11 }) Console.WriteLine($"  nb {nb}: " + Convert.ToHexString(AeroRtBurst.DecodeBlocks(aft, nb), 0, 20)); }
Console.WriteLine($"  cand {p} corr {c}: " + string.Concat(Enumerable.Range(p + 32, 120).Where(q => q < ss.Length).Select(q => (ss[q] * (c > 0 ? 1 : -1)).ToString("0.0") + " "))); } } }
            Console.WriteLine($"df {df}: bits {ss.Length} best UW corr {bc} at {bp}");
        }
    var rr = AeroRtBurst.DecodeBaseband(iq, bitrate, fc, 120, 5);
    Console.WriteLine($"coerente: R {rr.RPackets} T {rr.TPackets} unita {rr.Units} messaggi {rr.Messages.Count}");
    foreach (var l in rr.Lines) Console.WriteLine("  " + l);
    foreach (var m in rr.Messages) Console.WriteLine($"  AES {m.Aes} GES {m.Ges} {m.Registration} {(m.Acars ? m.Label + " " + m.Text.Replace(((char)10).ToString(), " ") : "[non ACARS] " + m.Hex)}");
    return;
}
if (Environment.GetEnvironmentVariable("AEROMSK_BURST") == "1")
{
    // R/T burst channels (experimental): FM bits, UW with tolerance, then 5 columns for the first block and 3 for each next one, Viterbi, scrambler, CRC
    var L2 = (int)Math.Round(Fs / bitrate); var z2 = new System.Numerics.Complex[n0];
    var ph2 = new double[n0]; double pa2 = Math.Atan2(iq[1], iq[0]); for (var i = 1; i < n0; i++) { var a = Math.Atan2(iq[2 * i + 1], iq[2 * i]); var d = a - pa2; d -= 2 * Math.PI * Math.Round(d / (2 * Math.PI)); ph2[i] = ph2[i - 1] + d; pa2 = a; }
    var soft2 = new List<float>(); const int Blk = 64;
    for (var b0 = 0; b0 + Blk * L2 + L2 < n0; b0 += Blk * L2)
    {
        var bo = 0; double be = -1; for (var o = 0; o < L2; o++) { double e = 0; for (var k = 0; k < Blk; k++) e += Math.Abs(ph2[b0 + o + k * L2 + L2] - ph2[b0 + o + k * L2]); if (e > be) { be = e; bo = o; } }
        double mean = 0; for (var k = 0; k < Blk; k++) mean += ph2[b0 + bo + k * L2 + L2] - ph2[b0 + bo + k * L2]; mean /= Blk;
        for (var k = 0; k < Blk; k++) soft2.Add((float)((ph2[b0 + bo + k * L2 + L2] - ph2[b0 + bo + k * L2] - mean) / (Math.PI / 2)));
    }
    var s2 = soft2.ToArray(); var scr2 = new byte[8000]; var st2 = new[] { 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 1, 0, 0, 1 };
    for (var k = 0; k < scr2.Length; k++) { var fb = st2[0] ^ st2[14]; scr2[k] = (byte)fb; for (var q = 14; q > 0; q--) st2[q] = st2[q - 1]; st2[0] = fb; }
    bool CrcOk(byte[] by, int off, int len) { var c = 0xFFFF; for (var k = 0; k < len - 2; k++) { c ^= by[off + k]; for (var q = 0; q < 8; q++) c = (c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1; } c ^= 0xFFFF; var rx = by[off + len - 2] | (by[off + len - 1] << 8); var rev = 0; for (var q = 0; q < 16; q++) if ((rx >> q & 1) != 0) rev |= 1 << (15 - q); return c == rx || c == rev; }
    byte[] DecodeBlocks(float[] bitsSoft, int nBlocks)
    {
        var d = new float[nBlocks * 64]; var kk = 0;
        for (var j = 0; j < 5; j++) for (var i = 0; i < 64; i++) d[kk++] = bitsSoft[(27 * i % 64) * 5 + j];
        var proc = 5; while (kk < nBlocks * 64) { for (var j = 0; j < 3; j++) for (var i = 0; i < 64; i++) d[kk++] = bitsSoft[64 * proc + (27 * i % 64) * 3 + j]; proc += 3; }
        var v = new float[d.Length]; for (var k = 0; k + 1 < d.Length; k += 2) { v[k] = d[k]; v[k + 1] = -d[k + 1]; }
        var bits = Ccsds.Conv.Decode(v); var by = new byte[bits.Length / 8];
        for (var k = 0; k < by.Length; k++) { var x2 = 0; for (var q = 0; q < 8; q++) x2 |= (bits[k * 8 + q] ^ scr2[k * 8 + q]) << q; by[k] = (byte)x2; }
        return by;
    }
    var amb = new AeroMessages(); var msgsB = new List<AeroMessages.Message>(); amb.OnMessage = msgsB.Add; var lastHit = -100000;
    for (var p = 0; p + 32 + 320 < s2.Length; p++)
    {
        if (p - lastHit < 400) continue;
        double c = 0; for (var k = 0; k < 32; k++) c += (((0xE15AE893u >> (31 - k)) & 1) != 0 ? 1 : -1) * Math.Sign(s2[p + k]);
        if (Math.Abs(c) < 24) continue; var sg = c > 0 ? 1f : -1f;
        if (Environment.GetEnvironmentVariable("AEROMSK_DUMP") == "1")
        {
            var sb = new System.Text.StringBuilder(); for (var k = Math.Max(0, p - 160); k < Math.Min(s2.Length, p + 32 + 200); k++) { if (k == p) sb.Append('|'); if (k == p + 32) sb.Append('|'); sb.Append(s2[k] * sg > 0 ? '1' : '0'); }
            Console.WriteLine("bits: " + sb);
            Console.WriteLine("soft |mean| by 32: " + string.Join(" ", Enumerable.Range(0, 20).Select(q => Math.Abs(s2[Math.Max(0, p - 160) + q * 32]).ToString("0.0"))));
        }
        if (Environment.GetEnvironmentVariable("AEROMSK_SOFT") == "1")
            Console.WriteLine("soft: " + string.Join(" ", Enumerable.Range(p - 40, 200).Where(k => k >= 0 && k < s2.Length).Select(k => (s2[k] * sg).ToString("0.0"))));
        if (Environment.GetEnvironmentVariable("AEROMSK_VARIANTS") == "1")
        {
            var raw = new float[64 * 12]; for (var k = 0; k < raw.Length; k++) raw[k] = s2[p + 32 + k] * sg;
            foreach (var diff in new[] { 0, 1, 2 }) foreach (var pol in new[] { 1f, -1f }) foreach (var inv2 in new[] { true, false }) foreach (var usescr in new[] { true, false }) foreach (var swapPair in new[] { false, true }) foreach (var scheme in new[] { 0, 1 })
            {
                var a = new float[raw.Length]; for (var k = 0; k < a.Length; k++) a[k] = diff == 0 ? raw[k] : diff == 1 ? (k > 0 ? raw[k] * raw[k - 1] : 0) : (k > 1 ? raw[k] * raw[k - 2] : 0); for (var k = 0; k < a.Length; k++) a[k] *= pol;
                foreach (var nb in new[] { 5, 8, 11 })
                {
                    var d = new float[nb * 64]; var kk = 0;
                    if (scheme == 0) { for (var j = 0; j < 5; j++) for (var i = 0; i < 64; i++) d[kk++] = a[(27 * i % 64) * 5 + j]; var proc = 5; while (kk < nb * 64) { for (var j = 0; j < 3; j++) for (var i = 0; i < 64; i++) d[kk++] = a[64 * proc + (27 * i % 64) * 3 + j]; proc += 3; } }
                    else { for (var j = 0; j < nb; j++) for (var i = 0; i < 64; i++) d[kk++] = a[(27 * i % 64) * nb + j]; }
                    var v = new float[d.Length]; for (var k = 0; k + 1 < d.Length; k += 2) { if (swapPair) { v[k] = inv2 ? -d[k + 1] : d[k + 1]; v[k + 1] = d[k]; } else { v[k] = d[k]; v[k + 1] = inv2 ? -d[k + 1] : d[k + 1]; } }
                    var bits = Ccsds.Conv.Decode(v); var by = new byte[bits.Length / 8];
                    for (var k = 0; k < by.Length; k++) { var x2 = 0; for (var q = 0; q < 8; q++) x2 |= (bits[k * 8 + q] ^ (usescr ? scr2[k * 8 + q] : 0)) << q; by[k] = (byte)x2; }
                    if ((by.Length >= 19 && CrcOk(by, 0, 19)) || (by.Length >= 6 && CrcOk(by, 0, 6))) Console.WriteLine($"   HIT diff{diff} pol{pol} inv2 {inv2} scr {usescr} swap {swapPair} scheme {scheme} nb {nb}: {Convert.ToHexString(by, 0, 20)}");
                }
            }
        }
        if (Environment.GetEnvironmentVariable("AEROMSK_OFFSETS") == "1")
        {
            for (var off = -40; off <= 80; off++) foreach (var pol in new[] { 1f, -1f }) foreach (var scheme in new[] { 0, 1 })
            {
                var a = new float[64 * 12]; for (var k = 0; k < a.Length; k++) { var ix = p + 32 + off + k; a[k] = ix >= 0 && ix < s2.Length ? s2[ix] * sg * pol : 0; }
                foreach (var nb in new[] { 5, 8, 11 })
                {
                    var d = new float[nb * 64]; var kk = 0;
                    if (scheme == 0) { for (var j = 0; j < 5; j++) for (var i = 0; i < 64; i++) d[kk++] = a[(27 * i % 64) * 5 + j]; var proc = 5; while (kk < nb * 64) { for (var j = 0; j < 3; j++) for (var i = 0; i < 64; i++) d[kk++] = a[64 * proc + (27 * i % 64) * 3 + j]; proc += 3; } }
                    else { for (var j = 0; j < nb; j++) for (var i = 0; i < 64; i++) d[kk++] = a[(27 * i % 64) * nb + j]; }
                    var v = new float[d.Length]; for (var k = 0; k + 1 < d.Length; k += 2) { v[k] = d[k]; v[k + 1] = -d[k + 1]; }
                    var bits = Ccsds.Conv.Decode(v); var by = new byte[bits.Length / 8];
                    for (var k = 0; k < by.Length; k++) { var x2 = 0; for (var q = 0; q < 8; q++) x2 |= (bits[k * 8 + q] ^ scr2[k * 8 + q]) << q; by[k] = (byte)x2; }
                    if ((by.Length >= 19 && CrcOk(by, 0, 19)) || (by.Length >= 6 && CrcOk(by, 0, 6))) Console.WriteLine($"   HIT off {off} pol{pol} scheme {scheme} nb {nb}: {Convert.ToHexString(by, 0, 20)}");
                }
            }
        }
        if (Environment.GetEnvironmentVariable("AEROMSK_FIT") == "1")
        {
            var best = (1.0, 0, 0, 0f);
            for (var off = -40; off <= 80; off++) foreach (var pol in new[] { 1f, -1f }) foreach (var scheme in new[] { 0, 1 })
            {
                var a = new float[64 * 8]; for (var k = 0; k < a.Length; k++) { var ix = p + 32 + off + k; a[k] = ix >= 0 && ix < s2.Length ? s2[ix] * sg * pol : 0; }
                var nb = 5; var d = new float[nb * 64]; var kk = 0;
                if (scheme == 0) { for (var j = 0; j < 5; j++) for (var i = 0; i < 64; i++) d[kk++] = a[(27 * i % 64) * 5 + j]; }
                else { for (var j = 0; j < nb; j++) for (var i = 0; i < 64; i++) d[kk++] = a[(27 * i % 64) * nb + j]; }
                var v = new float[d.Length]; for (var k = 0; k + 1 < d.Length; k += 2) { v[k] = d[k]; v[k + 1] = -d[k + 1]; }
                var bits = Ccsds.Conv.Decode(v); var rec = Ccsds.Conv.Encode(bits); var bad = 0; var cnt = 0;
                for (var k = 0; k < v.Length - 24 && k < rec.Length; k++) { cnt++; if ((v[k] > 0 ? 1 : 0) != rec[k]) bad++; }
                var fr = bad / (double)cnt; if (fr < best.Item1) best = (fr, off, scheme, pol);
            }
            Console.WriteLine($"   miglior adattamento Viterbi (5 blocchi): errori {best.Item1:0.000} a offset {best.Item2}, schema {best.Item3}, pol {best.Item4}");
        }
        var after = new float[Math.Min(s2.Length - p - 32, 64 * 80)]; for (var k = 0; k < after.Length; k++) after[k] = s2[p + 32 + k] * sg;
        var res = "no";
        // R packet: 5 blocks, 19 bytes with CRC
        var r = DecodeBlocks(after, 5);
        if (r.Length >= 19 && CrcOk(r, 0, 19)) { res = "R packet: " + Convert.ToHexString(r, 0, 19); lastHit = p; }
        else
        {
            // T packet: header of 6 bytes with CRC, then SUs; try block counts 5, 8, 11 ...
            for (var nb = 8; nb * 64 <= after.Length && nb <= 77; nb += 3)
            {
                var t = DecodeBlocks(after, nb); if (t.Length < 6 || !CrcOk(t, 0, 6)) continue;
                var nsu = 0; var valid = 0; var units = new List<byte[]>();
                for (var o = 6; o + 12 <= t.Length; o += 12) { var okk = CrcOk(t, o, 12); if (okk) { valid++; units.Add(t.AsSpan(o, 12).ToArray()); } }
                if (valid > 0) { Console.WriteLine("   T bytes: " + Convert.ToHexString(t) + $" crc-su {string.Join("", Enumerable.Range(0, (t.Length - 6) / 12).Select(q => CrcOk(t, 6 + 12 * q, 12) ? "1" : "0"))}"); res =$"T packet header {Convert.ToHexString(t, 0, 6)} blocks {nb}: {valid} SU validi su {(t.Length - 6) / 12}: types {string.Join(",", units.Select(u => u[0].ToString("X2")))}"; foreach (var u in units) amb.Feed(u); lastHit = p; break; }
            }
        }
        Console.WriteLine($"UW a {p} (corr {c:0}): {res}");
        if (res == "no" && Environment.GetEnvironmentVariable("AEROMSK_DUMP") == "1")
        {
            foreach (var nb in new[] { 5, 8, 11 })
            {
                var t = DecodeBlocks(after, nb); Console.WriteLine($"   msk5/3 nb {nb}: {Convert.ToHexString(t, 0, Math.Min(t.Length, 24))}");
                // generic deinterleave with cols = nb
                var d = new float[nb * 64]; var kk = 0; for (var j = 0; j < nb; j++) for (var i = 0; i < 64; i++) d[kk++] = after[(27 * i % 64) * nb + j];
                var v = new float[d.Length]; for (var k = 0; k + 1 < d.Length; k += 2) { v[k] = d[k]; v[k + 1] = -d[k + 1]; }
                var bits = Ccsds.Conv.Decode(v); var by = new byte[bits.Length / 8]; for (var k = 0; k < by.Length; k++) { var x2 = 0; for (var q = 0; q < 8; q++) x2 |= (bits[k * 8 + q] ^ scr2[k * 8 + q]) << q; by[k] = (byte)x2; }
                Console.WriteLine($"   generic  nb {nb}: {Convert.ToHexString(by, 0, Math.Min(by.Length, 24))}");
            }
        }
    }
    Console.WriteLine($"messaggi {msgsB.Count}");
    foreach (var m in msgsB) Console.WriteLine($"  AES {m.Aes} GES {m.Ges} {m.Registration} {(m.Acars ? m.Label + " " + m.Text.Replace(((char)10).ToString(), " ") : "[non ACARS] " + m.Hex)}");
    return;
}
if (Environment.GetEnvironmentVariable("AEROMSK_PRODUCT") == "1")
{
    var r1 = AeroPMsk.DecodeIq(iq, Fs, bitrate);
    Console.WriteLine($"[prodotto, 48 kHz] candidati {r1.Candidates}, trame {r1.Frames.Count}, messaggi {r1.Messages.Count}");
    // simulate a 240 kS/s SDR recording: signal moved to +20 kHz, linear upsampling x5, 8 bit with a little noise
    var up = 5; var n2 = n0 * up; var raw = new byte[2 * n2]; var rnd = new Random(3);
    for (var m = 0; m < n2; m++)
    {
        var t = (double)m / up; var i0 = Math.Min((int)t, n0 - 2); var fr = t - i0;
        var ar = iq[2 * i0] * (1 - fr) + iq[2 * i0 + 2] * fr; var ai = iq[2 * i0 + 1] * (1 - fr) + iq[2 * i0 + 3] * fr;
        var ang = 2 * Math.PI * 20000 * m / (Fs * up); var cs = Math.Cos(ang); var sn = Math.Sin(ang);
        var xr = (ar * cs - ai * sn) * 0.15 + 0.01 * (rnd.NextDouble() - 0.5); var xi = (ar * sn + ai * cs) * 0.15 + 0.01 * (rnd.NextDouble() - 0.5);
        raw[2 * m] = (byte)Math.Clamp(127.5 + 127.5 * xr, 0, 255); raw[2 * m + 1] = (byte)Math.Clamp(127.5 + 127.5 * xi, 0, 255);
    }
    var tmp = Path.Combine(Path.GetTempPath(), "aeromsk_sim.cu8"); File.WriteAllBytes(tmp, raw);
    var r2 = AeroPMsk.DecodeCu8(tmp, Fs * up, Path.Combine(Path.GetTempPath(), "aeromsk_out"));
    Console.WriteLine($"[prodotto, cu8 240 kS/s] trame {r2.Frames}, messaggi {r2.Messages.Count}");
    foreach (var m in r2.Messages.Where(x => x.Acars && x.Text.Length > 0)) Console.WriteLine($"  {m.Registration} {m.Label} {m.Text.Replace(((char)10).ToString(), " ")}");
    return;
}
const uint UW = 0xE15AE893;
// FM (MSK = CPFSK h 0.5) demodulation: phase change over one bit period, sampled at the best of the 80 offsets (timing re-picked per block)
var L = (int)Math.Round(Fs / bitrate);
var z = new System.Numerics.Complex[n0]; for (var i = 0; i < n0; i++) z[i] = new System.Numerics.Complex(iq[2 * i], iq[2 * i + 1]);
var ph = new double[n0]; // unwrapped phase of z after removing carrier fc
double pa = 0; for (var i = 0; i < n0; i++) { var a = Math.Atan2(z[i].Imaginary, z[i].Real) - 2 * Math.PI * fc * i / Fs; if (i > 0) { var d = a - pa; d -= 2 * Math.PI * Math.Round(d / (2 * Math.PI)); ph[i] = ph[i - 1] + d; } pa = a; }
var yv = new double[n0 - L]; for (var i = 0; i < yv.Length; i++) yv[i] = (ph[i + L] - ph[i]) - 0;
var soft = new List<float>(); var block = 64 * L;
if (tone)
{
    var nn = n0 - L; var ep = new double[nn]; var em = new double[nn];
    // sliding tone correlations over one bit: tones at fc +- R/4 (after the carrier was removed in ph, use z mixed by -fc)
    var zr = new double[n0]; var zi = new double[n0];
    for (var i = 0; i < n0; i++) { var w = -2 * Math.PI * fc * i / Fs; var c = Math.Cos(w); var sn = Math.Sin(w); zr[i] = iq[2 * i] * c - iq[2 * i + 1] * sn; zi[i] = iq[2 * i] * sn + iq[2 * i + 1] * c; }
    double dev = bitrate / 4;
    foreach (var sgn in new[] { 1, -1 })
    {
        var pr = new double[n0 + 1]; var pi2 = new double[n0 + 1];
        for (var i = 0; i < n0; i++) { var w = -2 * Math.PI * sgn * dev * i / Fs; var c = Math.Cos(w); var sn = Math.Sin(w); pr[i + 1] = pr[i] + zr[i] * c - zi[i] * sn; pi2[i + 1] = pi2[i] + zr[i] * sn + zi[i] * c; }
        for (var i = 0; i < nn; i++) { var a = pr[i + L] - pr[i]; var b = pi2[i + L] - pi2[i]; (sgn > 0 ? ep : em)[i] = a * a + b * b; }
    }
    for (var i = 0; i < nn; i++) yv[i] = (ep[i] - em[i]) / (ep[i] + em[i] + 1e-12) * (Math.PI / 2);
}
for (var b0 = 0; b0 + block + L < yv.Length; b0 += block)
{
    var bestO = 0; double bestE = -1;
    for (var o = 0; o < L; o++) { double e = 0; for (var k = 0; k < 64; k++) e += Math.Abs(yv[b0 + o + k * L]); if (e > bestE) { bestE = e; bestO = o; } }
    double m = 0; if (!tone) { for (var k = 0; k < 64; k++) m += yv[b0 + bestO + k * L]; m /= 64; }
    for (var k = 0; k < 64; k++) soft.Add((float)((yv[b0 + bestO + k * L] - m) / (Math.PI / 2)));
}
Console.WriteLine($"{soft.Count} valori FM, rms {Math.Sqrt(soft.Average(v => v * v)):0.00}");
{
    var s = soft.ToArray(); var cols = bitrate < 900 ? 6 : 9; var total = 0; var okFrames = 0; var msgs = new List<AeroMessages.Message>(); var am = new AeroMessages { OnMessage = msgs.Add };
    var seenPos = new HashSet<int>();
    for (var p = 0; p + 32 + 1168 < s.Length; p++)
    {
        double c = 0; for (var k = 0; k < 32; k++) c += (((UW >> (31 - k)) & 1) != 0 ? 1 : -1) * Math.Sign(s[p + k]);
        if (Math.Abs(c) < 22) continue;
        var sg = c > 0 ? 1f : -1f; var vals = new float[1168]; for (var k = 0; k < 1168; k++) vals[k] = s[p + 32 + k] * sg;
        var header = 0; for (var k = 0; k < 16; k++) header = (header << 1) | (vals[k] > 0 ? 1 : 0);
        var coded = new float[1152]; Array.Copy(vals, 16, coded, 0, 1152);
        var d = new float[1152]; var blocks = 1152 / (64 * cols);
        for (var b = 0; b < blocks; b++) for (var j2 = 0; j2 < cols; j2++) for (var i2 = 0; i2 < 64; i2++) d[b * 64 * cols + j2 * 64 + i2] = coded[b * 64 * cols + (27 * i2 % 64) * cols + j2];
        var v = new float[1152]; for (var k = 0; k + 1 < 1152; k += 2) { v[k] = d[k]; v[k + 1] = -d[k + 1]; }
        var bits = Ccsds.Conv.Decode(v);
        var scr = new byte[600]; var st = new[] { 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 1, 0, 0, 1 };
        for (var k = 0; k < scr.Length; k++) { var fb = st[0] ^ st[14]; scr[k] = (byte)fb; for (var q = 14; q > 0; q--) st[q] = st[q - 1]; st[0] = fb; }
        var nb = Math.Min(bits.Length, 576); var by = new byte[nb / 8];
        for (var k = 0; k < by.Length; k++) { var x2 = 0; for (var q = 0; q < 8; q++) x2 |= (bits[k * 8 + q] ^ scr[k * 8 + q]) << q; by[k] = (byte)x2; }
        var ok = 0; var units = new List<byte[]>();
        for (var o = 0; o + 12 <= by.Length; o += 12)
        {
            var crc = 0xFFFF; for (var k = 0; k < 10; k++) { crc ^= by[o + k]; for (var q = 0; q < 8; q++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1; }
            crc ^= 0xFFFF; if (crc == (by[o + 10] | (by[o + 11] << 8))) { ok++; units.Add(by.AsSpan(o, 12).ToArray()); }
        }
        total++; if (ok > 0) { okFrames++; Console.WriteLine($"pos {p} corr {c:0} header {header:X4} SU validi {ok}/{by.Length / 12}: types {string.Join(",", units.Select(u => u[0].ToString("X2")))}"); foreach (var u in units) am.Feed(u); }
    }
    Console.WriteLine($"candidati {total}, con SU validi {okFrames}, messaggi {msgs.Count}");
    foreach (var m in msgs) Console.WriteLine($"  AES {m.Aes} GES {m.Ges} {m.Registration} {(m.Acars ? m.Label + " " + m.Text.Replace(((char)10).ToString(), " ") : "[non ACARS] " + m.Hex)}");
}
return;
static void Fft(double[] re, double[] im)
{
    var n = re.Length;
    for (int i = 1, j = 0; i < n; i++) { var bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit; if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); } }
    for (var len = 2; len <= n; len <<= 1)
    {
        var ang = -2 * Math.PI / len; double wr = Math.Cos(ang), wi = Math.Sin(ang);
        for (var i = 0; i < n; i += len)
        {
            double cr = 1, ci = 0;
            for (var k = 0; k < len / 2; k++)
            {
                var a = i + k; var b = i + k + len / 2; var tr = re[b] * cr - im[b] * ci; var ti = re[b] * ci + im[b] * cr;
                re[b] = re[a] - tr; im[b] = im[a] - ti; re[a] += tr; im[a] += ti; var ncr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = ncr;
            }
        }
    }
}
