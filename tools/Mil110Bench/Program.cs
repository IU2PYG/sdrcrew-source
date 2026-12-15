using System.Numerics;
using SDRCrew.Web.Services.Modes;

// MIL-STD-188-110A bench.   Mil110Bench --probe file.wav     preamble search and data scrambler probe
var path = args.Length > 1 ? args[1] : args[0];
var data = File.ReadAllBytes(path);
var pcm = new short[(data.Length - 44) / 2];
Buffer.BlockCopy(data, 44, pcm, 0, pcm.Length * 2);
if (args[0] == "--dec" || args[0] == "--dect")
{
    var dec = new Mil110aDecoder();
    if (args[0] == "--dect") dec.Trace = s => Console.WriteLine("  . " + s);
    dec.Text += t => Console.Write(t);
    dec.Info += t => Console.WriteLine("  [info] " + t);
    for (var p = 0; p < pcm.Length; p += 800) dec.Feed(pcm.AsSpan(p, Math.Min(800, pcm.Length - p)));
    Console.WriteLine();
    return;
}
var bb = new Baseband4Sps();
for (var p = 0; p < pcm.Length; p += 800) bb.Feed(pcm.AsSpan(p, Math.Min(800, pcm.Length - p)));
Console.WriteLine($"samples at 9600 Hz: {bb.End}");

// known part of a preamble segment: channel symbols 0 1 3 0 1 3 1 2 0 = 9 * 32 tribits, scrambled with the sync scrambler
var cs = new[] { 0, 1, 3, 0, 1, 3, 1, 2, 0 };
var refTri = new List<int>();
foreach (var c in cs) refTri.AddRange(Mil110aTables.ChannelPattern(c));
var R = new Complex[refTri.Count];
for (var k = 0; k < R.Length; k++) R[k] = Complex.FromPolarCoordinates(1, Math.PI / 4 * ((refTri[k] + Mil110aTables.SyncScr[k % 32]) % 8));

// search over one segment (480 symbols = 1920 samples)
const int SegLen = 1920;
double best = 0; var bo = 0;
var nseg = 3;
for (var o = 0; o < SegLen; o++)
{
    double sc = 0;
    for (var s = 0; s < nseg; s++)
    {
        var b = o + s * SegLen;
        if (b + R.Length * 4 + 8 >= bb.End) { sc = 0; break; }
        Complex s1 = 0; double s2 = 0; Complex prev = default; double pa = 0;
        for (var k = 0; k < R.Length; k++)
        {
            var v = bb[b + k * 4] * Complex.Conjugate(R[k]);
            if (k > 0) { s1 += v * Complex.Conjugate(prev); s2 += v.Magnitude * pa; }
            prev = v; pa = v.Magnitude;
        }
        sc += s1.Magnitude / (s2 + 1e-9);
    }
    if (sc > best) { best = sc; bo = o; }
}
Console.WriteLine($"best offset {bo} score {best / nseg:0.000}");
// carrier from the lag-1 products over the known part, phase from the coherent sum
double w;
{
    Complex s1 = 0, prev = default;
    for (var k = 0; k < R.Length; k++) { var v = bb[bo + k * 4] * Complex.Conjugate(R[k]); if (k > 0) s1 += v * Complex.Conjugate(prev); prev = v; }
    w = Math.Atan2(s1.Imaginary, s1.Real);
}
Console.WriteLine($"carrier {w * 2400 / (2 * Math.PI):0.0} Hz");
Complex Rot(int symAbs) => Complex.FromPolarCoordinates(1, -w * symAbs);
// refine phase over the known 288 symbols of segment 0
Complex acc = 0;
for (var k = 0; k < R.Length; k++) acc += bb[bo + k * 4] * Rot(k) * Complex.Conjugate(R[k]);
var ph0 = Complex.Conjugate(acc / acc.Magnitude);
Complex Sym(int symAbs) => bb[bo + symAbs * 4] * Rot(symAbs) * ph0;
var nSeg = (int)((bb.End - bo) / SegLen);
for (var sg = 0; sg < Math.Min(nSeg, 30); sg++)
{
    var line = "";
    for (var j = 0; j < 15; j++)
    {
        var bestC = -1; double bestS = 0;
        for (var c = 0; c < 8; c++)
        {
            var pat = Mil110aTables.ChannelPattern(c);
            Complex a = 0;
            for (var k = 0; k < 32; k++)
            {
                var sym = sg * 480 + j * 32 + k;
                a += Sym(sym) * Complex.Conjugate(Complex.FromPolarCoordinates(1, Math.PI / 4 * ((pat[k] + Mil110aTables.SyncScr[k]) % 8)));
            }
            if (a.Magnitude > bestS) { bestS = a.Magnitude; bestC = c; }
        }
        line += bestC;
    }
    Console.WriteLine($"seg {sg}: {line}");
}

