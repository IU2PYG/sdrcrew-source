using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using SDRCrew.Web.Services.Ftx;

namespace SDRCrew.Web.Services.Js8
{
    /// <summary>One decoded JS8 frame (the 12 characters and their type; the text is made from them by <see cref="Js8Message"/>).</summary>
    public sealed record Js8Decode(string Frame, int Type, double FrequencyHz, double Dt, double SnrDb, int SyncScore, int ParityErrorsBeforeLdpc);

    /// <summary>
    /// Decoder for one period of JS8 audio (12 kHz, mono): a quarter-symbol spectrogram finds candidates by the three Costas arrays, each candidate is cut out as a complex baseband
    /// with 24 samples per symbol (one big FFT, crop, small inverse FFT), time and frequency are refined on the Costas symbols, the eight tone amplitudes of every symbol become
    /// soft bits and belief propagation + the CRC decide.
    /// </summary>
    public sealed class Js8Decoder
    {
        public Js8Submode Mode { get; }
        public double MinFrequencyHz { get; set; } = 200;
        public double MaxFrequencyHz { get; set; } = 3000;
        public int MaxCandidates { get; set; } = int.Parse(Environment.GetEnvironmentVariable("JS8_MAXC") ?? "80");
        public double MinSync { get; set; } = double.Parse(Environment.GetEnvironmentVariable("JS8_MINSYNC") ?? "1.3", System.Globalization.CultureInfo.InvariantCulture);
        public int BpIterations { get; set; } = 30;
        /// <summary>When set, receives one line per candidate (diagnosis).</summary>
        public Action<string>? Trace { get; set; }

        private const int Sps = 24;                       // baseband samples per symbol
        private readonly int _n, _len;                    // samples per symbol and per period at 12 kHz
        private readonly double _sp;                      // tone spacing
        private readonly int _lc;                         // baseband samples per period
        private readonly double _fsb;                     // baseband sample rate
        private Complex[] _spectrum = Array.Empty<Complex>();    // positive half of the FFT of the whole period

        public Js8Decoder(Js8Submode mode)
        {
            Mode = mode; _n = mode.Nsps; _len = 12000 * mode.Seconds; _sp = mode.ToneSpacing;
            _lc = mode.Seconds * Sps * 12000 / _n; _fsb = Sps * _sp;
        }

        // ------------------------------------------------------------------ coarse search

        private readonly record struct Candidate(double Score, double FreqHz, double StartSeconds);

