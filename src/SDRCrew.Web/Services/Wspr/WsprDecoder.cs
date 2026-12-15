using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Wspr
{
    /// <summary>One decoded WSPR message (type 1, type 2 with a prefix or suffix and no locator, or type 3 with the callsign in angle brackets: "&lt;...&gt;" when its hash has not been heard yet).</summary>
    public sealed record WsprDecode(string Call, string Grid, int PowerDbm, double SnrDb, double Dt, double FrequencyHz, double DriftHzPerMin, double PathMetric, double Agreement = 0)
    {
        public string Text => Grid.Length == 0 ? $"{Call} {PowerDbm}" : $"{Call} {Grid} {PowerDbm}";
    }

    /// <summary>
    /// Native WSPR receiver. The two-minute recording (12 kHz) becomes a complex baseband of 375 samples per second around 1500 Hz (one FFT over the whole file, a 200 Hz window, one inverse FFT): one symbol is
    /// exactly 256 samples there and the tone spacing exactly one bin of a 256 point DFT. Candidates come from the correlation of the 162 sync bits with the tone energies. Each candidate is cut out into a narrow band
    /// (46.875 samples per second, 32 per symbol), refined in frequency, time and drift on the sync bits, turned into soft decisions and decoded with a sequential (Fano) decoder.
    /// The soft decisions come in three flavours (single symbols, and coherent blocks of 3 and 5 symbols: the phase advance of every symbol is the same whatever its tone, so the tone sequences of a block can be
    /// summed coherently), which is worth about 2 dB. Every decoded signal is rebuilt and subtracted before the next pass.
    /// </summary>
    public sealed class WsprDecoder
    {
        public const int Sps = 256, BasebandRate = 375, Syms = WsprCodec.Symbols, Dec = 8, LSps = Sps / Dec;
        public const double Df = 375.0 / 256, LRate = BasebandRate / (double)Dec;
        public double CenterHz { get; set; } = 1500;
        public double HalfBandHz { get; set; } = 100;
        public int MaxCandidates { get; set; } = EnvInt("WSPR_MAXC", 60);
        public double MinScore { get; set; } = EnvDouble("WSPR_MINSCORE", 70);
        public double FanoDelta { get; set; } = EnvDouble("WSPR_DELTA", 2.0);
        public int FanoCycles { get; set; } = EnvInt("WSPR_CYCLES", 20000);
        public double DeepScore { get; set; } = EnvDouble("WSPR_DEEPSCORE", 100);
        public int FanoCyclesDeep { get; set; } = EnvInt("WSPR_DEEPCYCLES", 400000);
        public int DeepMax { get; set; } = EnvInt("WSPR_DEEPMAX", 10);
        /// <summary>A path that barely climbs is as likely to be noise as a message: there is no CRC in WSPR, so this is the only guard.</summary>
        public double MinMetric { get; set; } = EnvDouble("WSPR_MINMETRIC", 1.5);
        public int Passes { get; set; } = EnvInt("WSPR_PASSES", 2);
        public int[] BlockSizes { get; set; } = (Environment.GetEnvironmentVariable("WSPR_BLOCKS") ?? "1,3,5").Split(',').Select(int.Parse).ToArray();
        public int LocalHalf { get; set; } = EnvInt("WSPR_LOCAL", 24);
        public bool Jitter { get; set; } = Environment.GetEnvironmentVariable("WSPR_JITTER") != "0";
        public static Action<string>? Trace;
        public readonly long[] Ms = new long[6];                                           // diagnostics: baseband, coarse, refine, quick decode, deep decode, subtraction
        public long Evals, Refines;
        private const int Pad = 2 * Sps;
        private const double Clip = 40;

        private static int EnvInt(string n, int d) => int.TryParse(Environment.GetEnvironmentVariable(n), out var v) ? v : d;
        private static double EnvDouble(string n, double d) => double.TryParse(Environment.GetEnvironmentVariable(n), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : d;

        // ---------- baseband ----------
        public static Complex[] Baseband(ReadOnlySpan<float> x, double centerHz, out int validLength)
        {
            var nfft = 1 << 21; while (nfft < x.Length) nfft <<= 1;
            var buf = new Complex[nfft];
            for (var i = 0; i < x.Length; i++) buf[i] = x[i];
            Fft.Transform(buf, false);
            var m = nfft / 32; var o = new Complex[m]; var c = (int)Math.Round(centerHz / 12000.0 * nfft);
            for (var j = -m / 2; j < m / 2; j++)
            {
                var a = Math.Abs(j) / (double)(m / 2); var w = a < 0.8 ? 1.0 : 0.5 * (1 + Math.Cos(Math.PI * (a - 0.8) / 0.2));
                var src = c + j; if (src < 0 || src >= nfft) continue;
                o[(j + m) % m] = buf[src] * w;
            }
            Fft.Transform(o, true);
            var scale = 1.0 / nfft; for (var i = 0; i < m; i++) o[i] *= scale;
            validLength = Math.Min(m, x.Length / 32);
            return o;
        }

        // ---------- demodulation at the full baseband rate (tests, subtraction) ----------
        private static readonly Complex[] Tab = BuildTab(Sps);
        private static readonly Complex[] LTab = BuildTab(LSps);
        private static Complex[] BuildTab(int n)
        {
            var t = new Complex[4 * n];
            for (var k = 0; k < 4; k++) for (var i = 0; i < n; i++) t[k * n + i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * k * i / n);
            return t;
        }

        /// <summary>Energies of the four tones for each of the 162 symbols: e[4k + tone] (and the complex values, de-rotated by the symbol phase advance, in z). Frequency is relative to the baseband centre, drift is the total shift over the message.</summary>
        public static void Energies(Complex[] y, int len, double f0, int s0, double drift, double[] e, Complex[]? z = null) =>
            Demod(y, len, Sps, Tab, BasebandRate, f0, s0, drift, e, z);

        private static void Demod(Complex[] y, int len, int sps, Complex[] tab, double rate, double f0, int s0, double drift, double[] e, Complex[]? z)
        {
            double phase = 0;
            Span<double> xr = stackalloc double[sps]; Span<double> xi = stackalloc double[sps];
            var df = rate / sps;
            for (var k = 0; k < Syms; k++)
            {
                var fk = f0 + drift * ((k - 80.5) / 161.0); var start = s0 + sps * k;
                var w = Complex.FromPolarCoordinates(1, -2 * Math.PI * fk / rate); double wr = w.Real, wi = w.Imaginary;
                double pr = 1, pi = 0;
                for (var n = 0; n < sps; n++)
                {
                    var idx = start + n; double vr = 0, vi = 0;
                    if (idx >= 0 && idx < len) { var v = y[idx]; vr = v.Real * pr - v.Imaginary * pi; vi = v.Real * pi + v.Imaginary * pr; }
                    xr[n] = vr; xi[n] = vi;
                    var npr = pr * wr - pi * wi; pi = pr * wi + pi * wr; pr = npr;
                }
                for (var t = 0; t < 4; t++)
                {
                    double ar = 0, ai = 0; var tb = t * sps;
                    for (var n = 0; n < sps; n++) { var c = tab[tb + n]; ar += xr[n] * c.Real - xi[n] * c.Imaginary; ai += xr[n] * c.Imaginary + xi[n] * c.Real; }
                    e[4 * k + t] = ar * ar + ai * ai;
                    if (z != null) z[4 * k + t] = new Complex(ar, ai) * Complex.FromPolarCoordinates(1, -phase);
                }
                phase += 2 * Math.PI * fk / df;          // the tone number adds whole turns per symbol: the phase advance is that of the tone-0 frequency
            }
        }

        // ---------- one candidate cut out into a narrow band ----------
        private sealed class Local { public Complex[] Y = Array.Empty<Complex>(); public int Len; public double Fc; }

        private static readonly double[] Fir = DesignFir(129, 14.0);
        private static double[] DesignFir(int n, double cutHz)
        {
            var h = new double[n]; var mid = n / 2; double sum = 0;
            for (var i = 0; i < n; i++)
            {
                var t = i - mid; var x = 2 * Math.PI * cutHz / BasebandRate * t;
                var s = t == 0 ? 2 * cutHz / BasebandRate : Math.Sin(x) / (Math.PI * t);
                var w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (n - 1));
                h[i] = s * w; sum += h[i];
            }
            for (var i = 0; i < n; i++) h[i] /= sum;
            return h;
        }

        private static Local Extract(Complex[] y, int len, double fc)
        {
            var mixed = new Complex[len]; var w = Complex.FromPolarCoordinates(1, -2 * Math.PI * fc / BasebandRate); Complex ph = Complex.One;
            for (var i = 0; i < len; i++) { mixed[i] = y[i] * ph; ph *= w; if ((i & 1023) == 1023) ph /= ph.Magnitude; }
            var n = len / Dec; var o = new Complex[n]; var half = Fir.Length / 2;
            for (var m = 0; m < n; m++)
            {
                double ar = 0, ai = 0; var b = m * Dec - half;
                for (var i = 0; i < Fir.Length; i++) { var idx = b + i; if (idx < 0 || idx >= len) continue; var v = mixed[idx]; ar += v.Real * Fir[i]; ai += v.Imaginary * Fir[i]; }
                o[m] = new Complex(ar, ai);
            }
            return new Local { Y = o, Len = n, Fc = fc };
        }

        private void LocalEnergies(Local l, double f0, int s0, double drift, double[] e, Complex[]? z = null) =>
            Demod(l.Y, l.Len, LSps, LTab, LRate, f0 - l.Fc, (int)Math.Round(s0 / (double)Dec), drift, e, z);

        private static double SyncScore(double[] e)
        {
            double s = 0;
            for (var k = 0; k < Syms; k++)
            {
                var sy = WsprCodec.Sync[k]; var b = 4 * k;
                s += (e[b + sy] + e[b + sy + 2]) - (e[b + 1 - sy] + e[b + 3 - sy]);
            }
            return s;
        }

        private sealed class Cand { public double F; public int S0; public double Drift; public double Score; public double Coarse; }

        // ---------- the search ----------
        private List<Cand> FindCandidates(Complex[] y, int len)
        {
            var frames = (len - Sps) / 64 + 1; if (frames < 4 * Syms + 1) return new List<Cand>();
            const int Nf = 2 * Sps;                                                              // zero padded: half-bin frequency steps
            var pw = new float[frames][]; var buf = new Complex[Nf];
            for (var f = 0; f < frames; f++)
            {
                Array.Clear(buf); Array.Copy(y, f * 64, buf, 0, Sps); Fft.Transform(buf, false);
                var p = new float[Nf]; for (var b = 0; b < Nf; b++) p[b] = (float)(buf[b].Real * buf[b].Real + buf[b].Imaginary * buf[b].Imaginary); pw[f] = p;
            }
            var kLo = (int)Math.Floor(-HalfBandHz / Df * 2) - 2; var kHi = (int)Math.Ceiling(HalfBandHz / Df * 2);
            var sample = new List<float>();
            for (var f = 0; f < frames; f += 3) for (var k = kLo; k <= kHi + 6; k += 3) sample.Add(pw[f][(k + Nf) % Nf]);
            sample.Sort(); var nz = sample[sample.Count / 2] / 0.693;                              // median of an exponential = 0.693 mean
            if (nz <= 0) return new List<Cand>();
            var maxT = frames - 1 - 4 * (Syms - 1);
            // drift hypotheses in half-bins over the whole message; the tone bin of symbol k moves by drift * (k - 80.5) / 161
            var drifts = new[] { 0, -2, 2, -4, 4, -6, 6 }; var shifts = new int[drifts.Length][];
            for (var di = 0; di < drifts.Length; di++) { shifts[di] = new int[Syms]; for (var k = 0; k < Syms; k++) shifts[di][k] = (int)Math.Round(drifts[di] * (k - 80.5) / 161.0); }
            var best = new double[kHi - kLo + 1]; var bestT = new int[kHi - kLo + 1]; var bestD = new int[kHi - kLo + 1];
            for (var k0 = kLo; k0 <= kHi; k0++)
            {
                double bs = double.NegativeInfinity; var bt = 0; var bdi = 0;
                for (var di = 0; di < drifts.Length; di++)
                {
                    var sh = shifts[di]; var tStep = di == 0 ? 1 : 2;
                    for (var t = 0; t <= maxT; t += tStep)
                    {
                        double s = 0;
                        for (var k = 0; k < Syms; k++)
                        {
                            var p = pw[t + 4 * k]; var b0 = k0 + sh[k];
                            var i0 = (b0 + Nf) % Nf; var i1 = (b0 + 2 + Nf) % Nf; var i2 = (b0 + 4 + Nf) % Nf; var i3 = (b0 + 6 + Nf) % Nf;
                            s += WsprCodec.Sync[k] == 1 ? (p[i1] + p[i3] - p[i0] - p[i2]) : (p[i0] + p[i2] - p[i1] - p[i3]);
                        }
                        if (s > bs) { bs = s; bt = t; bdi = di; }
                    }
                }
                best[k0 - kLo] = bs / nz; bestT[k0 - kLo] = bt; bestD[k0 - kLo] = drifts[bdi];
            }
            var list = new List<Cand>();
            for (var i = 0; i < best.Length; i++)
            {
                if (best[i] < MinScore) continue;
                var ok = true;
                for (var d = -2; d <= 2 && ok; d++) { var j = i + d; if (d != 0 && j >= 0 && j < best.Length && best[j] > best[i]) ok = false; }
                // the hypothesis frequency is that of the first symbol's tone 0 shifted to the message centre: k0 is the centre bin
                if (ok) list.Add(new Cand { F = (kLo + i) * Df / 2, S0 = bestT[i] * 64, Score = best[i], Coarse = best[i], Drift = bestD[i] * Df / 2 });
            }
            return list.OrderByDescending(c => c.Score).Take(MaxCandidates).ToList();
        }

        /// <summary>Pattern search of frequency, start time and drift on the sync correlation, on the narrow-band copy.</summary>
        private void Refine(Local l, Cand c)
        {
            Refines++;
            var e = new double[4 * Syms];
            double Score(double f, int s0, double dr) { Evals++; LocalEnergies(l, f, s0, dr, e); return SyncScore(e); }
            var best = Score(c.F, c.S0, c.Drift);
            // a drifting signal smears over several bins and the score has no slope to follow: look at a grid of drifts and centre frequencies first
            var f0 = c.F; var d0 = c.Drift;
            foreach (var dr in new[] { -4.0, -3.0, -2.0, -1.0, 0.0, 1.0, 2.0, 3.0, 4.0 })
                foreach (var dfq in new[] { -2.0, -1.0, 0.0, 1.0, 2.0 })
                {
                    if (dr == 0 && dfq == 0) continue;
                    var v = Score(c.F + dfq, c.S0, dr); if (v > best) { best = v; d0 = dr; f0 = c.F + dfq; }
                }
            c.Drift = d0; c.F = f0;
            double df = 0.3, dd = 0.6; var ds = 16;
            for (var level = 0; level < 5; level++)
            {
                bool improved;
                do
                {
                    improved = false;
                    foreach (var sg in new[] { -1, 1 })
                    {
                        var v = Score(c.F + sg * df, c.S0, c.Drift); if (v > best) { best = v; c.F += sg * df; improved = true; }
                        v = Score(c.F, c.S0 + sg * ds, c.Drift); if (v > best) { best = v; c.S0 += sg * ds; improved = true; }
                        v = Score(c.F, c.S0, c.Drift + sg * dd); if (v > best) { best = v; c.Drift += sg * dd; improved = true; }
                    }
                } while (improved);
                df /= 2; dd /= 2; if (ds > 8) ds /= 2;                                           // time steps stop at one narrow-band sample (8 baseband samples)
            }
            c.Score = best;
        }

        // ---------- soft decisions ----------
        private static double LnI0(double x)
        {
            if (x < 3.75) { var t = x * x / 14.0625; return Math.Log(1 + t * (3.5156229 + t * (3.0899424 + t * (1.2067492 + t * (0.2659732 + t * (0.0360768 + t * 0.0045813)))))); }
            var u = 3.75 / x;
            return x - 0.5 * Math.Log(x) + Math.Log(0.39894228 + u * (0.01328592 + u * (0.00225319 + u * (-0.00157565 + u * (0.00916281 + u * (-0.02057706 + u * (0.02635537 + u * (-0.01647633 + u * 0.00392377))))))));
        }

        /// <summary>LLRs of the 162 coded bits in coded (deinterleaved) order, plus the signal energy estimate and the noise energy per tone.</summary>
        private float[]? SoftBits(double[] e, Complex[] z, int block, out double sig2, out double n2)
        {
            sig2 = 0; n2 = 0;
            double off = 0, on = 0;
            for (var k = 0; k < Syms; k++) { var sy = WsprCodec.Sync[k]; var b = 4 * k; off += e[b + 1 - sy] + e[b + 3 - sy]; on += e[b + sy] + e[b + sy + 2]; }
            n2 = off / (2.0 * Syms);
            sig2 = on / Syms - 2 * n2;
            if (n2 <= 0 || sig2 <= 0) return null;
            // the signal strength may change a lot during the two minutes (fading): estimate it locally from the energy on the sync pair
            var pair = new double[Syms]; for (var k = 0; k < Syms; k++) { var sy = WsprCodec.Sync[k]; pair[k] = e[4 * k + sy] + e[4 * k + sy + 2] - 2 * n2; }
            var ampK = new double[Syms];
            for (var k = 0; k < Syms; k++)
            {
                double acc = 0; var cnt = 0;
                for (var j = Math.Max(0, k - LocalHalf); j <= Math.Min(Syms - 1, k + LocalHalf); j++) { acc += pair[j]; cnt++; }
                ampK[k] = Math.Sqrt(Math.Max(acc / cnt, 0.05 * n2));
            }
            var blk = Math.Max(1, block); var vh = new double[1 << blk]; var llr = new float[Syms];
            for (var k = 0; k < Syms; k++)
            {
                var sy = WsprCodec.Sync[k]; var b = 4 * k; double l;
                if (blk == 1)
                {
                    var a0 = Math.Sqrt(e[b + sy]); var a1 = Math.Sqrt(e[b + sy + 2]);
                    l = LnI0(2 * ampK[k] * a1 / n2) - LnI0(2 * ampK[k] * a0 / n2);
                }
                else
                {
                    // coherent detection over a block of symbols around this one: the 2^blk tone sequences summed with the phase advance removed
                    var start = Math.Min(Math.Max(k - (blk - 1) / 2, 0), Syms - blk); var pos = k - start; var amp = ampK[k];
                    for (var h = 0; h < (1 << blk); h++)
                    {
                        Complex sum = Complex.Zero;
                        for (var j = 0; j < blk; j++) sum += z[4 * (start + j) + WsprCodec.Sync[start + j] + 2 * ((h >> j) & 1)];
                        vh[h] = LnI0(2 * amp * sum.Magnitude / n2);
                    }
                    double m1 = double.NegativeInfinity, m0 = double.NegativeInfinity;
                    for (var h = 0; h < (1 << blk); h++) { if (((h >> pos) & 1) == 1) m1 = Math.Max(m1, vh[h]); else m0 = Math.Max(m0, vh[h]); }
                    double s1 = 0, s0 = 0;
                    for (var h = 0; h < (1 << blk); h++) { if (((h >> pos) & 1) == 1) s1 += Math.Exp(vh[h] - m1); else s0 += Math.Exp(vh[h] - m0); }
                    l = (m1 + Math.Log(s1)) - (m0 + Math.Log(s0));
                }
                llr[k] = (float)Math.Max(-Clip, Math.Min(Clip, l));
            }
            var coded = new float[Syms];
            for (var p = 0; p < Syms; p++) coded[p] = llr[WsprCodec.Interleave[p]];
            return coded;
        }

        // ---------- decoding ----------
        private WsprDecode? TryDecode(Local l, Cand c, int cycles)
        {
            var e = new double[4 * Syms]; var z = new Complex[4 * Syms];
            LocalEnergies(l, c.F, c.S0, c.Drift, e, z);
            foreach (var block in BlockSizes)
            {
                var llr = SoftBits(e, z, block, out var sig2, out var n2); if (llr == null) return null;
                var info = WsprFano.Decode(llr, FanoDelta, cycles, out var metric, out var used);
                Trace?.Invoke($"cand blk={block} sig2/n2={sig2 / n2:F2} f={c.F:F2} s0={c.S0} dr={c.Drift:F2} coarse={c.Coarse:F0} cycles={used} {(info == null ? "FAIL" : "metric " + metric.ToString("F1"))}");
                if (info == null) continue;
                ulong bits = 0; for (var i = 0; i < WsprCodec.MessageBits; i++) bits = (bits << 1) | info[i];
                if (metric < MinMetric) continue;
                if (bits == 0) continue;                                                              // the all-zero word is what a half-matching shifted hypothesis decodes to
                string call, grid; int power;
                if (WsprCodec.Unpack(bits, out call, out grid, out power)) WsprType3.Remember(call);
                else if (WsprType2.Unpack(bits, out call, out power)) { grid = ""; WsprType3.Remember(call); }
                else if (WsprType3.Unpack(bits, out grid, out var h3, out power)) call = "<" + (WsprType3.Lookup(h3) ?? "...") + ">";
                else { Trace?.Invoke($"  rejected: m={(bits & 0x3FFFFF)}"); continue; }
                var coded = WsprCodec.ConvEncode(info); var agree = 0;
                for (var i = 0; i < Syms; i++) if ((llr[i] > 0) == (coded[i] == 1)) agree++;
                var snr = 10 * Math.Log10(sig2 / (Sps * n2 * (2500.0 / BasebandRate)));
                var dt = (c.S0 - Pad) / (double)BasebandRate - 1.0;
                return new WsprDecode(call, grid, power, snr, dt, CenterHz + c.F + 1.5 * Df, c.Drift * 60.0 / (Syms * WsprCodec.SymbolSeconds), metric, agree / (double)Syms);
            }
            return null;
        }

        /// <summary>The sync maximum of a weak signal is a noisy estimate of the best demodulation point: try a few neighbouring points.</summary>
        private WsprDecode? TryJitter(Local l, Cand c, int cycles)
        {
            foreach (var ds in new[] { 0, -8, 8, -16, 16 })
                foreach (var df in new[] { 0.0, -0.12, 0.12 })
                    foreach (var dd in new[] { 0.0, -0.4, 0.4 })
                    {
                        if (ds == 0 && df == 0 && dd == 0) continue;
                        var t = new Cand { F = c.F + df, S0 = c.S0 + ds, Drift = c.Drift + dd, Score = c.Score, Coarse = c.Coarse };
                        var d = TryDecode(l, t, cycles);
                        if (d != null) { c.F = t.F; c.S0 = t.S0; c.Drift = t.Drift; return d; }
                    }
            return null;
        }

        /// <summary>Removes a decoded signal from the baseband: amplitude and phase of each symbol are measured on the right tone and subtracted. The start time is first refined to a single sample.</summary>
        private static void Subtract(Complex[] y, int len, WsprDecode d, Cand c)
        {
            var tones = WsprCodec.Tones(d.Call, d.Grid, d.PowerDbm); if (tones == null) return;
            var e = new double[4 * Syms]; double bestScore = double.NegativeInfinity; var bestS = c.S0;
            for (var ds = -4; ds <= 4; ds += 2) { Energies(y, len, c.F, c.S0 + ds, c.Drift, e); var sc = SyncScore(e); if (sc > bestScore) { bestScore = sc; bestS = c.S0 + ds; } }
            for (var k = 0; k < Syms; k++)
            {
                var fk = c.F + c.Drift * ((k - 80.5) / 161.0) + tones[k] * Df; var start = bestS + Sps * k;
                var w = Complex.FromPolarCoordinates(1, 2 * Math.PI * fk / BasebandRate);
                Complex ph = Complex.One, acc = Complex.Zero; int cnt = 0;
                for (var n = 0; n < Sps; n++) { var i = start + n; if (i >= 0 && i < len) { acc += y[i] * Complex.Conjugate(ph); cnt++; } ph *= w; }
                if (cnt == 0) continue;
                var amp = acc / cnt; ph = Complex.One;
                for (var n = 0; n < Sps; n++) { var i = start + n; if (i >= 0 && i < len) y[i] -= amp * ph; ph *= w; }
            }
        }

        public List<WsprDecode> Decode(ReadOnlySpan<float> samples12k)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var y0 = Baseband(samples12k, CenterHz, out var len0); Ms[0] += sw.ElapsedMilliseconds;
            // a signal may have started before the recording did: leave room for up to two missing symbols at the front
            var y = new Complex[y0.Length + Pad]; Array.Copy(y0, 0, y, Pad, y0.Length); var len = len0 + Pad;
            var res = new List<WsprDecode>();
            for (var pass = 0; pass < Passes; pass++)
            {
                sw.Restart(); var cands = FindCandidates(y, len); Ms[1] += sw.ElapsedMilliseconds; var found = 0; var left = new List<Cand>();
                bool Accept(WsprDecode? d, Cand c)
                {
                    if (d == null) return false;
                    if (res.Any(r => r.Call == d.Call && r.Grid == d.Grid && Math.Abs(r.FrequencyHz - d.FrequencyHz) < 3)) return true;
                    res.Add(d); found++; var t = sw.ElapsedMilliseconds; Subtract(y, len, d, c); Ms[5] += sw.ElapsedMilliseconds - t; return true;
                }
                foreach (var c in cands)
                {
                    Trace?.Invoke($"coarse f={c.F:F2} s0={c.S0} score={c.Score:F0}");
                    sw.Restart(); var l = Extract(y, len, c.F + 1.5 * Df); Refine(l, c); Ms[2] += sw.ElapsedMilliseconds; sw.Restart();
                    if (!Accept(TryDecode(l, c, FanoCycles), c)) left.Add(c); Ms[3] += sw.ElapsedMilliseconds;
                }
                // the weak ones: more search effort, after the strong ones have been taken out
                foreach (var c in left.Where(c => c.Coarse >= DeepScore).OrderByDescending(c => c.Coarse).Take(DeepMax))
                {
                    sw.Restart(); var l = Extract(y, len, c.F + 1.5 * Df); Refine(l, c); Ms[2] += sw.ElapsedMilliseconds; sw.Restart();
                    if (Accept(TryDecode(l, c, FanoCyclesDeep), c)) { Ms[4] += sw.ElapsedMilliseconds; continue; }
                    if (Jitter) Accept(TryJitter(l, c, FanoCycles), c);
                    Ms[4] += sw.ElapsedMilliseconds;
                }
                if (found == 0) break;
            }
            return res.OrderBy(r => r.FrequencyHz).ToList();
        }

        /// <summary>Diagnostic: demodulate and decode one hypothesis (frequency of tone 0 relative to the 1500 Hz centre, start in baseband samples).</summary>
        public WsprDecode? Probe(ReadOnlySpan<float> x, double f, int s0, double drift, bool refine)
        {
            var y0 = Baseband(x, CenterHz, out var len0); var y = new Complex[y0.Length + Pad]; Array.Copy(y0, 0, y, Pad, y0.Length);
            var c = new Cand { F = f, S0 = s0 + Pad, Drift = drift, Coarse = 1e9 };
            var l = Extract(y, len0 + Pad, c.F + 1.5 * Df); if (refine) Refine(l, c);
            Trace?.Invoke($"probe refined f={c.F:F2} s0={c.S0 - Pad} dr={c.Drift:F2}");
            return TryDecode(l, c, FanoCyclesDeep);
        }
    }

    /// <summary>Radix-2 complex FFT (in place). The inverse is not normalised.</summary>
    internal static class Fft
    {
        public static void Transform(Complex[] a, bool inverse)
        {
            var n = a.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                var bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit;
                if (i < j) (a[i], a[j]) = (a[j], a[i]);
            }
            for (var len = 2; len <= n; len <<= 1)
            {
                var ang = 2 * Math.PI / len * (inverse ? 1 : -1); var wl = new Complex(Math.Cos(ang), Math.Sin(ang));
                var half = len / 2; var tw = new Complex[half]; tw[0] = Complex.One;
                for (var k = 1; k < half; k++) tw[k] = (k & 63) == 0 ? new Complex(Math.Cos(ang * k), Math.Sin(ang * k)) : tw[k - 1] * wl;
                for (var i = 0; i < n; i += len)
                    for (var k = 0; k < half; k++)
                    {
                        var u = a[i + k]; var v = a[i + k + half] * tw[k];
                        a[i + k] = u + v; a[i + k + half] = u - v;
                    }
            }
        }
    }
}