// ---- data phase: raw phase numbers of the known (probe) symbols ----
{
    // find the segment with count 0: the data starts right after it (use the first one whose C symbols are 4,4,4)
    int endSeg = -1;
    for (var sg = 0; sg < nSeg && endSeg < 0; sg++)
    {
        int[] cc = new int[3];
        for (var q = 0; q < 3; q++)
        {
            var bestC = -1; double bestS = 0;
            for (var c = 0; c < 8; c++)
            {
                var pat = Mil110aTables.ChannelPattern(c); Complex a = 0;
                for (var k = 0; k < 32; k++) a += Sym(sg * 480 + (11 + q) * 32 + k) * Complex.Conjugate(Complex.FromPolarCoordinates(1, Math.PI / 4 * ((pat[k] + Mil110aTables.SyncScr[k]) % 8)));
                if (a.Magnitude > bestS) { bestS = a.Magnitude; bestC = c; }
            }
            cc[q] = bestC;
        }
        if (cc[0] == 4 && cc[1] == 4 && cc[2] == 4) endSeg = sg;
    }
    Console.WriteLine($"last preamble segment: {endSeg}");
    if (endSeg >= 0)
    {
        var d0 = (endSeg + 1) * 480;
        var per = args.Length > 2 ? int.Parse(args[2]) : 48; var unk = args.Length > 3 ? int.Parse(args[3]) : 32;
        for (var f = 0; f < 8; f++)
        {
            var line = "";
            for (var k = 0; k < per; k++)
            {
                var sy = d0 + f * per + k; if (bo + sy * 4 + 8 >= bb.End) break;
                var z = Sym(sy); var n = (int)(Math.Round(Math.Atan2(z.Imaginary, z.Real) / (Math.PI / 4)) % 8 + 8) % 8;
                line += (k == unk ? " | " : "") + n;
            }
            Console.WriteLine($"frame {f}: {line}   (symbols {f * per}..)");
        }
        Console.WriteLine("candidate data scrambler, first 160: " + string.Join("", Mil110aTables.DataScr));
    }
}

// ---- brute-force search of the data scrambler generator on the observed probe symbols ----
if (args[0] == "--scr")
{
    var per = 48; var unk = 32;
    // observed phase number per symbol (probe symbols only are used)
    var obsPos = new List<int>(); var obsVal = new List<int>();
    {
        int endSeg = -1; // reuse: the segment with 4,4,4 found by the block above is not exported, so recompute quickly
        for (var sg = 0; sg < nSeg && endSeg < 0; sg++)
        {
            int[] cc = new int[3];
            for (var q = 0; q < 3; q++)
            {
                var bestC = -1; double bestS = 0;
                for (var c = 0; c < 8; c++)
                {
                    var pat = Mil110aTables.ChannelPattern(c); Complex a = 0;
                    for (var k = 0; k < 32; k++) a += Sym(sg * 480 + (11 + q) * 32 + k) * Complex.Conjugate(Complex.FromPolarCoordinates(1, Math.PI / 4 * ((pat[k] + Mil110aTables.SyncScr[k]) % 8)));
                    if (a.Magnitude > bestS) { bestS = a.Magnitude; bestC = c; }
                }
                cc[q] = bestC;
            }
            if (cc[0] == 4 && cc[1] == 4 && cc[2] == 4) endSeg = sg;
        }
        var d0 = (endSeg + 1) * 480;
        for (var f = 0; f < 10; f++)
            for (var k = unk; k < per; k++)
            {
                var sy = f * per + k; if (bo + (d0 + sy) * 4 + 8 >= bb.End) break;
                var z = Sym(d0 + sy); obsPos.Add(sy); obsVal.Add((int)(Math.Round(Math.Atan2(z.Imaginary, z.Real) / (Math.PI / 4)) % 8 + 8) % 8);
            }
    }
    Console.WriteLine($"{obsPos.Count} observed probe symbols");
    Search(obsPos, obsVal);

}