        private List<Candidate> FindCandidates(float[] x)
        {
            var n = _n; var hop = n / 4; var nfft = 2 * n; var fft = new MixedFft(nfft);
            var padded = new float[_len + 2 * n]; Array.Copy(x, 0, padded, n, Math.Min(x.Length, _len));
            var win = new float[n]; for (var i = 0; i < n; i++) win[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * (i + 0.5) / n));
            var nf = (padded.Length - n) / hop + 1;
            double binHz = 12000.0 / nfft;                    // half a tone spacing
            var kmin = (int)Math.Floor(MinFrequencyHz / binHz); var kmax = (int)Math.Ceiling(MaxFrequencyHz / binHz);
            var nb = kmax - kmin + 1;
            var pw = new float[nf][]; var inp = new Complex[nfft]; var outp = new Complex[nfft];
            for (var f = 0; f < nf; f++)
            {
                Array.Clear(inp);
                for (var i = 0; i < n; i++) inp[i] = padded[f * hop + i] * win[i];
                fft.Forward(inp, outp);
                var row = new float[nb];
                for (var k = 0; k < nb; k++) { var c = outp[kmin + k]; row[k] = (float)(c.Real * c.Real + c.Imaginary * c.Imaginary); }
                pw[f] = row;
            }
            var costas = Mode.Costas; var span = 4 * 78;
            var lags = nf - span - 1; var tone0 = 2 * 7;          // a signal spans 14 half-bins (tone 7 at +14)
            var best = new double[nb]; var bestLag = new int[nb];
            for (var kb = 0; kb + tone0 < nb; kb++)
            {
                double bs = 0; var bl = 0;
                for (var f0 = 0; f0 < lags; f0++)
                {
                    double s = 0, t = 0;
                    for (var c = 0; c < 3; c++)
                        for (var m = 0; m < 7; m++)
                        {
                            var row = pw[f0 + 4 * (36 * c + m)]; var e = row[kb + 2 * costas[c][m]];
                            s += e;
                            for (var j = 0; j < 8; j++) t += row[kb + 2 * j];
                        }
                    var score = s / ((t - s) / 7 + 1e-30);
                    if (score > bs) { bs = score; bl = f0; }
                }
                best[kb] = bs; bestLag[kb] = bl;
            }
            var list = new List<Candidate>();
            for (var kb = 0; kb + tone0 < nb; kb++)
            {
                if (best[kb] < MinSync) continue;
                var peak = true;
                for (var d = -2; d <= 2 && peak; d++) { var q = kb + d; if (d != 0 && q >= 0 && q + tone0 < nb && best[q] > best[kb]) peak = false; }
                if (!peak) continue;
                list.Add(new Candidate(best[kb], (kmin + kb) * binHz, (bestLag[kb] * hop - n) / 12000.0));
            }
            if (Trace != null) for (var kb = 0; kb + tone0 < nb; kb++) if (best[kb] > 1.15) Trace($"coarse f {(kmin + kb) * binHz:0.0} score {best[kb]:0.00} start {(bestLag[kb] * hop - n) / 12000.0:0.00}");
            return list.OrderByDescending(c => c.Score).Take(MaxCandidates).ToList();
        }

        // ------------------------------------------------------------------ baseband

        private void PrepareSpectrum(float[] x)
        {
            var buf = new Complex[_len];
            for (var i = 0; i < _len && i < x.Length; i++) buf[i] = x[i];
            var spec = new Complex[_len]; new MixedFft(_len).Forward(buf, spec);
            _spectrum = spec;
        }

        /// <summary>Complex baseband of the eight tones of a signal whose tone 0 is at <paramref name="f0"/> Hz (centred on tone 3.5), 24 samples per symbol.</summary>
        private Complex[] Baseband(double f0)
        {
            var T = Mode.Seconds; var lc = _lc; var fc = f0 + 3.5 * _sp; var kc = (int)Math.Round(fc * T);
            var y = new Complex[lc];
            for (var q = 0; q < lc; q++)
            {
                var d = q < lc / 2 ? q : q - lc; var src = kc + d;
                if (src < 0 || src >= _len / 2) continue;
                var off = Math.Abs(d / (double)T) / _sp;                 // distance from the centre in tone spacings
                double w = off <= 5 ? 1 : off >= 10 ? 0 : 0.5 * (1 + Math.Cos(Math.PI * (off - 5) / 5));
                y[q] = _spectrum[src] * w;
            }
            // inverse transform through the forward one: ifft(y) = conj(fft(conj(y))) / lc
            for (var q = 0; q < lc; q++) y[q] = Complex.Conjugate(y[q]);
            var z = new Complex[lc]; new MixedFft(lc).Forward(y, z);
            var scale = 1.0 / lc; for (var q = 0; q < lc; q++) z[q] = Complex.Conjugate(z[q]) * scale;
            return z;
        }

        // ------------------------------------------------------------------ tone amplitudes

        /// <summary>Complex correlation of one symbol with the eight tones (tone j at (j - 3.5) * spacing + df).</summary>
        private void Tones(Complex[] b, int start, double dfFraction, Span<Complex> c)
        {
            for (var j = 0; j < 8; j++)
            {
                var ph = -2 * Math.PI * ((j - 3.5) / Sps + dfFraction / Sps);      // radians per baseband sample; dfFraction in tone spacings
                var w = Complex.FromPolarCoordinates(1, ph); var r = Complex.One; var acc = Complex.Zero;
                for (var i = 0; i < Sps; i++)
                {
                    var idx = start + i;
                    if (idx >= 0 && idx < b.Length) acc += b[idx] * r;
                    r *= w;
                }
                c[j] = acc;
            }
        }