if (args[0] == "--phase")
{
    {
        var line = "";
        for (var sg = 0; sg < 24; sg++)
        {
            double bs = 0; var bd = 0;
            for (var d = -12; d <= 12; d++)
            {
                var b = bo + sg * SegLen + d; if (b + R.Length * 4 + 8 >= bb.End) break;
                Complex s1 = 0; double s2 = 0; Complex prev = default; double pa = 0;
                for (var k = 0; k < R.Length; k++) { var v = bb[b + k * 4] * Complex.Conjugate(R[k]); if (k > 0) { s1 += v * Complex.Conjugate(prev); s2 += v.Magnitude * pa; } prev = v; pa = v.Magnitude; }
                var sc = s1.Magnitude / (s2 + 1e-9); if (sc > bs) { bs = sc; bd = d; }
            }
            line += $" {bd}/{bs:0.00}";
        }
        Console.WriteLine("best shift per segment (samples/coherence):" + line);
    }
    for (var sg = 0; sg < 2; sg++)
    {
        var line = "";
        double prevPh = 0;
        for (var g = 0; g < 18; g++)
        {
            Complex a = 0; double mg = 0;
            for (var k = g * 16; k < g * 16 + 16; k++) { var v = bb[bo + sg * SegLen + k * 4] * Complex.Conjugate(R[k]); a += v; mg += v.Magnitude; }
            var ph = Math.Atan2(a.Imaginary, a.Real) * 180 / Math.PI;
            line += $" {ph,5:0}/{a.Magnitude / Math.Max(mg, 1e-9):0.00}";
        }
        Console.WriteLine($"seg {sg} (phase deg / coherence per 16 symbols): {line}");
    }
}
if (args[0] == "--evm")
{
    double e = 0; for (var k = 0; k < 288; k++) { var d = Sym(k) - R[k]; e += d.Magnitude * d.Magnitude; }
    Console.WriteLine($"preamble EVM (seg0, mean square): {e / 288:0.000}");
    // angular scatter of data-phase symbols from the nearest multiple of 45 degrees
    for (var g = 0; g < 12; g++)
    {
        double sd = 0; var n = 0;
        for (var k = 0; k < 40; k++) { var sy = (3 + g) * 48 * 0 + 1440 + g * 40 + k; if (bo + sy * 4 + 8 >= bb.End) break; var z = Sym(sy) * Complex.Conjugate(Sym(sy - 1)); var a = Math.Atan2(z.Imaginary, z.Real) / (Math.PI / 4); var dev = a - Math.Round(a); sd += dev * dev; n++; }
        Console.WriteLine($"symbols {1440 + g * 40}..: rms deviation from 45-degree grid {Math.Sqrt(sd / Math.Max(n, 1)):0.00} (0.29 = random)");
    }
}

if (args[0] == "--timing")
{
    for (var sh10 = -20; sh10 <= 20; sh10 += 2)
    {
        double sd = 0; var n = 0;
        Complex At(int sy) { var pos = bo + sy * 4 + sh10 / 10.0; var i0 = (int)Math.Floor(pos); var mu = pos - i0; return (bb[i0] * (1 - mu) + bb[i0 + 1] * mu) * Rot(sy) * ph0; }
        for (var sy = 1441; sy < 1900; sy++) { var z = At(sy) * Complex.Conjugate(At(sy - 1)); var a = Math.Atan2(z.Imaginary, z.Real) / (Math.PI / 4); var dev = a - Math.Round(a); sd += dev * dev; n++; }
        Console.WriteLine($"shift {sh10 / 10.0,5:0.0} samples: rms {Math.Sqrt(sd / n):0.000}");
    }
}

if (args[0] == "--mag")
{
    foreach (var start in new[] { 100, 1440 })
    {
        Console.WriteLine($"-- symbols {start}.. : |z| at 4 samples per symbol, and phase (deg) at sample 0");
        for (var sy = start; sy < start + 24; sy++)
        {
            var line = "";
            for (var q = 0; q < 4; q++) line += $"{bb[bo + sy * 4 + q].Magnitude,7:0}";
            var z = Sym(sy); line += $"   ph {Math.Atan2(z.Imaginary, z.Real) * 180 / Math.PI,6:0}";
            Console.WriteLine(line);
        }
    }
}

static Complex[]? Solve(Complex[,] A, Complex[] b, int n)
{
    var m = new Complex[n, n + 1];
    for (var i = 0; i < n; i++) { for (var j = 0; j < n; j++) m[i, j] = A[i, j]; m[i, n] = b[i]; }
    for (var c = 0; c < n; c++)
    {
        var piv = c; var pm = m[c, c].Magnitude;
        for (var r = c + 1; r < n; r++) if (m[r, c].Magnitude > pm) { pm = m[r, c].Magnitude; piv = r; }
        if (pm < 1e-18) return null;
        if (piv != c) for (var j = c; j <= n; j++) { var t = m[c, j]; m[c, j] = m[piv, j]; m[piv, j] = t; }
        for (var r = c + 1; r < n; r++) { var f = m[r, c] / m[c, c]; if (f == Complex.Zero) continue; for (var j = c; j <= n; j++) m[r, j] -= f * m[c, j]; }
    }
    var x = new Complex[n];
    for (var i = n - 1; i >= 0; i--) { Complex s = m[i, n]; for (var j = i + 1; j < n; j++) s -= m[i, j] * x[j]; x[i] = s / m[i, i]; }
    return x;
}

if (args[0] == "--eq")
{
    int[] offs = { -8, -6, -4, -2, 0, 2, 4, 6, 8 }; var T = offs.Length;
    var train = new List<int>(); var want = new List<Complex>();
    for (var sg = 0; sg < 3; sg++) for (var k = 0; k < 288; k++) { train.Add(sg * 480 + k); want.Add(R[k]); }
    var ref0 = 720;
    Complex Tap(int sy, int j, double ww) => bb[bo + sy * 4 + offs[j]] * Complex.FromPolarCoordinates(1, -ww * ((sy - ref0) + offs[j] / 4.0));
    double Fit(double ww, out Complex[]? wv)
    {
        var A = new Complex[T, T]; var bv = new Complex[T];
        for (var r = 0; r < train.Count; r++)
        {
            var u = new Complex[T]; for (var j = 0; j < T; j++) u[j] = Tap(train[r], j, ww);
            for (var i = 0; i < T; i++) { var uc = Complex.Conjugate(u[i]); bv[i] += uc * want[r]; for (var j = 0; j < T; j++) A[i, j] += uc * u[j]; }
        }
        double tr = 0; for (var i = 0; i < T; i++) tr += A[i, i].Real;
        for (var i = 0; i < T; i++) A[i, i] += 1e-3 * tr / T;
        wv = Solve(A, bv, T); if (wv == null) return 1e9;
        double e = 0, p = 0;
        for (var r = 0; r < train.Count; r++) { Complex y = 0; for (var j = 0; j < T; j++) y += Tap(train[r], j, ww) * wv[j]; e += (y - want[r]).Magnitude * (y - want[r]).Magnitude; p += want[r].Magnitude * want[r].Magnitude; }
        return e / p;
    }
    double bestW = w, bestE = 1e9; Complex[]? bestWv = null;
    for (var ww = w - 0.02; ww <= w + 0.02; ww += 0.0005) { var e = Fit(ww, out var wv); if (e < bestE) { bestE = e; bestW = ww; bestWv = wv; } }
    Console.WriteLine($"equaliser fit error {bestE:0.000} at carrier {bestW * 2400 / (2 * Math.PI):0.00} Hz (lag-1 estimate {w * 2400 / (2 * Math.PI):0.00} Hz)");
    // apply to the data region
    Complex Y(int sy) { Complex y = 0; for (var j = 0; j < T; j++) y += Tap(sy, j, bestW) * bestWv![j]; return y; }
    var d0 = 1440;
    for (var f = 0; f < 12; f++)
    {
        var line = ""; double sd = 0;
        for (var k = 0; k < 48; k++)
        {
            var y = Y(d0 + f * 48 + k); var a = Math.Atan2(y.Imaginary, y.Real) / (Math.PI / 4); var n = ((int)Math.Round(a) % 8 + 8) % 8;
            line += (k == 32 ? " | " : "") + n; if (k >= 32) { var dv = a - Math.Round(a); sd += dv * dv; }
        }
        Console.WriteLine($"frame {f}: {line}   probe rms {Math.Sqrt(sd / 16):0.00}");
    }
    var per2 = args.Length > 2 ? int.Parse(args[2]) : 48; var unk2 = args.Length > 3 ? int.Parse(args[3]) : 32;
    var op = new List<int>(); var ov = new List<int>();
    for (var sy = 0; sy < 600; sy++)
    {
        if (sy % per2 < unk2) continue; if (bo + (d0 + sy) * 4 + 16 >= bb.End) break;
        var y = Y(d0 + sy); var n = ((int)Math.Round(Math.Atan2(y.Imaginary, y.Real) / (Math.PI / 4)) % 8 + 8) % 8; op.Add(sy); ov.Add(n);
    }
    Console.WriteLine($"{op.Count} probe symbols observed");
    { var dict = new Dictionary<int, int>(); for (var i = 0; i < op.Count; i++) dict[op[i]] = ov[i];
      int same = 0, tot = 0; foreach (var kv in dict) if (dict.TryGetValue(kv.Key + 160, out var v2)) { tot++; if (v2 == kv.Value) same++; }
      Console.WriteLine($"period-160 check: {same}/{tot} equal");
      for (var q = 0; q < 160; q++) { if (q % 20 == 0) Console.Write("|pos " + q + ": "); Console.Write(dict.TryGetValue(q, out var vv) ? vv.ToString() : "."); } Console.WriteLine(); }
    Search(op, ov);
}