        private double CostasScore(Complex[] b, int start, double df)
        {
            Span<Complex> c = stackalloc Complex[8]; double s = 0, t = 0;
            for (var a = 0; a < 3; a++)
                for (var m = 0; m < 7; m++)
                {
                    Tones(b, start + (36 * a + m) * Sps, df, c);
                    for (var j = 0; j < 8; j++) { var e = c[j].Real * c[j].Real + c[j].Imaginary * c[j].Imaginary; t += e; if (j == Mode.Costas[a][m]) s += e; }
                }
            return s / ((t - s) / 7 + 1e-30);
        }

        // ------------------------------------------------------------------ one candidate

        private Js8Decode? TryCandidate(Candidate cand)
        {
            var b = Baseband(cand.FreqHz);
            var ts0 = (int)Math.Round(cand.StartSeconds * _fsb);
            // coarse grid in time and frequency, then two finer rounds around the best point
            double bs = -1; var bt = ts0; var bd = 0.0;
            for (var dt = -8; dt <= 8; dt += 4)
                for (var k = -3; k <= 3; k++)
                {
                    var df = k * 0.2; var s = CostasScore(b, ts0 + dt, df);
                    if (s > bs) { bs = s; bt = ts0 + dt; bd = df; }
                }
            var ct = bt; var cd = bd;
            for (var dt = -2; dt <= 2; dt++)
                for (var k = -2; k <= 2; k++)
                {
                    if (dt == 0 && k == 0) continue;
                    var df = cd + k * 0.07; var s = CostasScore(b, ct + dt, df);
                    if (s > bs) { bs = s; bt = ct + dt; bd = df; }
                }
            cd = bd;
            for (var k = -2; k <= 2; k++)
            {
                if (k == 0) continue;
                var df = cd + k * 0.025; var s = CostasScore(b, bt, df);
                if (s > bs) { bs = s; bd = df; }
            }
            return DecodeAt(b, bt, bd, cand.FreqHz, bs);
        }



        /// <summary>Max-log soft bits from the tone amplitudes, each symbol scaled by its own median amplitude and the whole word by its spread.</summary>
        private float[] MaxLogBits(float[][] amp, bool weighted = false)
        {
            var llr = new float[Js8Codec.N];
            // a symbol where nothing stands out (the signal faded or has not started) carries no information: weight by how peaked the neighbourhood is
            double[]? weight = null;
            if (weighted)
            {
                var peak = new double[Js8Codec.Symbols];
                for (var sIdx = 0; sIdx < peak.Length; sIdx++) { var t = (float[])amp[sIdx].Clone(); Array.Sort(t); peak[sIdx] = t[7] / Math.Max(1e-12, 0.5 * (t[3] + t[4])); }
                weight = new double[Js8Codec.Symbols];
                for (var sIdx = 0; sIdx < peak.Length; sIdx++)
                {
                    double m = 0; var cnt = 0; for (var q = Math.Max(0, sIdx - 4); q <= Math.Min(peak.Length - 1, sIdx + 4); q++) { m += peak[q]; cnt++; }
                    weight[sIdx] = Math.Clamp((m / cnt - 1.8) / 1.2, 0, 1);
                }
            }
            for (var d = 0; d < 58; d++)
            {
                var sym = d < 29 ? 7 + d : 43 + (d - 29); var pos = d < 29 ? 3 * d : Js8Codec.M + 3 * (d - 29);
                var sorted = (float[])amp[sym].Clone(); Array.Sort(sorted); var med = Math.Max(1e-12f, 0.5f * (sorted[3] + sorted[4]));
                for (var k = 0; k < 3; k++)
                {
                    float m1 = float.MinValue, m0 = float.MinValue;
                    for (var j = 0; j < 8; j++) { if (((j >> (2 - k)) & 1) == 1) m1 = Math.Max(m1, amp[sym][j]); else m0 = Math.Max(m0, amp[sym][j]); }
                    llr[pos + k] = (m1 - m0) / med * (weight != null ? (float)weight[sym] : 1f);
                }
            }
            double sum = 0, sum2 = 0; foreach (var v in llr) { sum += v; sum2 += v * v; }
            var mean = sum / llr.Length; var sd = Math.Sqrt(Math.Max(1e-30, sum2 / llr.Length - mean * mean));
            for (var i = 0; i < llr.Length; i++) llr[i] = (float)(llr[i] * 2.83 / sd);
            return llr;
        }

        private static double LnI0(double x) { x = Math.Abs(x); if (x < 8) { double sum = 1, term = 1; for (var k = 1; k < 30; k++) { term *= x * x / 4 / (k * k); sum += term; } return Math.Log(sum); } return x - 0.5 * Math.Log(2 * Math.PI * x); }

        /// <summary>
        /// Log-likelihood ratios (positive = 1) from the tone amplitudes: every symbol has its own noise level (median of its eight amplitudes) and the signal amplitude is read from the
        /// three Costas blocks and interpolated (fading), then each tone has the Rician likelihood ratio exp(-A^2/2s^2) I0(a A / s^2).
        /// </summary>
        private float[] SoftBits(float[][] amp)
        {
            var sigma = new double[Js8Codec.Symbols];
            for (var s = 0; s < sigma.Length; s++) { var t = (float[])amp[s].Clone(); Array.Sort(t); sigma[s] = Math.Max(1e-9, 0.5 * (t[3] + t[4]) / 1.177); }
            var blockA = new double[3];
            for (var a = 0; a < 3; a++)
            {
                double e = 0, n2 = 0;
                for (var m = 0; m < 7; m++) { var s = 36 * a + m; var v = amp[s][Mode.Costas[a][m]]; e += v * v; n2 += 2 * sigma[s] * sigma[s]; }
                blockA[a] = Math.Sqrt(Math.Max(0, (e - n2) / 7));
            }
            var llr = new float[Js8Codec.N]; var lr = new double[8];
            for (var d = 0; d < 58; d++)
            {
                var sym = d < 29 ? 7 + d : 43 + (d - 29); var pos = d < 29 ? 3 * d : Js8Codec.M + 3 * (d - 29);
                double aSym; // linear interpolation between the block centres (symbols 3, 39, 75)
                if (sym <= 3) aSym = blockA[0]; else if (sym < 39) aSym = blockA[0] + (blockA[1] - blockA[0]) * (sym - 3) / 36.0; else if (sym < 75) aSym = blockA[1] + (blockA[2] - blockA[1]) * (sym - 39) / 36.0; else aSym = blockA[2];
                var s2 = sigma[sym] * sigma[sym]; var k0 = -aSym * aSym / (2 * s2);
                for (var j = 0; j < 8; j++) lr[j] = k0 + LnI0(amp[sym][j] * aSym / s2);
                for (var k = 0; k < 3; k++)
                {
                    double m1 = double.NegativeInfinity, m0 = double.NegativeInfinity;
                    for (var j = 0; j < 8; j++) { if (((j >> (2 - k)) & 1) == 1) m1 = LogAdd(m1, lr[j]); else m0 = LogAdd(m0, lr[j]); }
                    llr[pos + k] = (float)(m1 - m0);
                }
            }
            return llr;
        }

        private static double LogAdd(double a, double b) { if (double.IsNegativeInfinity(a)) return b; var m = Math.Max(a, b); return m + Math.Log(Math.Exp(a - m) + Math.Exp(b - m)); }