static void Search(List<int> obsPos0, List<int> obsVal0)
{
    // fold onto one 160-symbol period and keep the value seen most often (needs >= 2 observations, or all agreeing)
    var votes = new Dictionary<int, int[]>();
    for (var i = 0; i < obsPos0.Count; i++) { var q = obsPos0[i] % 160; if (!votes.TryGetValue(q, out var v)) votes[q] = v = new int[8]; v[obsVal0[i]]++; }
    var obsPos = new List<int>(); var obsVal = new List<int>();
    foreach (var kv in votes.OrderBy(k => k.Key)) { var best = 0; for (var t = 1; t < 8; t++) if (kv.Value[t] > kv.Value[best]) best = t; var tot = kv.Value.Sum(); if (kv.Value[best] * 2 > tot || tot == 1) { obsPos.Add(kv.Key); obsVal.Add(best); } }
    Console.WriteLine($"{obsPos.Count} folded probe symbols");
    var found = 0;
    foreach (var init in new[] { 0xBAD, 0xB5D })
    foreach (var dir in new[] { 0, 1, 2, 3 })
    for (var mask = 1; mask < 4096; mask++)
    {
        // register snapshots after 8*(n+1) shifts, n = 0..159 (period 160)
        var sr = init; var snap = new int[160];
        for (var n = 0; n < 160; n++)
        {
            for (var i = 0; i < 8; i++)
            {
                if (dir == 0) { var c = (sr >> 11) & 1; sr = (sr << 1) & 0xFFF; if (c != 0) sr ^= mask; }
                else if (dir == 1) { var c = sr & 1; sr >>= 1; if (c != 0) sr ^= mask; }
                else if (dir == 2) { var c = System.Numerics.BitOperations.PopCount((uint)(sr & mask)) & 1; sr = ((sr << 1) | c) & 0xFFF; }
                else { var c = System.Numerics.BitOperations.PopCount((uint)(sr & mask)) & 1; sr = (sr >> 1) | (c << 11); }
            }
            snap[n] = sr;
        }
        for (var a = 0; a < 12; a++) for (var b = 0; b < 12; b++) for (var c2 = 0; c2 < 12; c2++)
        {
            if (a == b || b == c2 || a == c2) continue;
            // value = bit a * 4 + bit b * 2 + bit c2
            for (var off = 0; off < 8; off++)
            {
                var bad = 0; var tested = 0;
                for (var j = 0; j < obsPos.Count && bad <= 5; j++)
                {
                    var s = snap[obsPos[j] % 160]; var v = (((s >> a) & 1) << 2) | (((s >> b) & 1) << 1) | ((s >> c2) & 1);
                    if (((v + off) & 7) != obsVal[j]) bad++; tested++;
                    
                }
                if (bad <= 5) { Console.WriteLine($"FOUND init={init:X3} dir={dir} mask={mask:X3} out=({a},{b},{c2}) off={off} bad={bad}/{tested}"); found++; }
            }
        }
    }
    Console.WriteLine($"candidates: {found}");
}