        private Js8Decode? DecodeAt(Complex[] b, int start, double df, double f0, double syncScore)
        {
            var amp = new float[Js8Codec.Symbols][]; Span<Complex> c = stackalloc Complex[8];
            for (var s = 0; s < Js8Codec.Symbols; s++)
            {
                Tones(b, start + s * Sps, df, c); var row = new float[8];
                for (var j = 0; j < 8; j++) row[j] = (float)c[j].Magnitude;
                amp[s] = row;
            }
            var before = -1; byte[]? plain = null; (string Frame, int Type)? fr = null;
            for (var variant = 0; variant < 3 && fr == null; variant++)
            {
                var llr = variant == 0 ? MaxLogBits(amp) : variant == 1 ? SoftBits(amp) : MaxLogBits(amp, true);
                for (var i = 0; i < llr.Length; i++) llr[i] = Math.Clamp(llr[i], -25f, 25f);
                var hard = new byte[Js8Codec.N]; for (var i = 0; i < hard.Length; i++) hard[i] = (byte)(llr[i] > 0 ? 1 : 0);
                if (variant == 0) before = Js8Codec.Check(hard);
                plain = new byte[Js8Codec.N];
                var errors = Js8Codec.BpDecode(llr, BpIterations, plain);
                Trace?.Invoke($"cand f0 {f0:0.0} df {df:0.00} start {start / _fsb:0.000} sync {syncScore:0.00}: variant {variant} raw checks failed {before}, after BP {errors}");
                if (errors == 0) fr = Js8Codec.Extract(plain);
            }
            if (fr == null) return null;
            // SNR from the tone energies of the decoded tones
            var tones = Js8Codec.Tones(fr.Value.Frame, fr.Value.Type, Mode.Costas)!;
            // the noise is the median energy of the seven tones that were not sent (a strong signal splashes into its neighbours; the median ignores that), turned into a mean (exponential: median = ln 2 x mean)
            double sig = 0; var others = new List<double>(Js8Codec.Symbols * 7);
            for (var s = 0; s < Js8Codec.Symbols; s++)
                for (var j = 0; j < 8; j++) { var e = (double)amp[s][j] * amp[s][j]; if (j == tones[s]) sig += e; else others.Add(e); }
            sig /= Js8Codec.Symbols; others.Sort(); var noise = others[others.Count / 2] / Math.Log(2);
            var snr = 10 * Math.Log10(Math.Max(1e-3, (sig - noise) / noise)) + 10 * Math.Log10(_sp / 2500.0);
            var freq = f0 + df * _sp;
            return new Js8Decode(fr.Value.Frame, fr.Value.Type, freq, start / _fsb - Mode.StartDelay, snr, (int)Math.Round(syncScore * 10), before);
        }


        /// <summary>Diagnosis: for a signal whose frame is known, the best frequency offset (tone spacings) and whether the strongest tone is the right one, symbol by symbol.</summary>
        public List<string> Analyse(float[] x, string frame, int type, double f0, double startSeconds, double dfFraction)
        {
            PrepareSpectrum(x); var b = Baseband(f0); var start = (int)Math.Round(startSeconds * _fsb);
            var tones = Js8Codec.Tones(frame, type, Mode.Costas)!; var res = new List<string>(); Span<Complex> c = stackalloc Complex[8];
            for (var s = 0; s < Js8Codec.Symbols; s++)
            {
                double bestA = -1, bestOff = 0;
                for (var k = -10; k <= 10; k++)
                {
                    Tones(b, start + s * Sps, dfFraction + k * 0.05, c);
                    var a = c[tones[s]].Magnitude; if (a > bestA) { bestA = a; bestOff = k * 0.05; }
                }
                double bestT = -1; var bestShift = 0;
                for (var sh = -12; sh <= 12; sh++) { Tones(b, start + s * Sps + sh, dfFraction, c); var a = c[tones[s]].Magnitude; if (a > bestT) { bestT = a; bestShift = sh; } }
                Tones(b, start + s * Sps, dfFraction, c); var arg = 0; for (var j = 1; j < 8; j++) if (c[j].Magnitude > c[arg].Magnitude) arg = j;
                double other = 0; for (var j = 0; j < 8; j++) if (j != tones[s]) other = Math.Max(other, c[j].Magnitude);
                res.Add($"sym {s,2} tone {tones[s]} {(arg == tones[s] ? "ok " : "BAD")} amp {c[tones[s]].Magnitude:0.0000} otherMax {other:0.0000} bestDf {bestOff:+0.00;-0.00} bestShift {bestShift:+0;-0} amp@shift {bestT:0.00}");
            }
            return res;
        }

        // ------------------------------------------------------------------ public

        /// <summary>Number of decoding passes (after each one the signals found are subtracted from the audio).</summary>
        public int Passes { get; set; } = int.Parse(Environment.GetEnvironmentVariable("JS8_PASSES") ?? "3");

        public List<Js8Decode> Decode(float[] x)
        {
            var found = new List<Js8Decode>();
            var work = (float[])x.Clone();
            for (var pass = 0; pass < Passes; pass++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                PrepareSpectrum(work); var tSpec = sw.ElapsedMilliseconds;
                var added = new List<Js8Decode>();
                var cands = FindCandidates(work); var tCoarse = sw.ElapsedMilliseconds - tSpec;
                foreach (var cand in cands)
                {
                    var d = TryCandidate(cand);
                    if (d != null && !found.Any(f => f.Frame == d.Frame && f.Type == d.Type && Math.Abs(f.FrequencyHz - d.FrequencyHz) < 2 * _sp)) { found.Add(d); added.Add(d); }
                }
                Trace?.Invoke($"timing pass {pass}: spectrum {tSpec} ms, coarse {tCoarse} ms ({cands.Count} candidates), candidates {sw.ElapsedMilliseconds - tSpec - tCoarse} ms, found {added.Count}");
                if (added.Count == 0 || pass == Passes - 1) break;
                foreach (var d in added) Subtract(work, d);
            }
            return found;
        }

        /// <summary>Removes a decoded signal from the audio: the time offset is refined at the full sample rate, then every symbol's amplitude and phase are fitted at its tone and the tone is taken away.</summary>
        public void Subtract(float[] x, Js8Decode d)
        {
            var tones = Js8Codec.Tones(d.Frame, d.Type, Mode.Costas); if (tones == null) return;
            var n = _n; var f0 = d.FrequencyHz; var start0 = (d.Dt + Mode.StartDelay) * 12000.0;
            double Energy(int start)
            {
                double e = 0;
                for (var s = 0; s < Js8Codec.Symbols; s++) e += Math.Pow(SymbolCorrelation(x, start + s * n, f0 + tones[s] * _sp).Magnitude, 2);
                return e;
            }
            var best = (int)Math.Round(start0); var bestE = Energy(best);
            for (var step = 24; step >= 1; step /= 2)
                for (var dir = -1; dir <= 1; dir += 2)
                    while (true) { var e = Energy(best + dir * step); if (e > bestE) { bestE = e; best += dir * step; } else break; }
            for (var s = 0; s < Js8Codec.Symbols; s++)
            {
                var st = best + s * n; var f = f0 + tones[s] * _sp; var a = SymbolCorrelation(x, st, f) * (2.0 / n);
                var w = 2 * Math.PI * f / 12000.0;
                for (var i = 0; i < n; i++)
                {
                    var idx = st + i; if (idx < 0 || idx >= x.Length) continue;
                    x[idx] -= (float)(a.Real * Math.Cos(w * i) - a.Imaginary * Math.Sin(w * i));
                }
            }
        }

        private Complex SymbolCorrelation(float[] x, int start, double freqHz)
        {
            var w = 2 * Math.PI * freqHz / 12000.0; double re = 0, im = 0;
            var c = Math.Cos(w); var sn = Math.Sin(w); double cr = 1, ci = 0;          // e^{-j w i} by recurrence
            for (var i = 0; i < _n; i++)
            {
                var idx = start + i;
                if (idx >= 0 && idx < x.Length) { re += x[idx] * cr; im += x[idx] * ci; }
                var ncr = cr * c + ci * sn; ci = ci * c - cr * sn; cr = ncr;
            }
            return new Complex(re, im);
        }
    }
}
