using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using SDRCrew.Web.Services.Ftx;

namespace SDRCrew.Web.Services.Jt65
{
    /// <summary>One decoded JT65 message.</summary>
    public sealed record Jt65Decode(string Text, double FrequencyHz, double Dt, double SnrDb, double SoftZ, int HardMismatches);

    /// <summary>
    /// Decoder for one period (up to 60 s, 12 kHz) of JT65 (submodes A, B, C): the audio is resampled to 11025 Hz so that a symbol is 4096 samples and a tone spacing one bin; the sync tone (63 symbols
    /// of a pseudo-random pattern) is found by correlation; for every candidate the 126 x 66 tone energies are measured, the 63 data symbols are ranked by reliability and Reed-Solomon
    /// decoding is tried with growing sets of least reliable symbols erased; a decoded word is accepted when its tones carry clearly more energy than chance (a z-score).
    /// </summary>
    public sealed class Jt65Decoder
    {
        public int Submode { get; }
        public double MinFrequencyHz { get; set; } = 200;
        public double MaxFrequencyHz { get; set; } = 4000;
        public int MaxCandidates { get; set; } = int.Parse(Environment.GetEnvironmentVariable("JT65_MAXC") ?? "20");
        public double MinSync { get; set; } = double.Parse(Environment.GetEnvironmentVariable("JT65_MINSYNC") ?? "3.0", System.Globalization.CultureInfo.InvariantCulture);
        public double MinZ { get; set; } = double.Parse(Environment.GetEnvironmentVariable("JT65_MINZ") ?? "9.0", System.Globalization.CultureInfo.InvariantCulture);
        public int Trials { get; set; } = int.Parse(Environment.GetEnvironmentVariable("JT65_TRIALS") ?? "10000");
        public Action<string>? Trace { get; set; }
        /// <summary>Diagnosis: the true code word (63 symbols as sent); its distances to the received word are traced.</summary>
        public int[]? Truth { get; set; }

        private const double Rate = 11025;
        private static readonly double SyncWeight = double.Parse(Environment.GetEnvironmentVariable("JT65_SYNCW") ?? "4", System.Globalization.CultureInfo.InvariantCulture);
        private static readonly int Objective = int.Parse(Environment.GetEnvironmentVariable("JT65_OBJ") ?? "0");
        public double MinMetricForTrials { get; set; } = double.Parse(Environment.GetEnvironmentVariable("JT65_MINMETRIC") ?? "0.50", System.Globalization.CultureInfo.InvariantCulture);
        public double SureZ { get; set; } = double.Parse(Environment.GetEnvironmentVariable("JT65_SUREZ") ?? "40", System.Globalization.CultureInfo.InvariantCulture);
        public int MinHits { get; set; } = int.Parse(Environment.GetEnvironmentVariable("JT65_MINHITS") ?? "3");
        // probability (%) of erasing a symbol, by the ratio second/best (rows) and by the rank from the worst, in groups of 8 (columns)
        private static readonly int[,] PErr =
        {
            { 4, 9, 11, 13, 14, 14, 15, 15 }, { 2, 20, 20, 30, 40, 50, 50, 50 }, { 7, 24, 27, 40, 50, 50, 50, 50 }, { 13, 25, 35, 46, 52, 70, 50, 50 },
            { 17, 30, 42, 54, 55, 64, 71, 70 }, { 25, 39, 48, 57, 64, 66, 77, 77 }, { 32, 45, 54, 63, 66, 75, 78, 83 }, { 51, 58, 57, 66, 72, 77, 82, 86 },
        };
        private readonly int _nsps;                      // samples per symbol at 11025 Hz
        private readonly double _df;                     // tone spacing
        private readonly double _bin;                    // 1 / symbol length = the bin of a symbol-long DFT
        private readonly int _step;                      // tone spacing in bins

        public Jt65Decoder(int submode = 0)
        {
            Submode = submode; _nsps = 4096; _bin = Rate / 4096; _step = 1 << submode; _df = _bin * _step;      // B and C only widen the tone spacing; the symbols stay 4096 samples
        }

        // ------------------------------------------------------------------ resampling 12000 -> 11025

        private static float[] Resample(float[] x)
        {
            // 12000 / 11025 = 160 / 147: the fractional position repeats every 147 output samples, so 147 filters of 48 taps are enough
            const int half = 24, phases = 147; const double cutoff = 4900.0 / 12000;
            var table = new float[phases][];
            for (var p = 0; p < phases; p++)
            {
                var frac = (p * 160 % 147) / 147.0; var h = new float[2 * half];                  // position t = i0 + frac
                for (var k = 0; k < 2 * half; k++)
                {
                    var d = frac - (k - half + 1);                                                      // t - (i0 + k - half + 1)
                    var sinc = Math.Abs(d) < 1e-12 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * d) / (Math.PI * d);
                    var w = 0.42 + 0.5 * Math.Cos(Math.PI * d / half) + 0.08 * Math.Cos(2 * Math.PI * d / half);
                    h[k] = (float)(sinc * w);
                }
                table[p] = h;
            }
            var n = (int)((long)x.Length * 11025 / 12000); var y = new float[n];
            for (var m = 0; m < n; m++)
            {
                var num = (long)m * 160; var i0 = (int)(num / 147); var h = table[m % phases]; double acc = 0;
                var start = i0 - half + 1;
                if (start >= 0 && start + 2 * half <= x.Length) { for (var k = 0; k < 2 * half; k++) acc += x[start + k] * h[k]; }
                else for (var k = 0; k < 2 * half; k++) { var idx = start + k; if (idx >= 0 && idx < x.Length) acc += x[idx] * h[k]; }
                y[m] = (float)acc;
            }
            return y;
        }

        // ------------------------------------------------------------------ coarse search

        private readonly record struct Candidate(double Score, double FreqHz, double StartSeconds);

        private List<Candidate> FindCandidates(float[] x)
        {
            var n = _nsps; var hop = n / 2; var nfft = 2 * n; var fft = new Fft2(nfft);
            var win = new double[n]; for (var i = 0; i < n; i++) win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (i + 0.5) / n);
            var pad = 2 * n; var padded = new float[x.Length + 2 * pad]; Array.Copy(x, 0, padded, pad, x.Length);
            var nf = (padded.Length - n) / hop + 1; var binHz = Rate / nfft;
            var kmin = (int)Math.Floor(MinFrequencyHz / binHz); var kmax = (int)Math.Ceiling(MaxFrequencyHz / binHz);
            var nb = kmax - kmin + 1; var pw = new float[nf][]; var inp = new Complex[nfft]; var outp = new Complex[nfft];
            for (var f = 0; f < nf; f++)
            {
                Array.Clear(inp);
                for (var i = 0; i < n; i++) inp[i] = padded[f * hop + i] * win[i];
                fft.Forward(inp, outp);
                var row = new float[nb];
                for (var k = 0; k < nb; k++) { var c = outp[kmin + k]; row[k] = (float)(c.Real * c.Real + c.Imaginary * c.Imaginary); }
                pw[f] = row;
            }
            var span = 2 * (Jt65Codec.Symbols - 1); var lags = nf - span - 1;
            var best = new double[nb]; var bestLag = new int[nb];
            var pr = new double[Jt65Codec.Symbols]; for (var i = 0; i < pr.Length; i++) pr[i] = Jt65Codec.SyncPattern[i] == 1 ? 1 : -1;
            for (var kb = 0; kb < nb; kb++)
            {
                double bs = double.MinValue; var bl = 0;
                for (var lag = 0; lag < lags; lag++)
                {
                    double s = 0, tot = 0;
                    for (var i = 0; i < Jt65Codec.Symbols; i++) { var p = pw[lag + 2 * i][kb]; s += pr[i] * p; tot += p; }
                    var score = s / (tot + 1e-30);                    // fraction of the energy in this bin that is at the sync symbols: +1 = all, 0 = noise
                    if (score > bs) { bs = score; bl = lag; }
                }
                best[kb] = bs; bestLag[kb] = bl;
            }
            // significance: compare with the spread of the scores over all bins
            var sorted = (double[])best.Clone(); Array.Sort(sorted); var med = sorted[sorted.Length / 2];
            var mad = sorted.Select(v => Math.Abs(v - med)).OrderBy(v => v).ElementAt(sorted.Length / 2) * 1.4826 + 1e-12;
            var list = new List<Candidate>();
            if (Trace != null) for (var kb = 0; kb < nb; kb++) { var fz = (kmin + kb) * binHz; if (fz > 1650 && fz < 1750 && (best[kb] - med) / mad > 1.5) Trace($"coarse f {fz:0.0} z {(best[kb] - med) / mad:0.0} start {(bestLag[kb] * hop - pad) / Rate:0.00}"); }
            for (var kb = 0; kb < nb; kb++)
            {
                var z = (best[kb] - med) / mad; if (z < MinSync) continue;
                var peak = true; for (var d = -2; d <= 2 && peak; d++) { var q = kb + d; if (d != 0 && q >= 0 && q < nb && best[q] > best[kb]) peak = false; }
                if (!peak) continue;
                list.Add(new Candidate(z, (kmin + kb) * binHz, (bestLag[kb] * hop - pad) / Rate));
            }
            return list.OrderByDescending(c => c.Score).Take(MaxCandidates).ToList();
        }

        // ------------------------------------------------------------------ fine search

        private double ToneEnergy(float[] x, double startSample, double freqHz)
        {
            var w = 2 * Math.PI * freqHz / Rate; double re = 0, im = 0; var i0 = (int)Math.Round(startSample);
            var c = Math.Cos(w); var s = Math.Sin(w); double cr = 1, ci = 0;
            for (var i = 0; i < _nsps; i++)
            {
                var idx = i0 + i;
                if (idx >= 0 && idx < x.Length) { re += x[idx] * cr; im += x[idx] * ci; }
                var ncr = cr * c + ci * s; ci = ci * c - cr * s; cr = ncr;
            }
            return re * re + im * im;
        }

        private double SyncMetric(float[] x, double startSeconds, double freqHz)
        {
            double s = 0, tot = 0;
            for (var i = 0; i < Jt65Codec.Symbols; i++)
            {
                var e = ToneEnergy(x, startSeconds * Rate + i * _nsps, freqHz);
                s += Jt65Codec.SyncPattern[i] == 1 ? e : -e; tot += e;
            }
            return s / (tot + 1e-30);
        }

        private (double Freq, double Start, double Metric) Refine(float[] x, Candidate c)
        {
            double bs = double.MinValue, bf = c.FreqHz, bt = c.StartSeconds; var symSec = _nsps / Rate;
            for (var dt = -4; dt <= 4; dt += 2)
                for (var k = -2; k <= 2; k++)
                {
                    var f = c.FreqHz + k * 0.15 * _bin; var t = c.StartSeconds + dt * symSec / 16; var m = SyncMetric(x, t, f);
                    if (m > bs) { bs = m; bf = f; bt = t; }
                }
            double cf = bf, ct = bt;
            for (var dt = -1; dt <= 1; dt++)
                for (var k = -1; k <= 1; k++)
                {
                    if (dt == 0 && k == 0) continue;
                    var f = cf + k * 0.07 * _bin; var t = ct + dt * symSec / 32; var m = SyncMetric(x, t, f);
                    if (m > bs) { bs = m; bf = f; bt = t; }
                }
            cf = bf; ct = bt;
            for (var dt = -1; dt <= 1; dt++)
                for (var k = -1; k <= 1; k++)
                {
                    if (dt == 0 && k == 0) continue;
                    var f = cf + k * 0.03 * _bin; var t = ct + dt * symSec / 96; var m = SyncMetric(x, t, f);
                    if (m > bs) { bs = m; bf = f; bt = t; }
                }
            return (bf, bt, bs);
        }



        private sealed record Measured(int[] Rx, int[] Rx2, int[] Prob, int[] Prob2, double[][] S3Rs, double SyncMean, double NoiseMean);

        /// <summary>The 63 received symbols as the RS code sees them (hard decisions, second choices, their "probabilities") and the normalised tone energies in the same order.</summary>
        private Measured Measure(float[] x, double freq, double start, int smooth = 0)
        {
            var e = DataEnergies(x, freq, start, out var syncMean, out var noiseMean, smooth);
            var all = e.SelectMany(r => r).OrderBy(v => v).ToArray(); var baseLevel = Math.Max(1e-12, all[all.Length / 2]);
            var s3 = new double[63][]; for (var q = 0; q < 63; q++) { s3[q] = new double[64]; for (var k = 0; k < 64; k++) s3[q][k] = e[q][k] / baseLevel; }
            var mrsym = new int[63]; var mr2sym = new int[63]; var mrprob = new int[63]; var mr2prob = new int[63];
            for (var q = 0; q < 63; q++)
            {
                double s1 = -1e30, s2 = -1e30, psum = 0; int i1 = 0, i2 = 0;
                for (var k = 0; k < 64; k++) { psum += s3[q][k]; if (s3[q][k] > s1) { s1 = s3[q][k]; i1 = k; } }
                for (var k = 0; k < 64; k++) if (k != i1 && s3[q][k] > s2) { s2 = s3[q][k]; i2 = k; }
                if (psum == 0) psum = 1e-6;
                mrsym[q] = i1; mr2sym[q] = i2; mrprob[q] = (int)(255.999 * s1 / psum); mr2prob[q] = (int)(255.999 * s2 / psum);
            }
            int[] Undo(int[] a, bool gray) => Jt65Codec.Interleave(gray ? a.Select(Jt65Codec.UnGray).ToArray() : a, false);
            var s3Rs = new double[63][]; { var map = Jt65Codec.Interleave(Enumerable.Range(0, 63).ToArray(), false); for (var q = 0; q < 63; q++) s3Rs[q] = s3[map[q]]; }
            return new Measured(Undo(mrsym, true), Undo(mr2sym, true), Undo(mrprob, false), Undo(mr2prob, false), s3Rs, syncMean, noiseMean);
        }

        /// <summary>Diagnosis: (hard mismatches, soft mismatches) of the true word, as the acceptance rule counts them.</summary>
        public (int Nhard, int Nsoft) Distances(float[] x12k, double freqHz, double startSeconds, int[] truthSent, int smooth = 0)
        {
            var m = Measure(Resample(x12k), freqHz, startSeconds, smooth); int nh = 0, ns = 0; var nsum = m.Prob.Sum();
            for (var q = 0; q < 63; q++) if (truthSent[q] != m.Rx[q]) { nh++; if (truthSent[q] != m.Rx2[q]) ns += m.Prob[q]; }
            return (nh, 63 * ns / Math.Max(1, nsum));
        }

        /// <summary>How peaked the 63 data symbols are (the strongest of their 64 tones over the symbol's mean): largest when time and frequency are right; far more energy to go on than the sync tone alone.</summary>
        private double DataScore(float[] x, double freqHz, double startSeconds)
        {
            var n = _nsps; var fft = _fft ??= new Fft2(n); var inp = new Complex[n]; var outp = new Complex[n];
            var kbase = (int)Math.Floor(freqHz / _bin); var shift = freqHz - kbase * _bin; double total = 0, noiseSum = 0, syncSum = 0; var nd = 0;
            var rot = Rotation(shift);
            for (var i = 0; i < Jt65Codec.Symbols; i++)
            {
                if (Jt65Codec.SyncPattern[i] == 1) { if (SyncWeight > 0) syncSum += ToneEnergy(x, startSeconds * Rate + i * n, freqHz); continue; }
                var i0 = (int)Math.Round(startSeconds * Rate + i * n);
                for (var q = 0; q < n; q++)
                {
                    var idx = i0 + q; double v = idx >= 0 && idx < x.Length ? x[idx] : 0;
                    inp[q] = new Complex(v * rot[q].Real, v * rot[q].Imaginary);
                }
                fft.Forward(inp, outp);
                double mx = 0, sum = 0;
                for (var k = 0; k < 64; k++) { var c = outp[(kbase + (k + 2) * _step) % n]; var en = c.Real * c.Real + c.Imaginary * c.Imaginary; sum += en; if (en > mx) mx = en; }
                total += Objective switch { 1 => Math.Log(mx / (sum / 64 + 1e-30)), 2 => mx / (sum + 1e-30), 3 => Math.Sqrt(mx / (sum / 64 + 1e-30)), _ => mx / (sum / 64 + 1e-30) };
                noiseSum += sum / 64; nd++;
            }
            if (SyncWeight > 0) total += SyncWeight * syncSum / (noiseSum / Math.Max(1, nd) + 1e-30);
            return total;
        }

        /// <summary>The vertex of the parabola fitted (least squares) to the points around the best of <paramref name="vals"/>; the best point itself if the fit is not a maximum.</summary>
        private static double QuadPeak(double[] xs, double[] vals, int half = 3)
        {
            var b = 0; for (var i = 1; i < vals.Length; i++) if (vals[i] > vals[b]) b = i;
            int lo = Math.Max(0, b - half), hi = Math.Min(vals.Length - 1, b + half);
            double n = 0, sx = 0, sx2 = 0, sx3 = 0, sx4 = 0, sy = 0, sxy = 0, sx2y = 0;
            for (var i = lo; i <= hi; i++) { var x0 = xs[i] - xs[b]; n++; sx += x0; sx2 += x0 * x0; sx3 += x0 * x0 * x0; sx4 += x0 * x0 * x0 * x0; sy += vals[i]; sxy += x0 * vals[i]; sx2y += x0 * x0 * vals[i]; }
            // normal equations for y = a x^2 + b x + c
            var det = sx4 * (sx2 * n - sx * sx) - sx3 * (sx3 * n - sx * sx2) + sx2 * (sx3 * sx - sx2 * sx2);
            if (Math.Abs(det) < 1e-30) return xs[b];
            var A = (sx2y * (sx2 * n - sx * sx) - sx3 * (sxy * n - sx * sy) + sx2 * (sxy * sx - sx2 * sy)) / det;
            var B = (sx4 * (sxy * n - sx * sy) - sx2y * (sx3 * n - sx * sx2) + sx2 * (sx3 * sy - sx2 * sxy)) / det;
            if (A >= 0) return xs[b];
            var v = -B / (2 * A); var step = xs.Length > 1 ? Math.Abs(xs[1] - xs[0]) : 0;
            return xs[b] + Math.Clamp(v, -step, step);
        }

        private (double Freq, double Start) RefineWithData(float[] x, double freq, double start)
        {
            // time: wide scan around the sync estimate, then the parabola through the best points
            var ts = new double[17]; var sc = new double[17];
            for (var d = 0; d < 17; d++) { ts[d] = start + (d - 8) * 0.01; sc[d] = DataScore(x, freq, ts[d]); }
            var t = QuadPeak(ts, sc);
            // frequency
            var fs = new double[9]; var fv = new double[9];
            for (var d = 0; d < 9; d++) { fs[d] = freq + (d - 4) * 0.05 * _bin; fv[d] = DataScore(x, fs[d], t); }
            var f = QuadPeak(fs, fv);
            // time again, finer
            var ts2 = new double[9]; var sc2 = new double[9];
            for (var d = 0; d < 9; d++) { ts2[d] = t + (d - 4) * 0.005; sc2[d] = DataScore(x, f, ts2[d]); }
            t = QuadPeak(ts2, sc2);
            return (f, t);
        }

        // ------------------------------------------------------------------ one candidate

        /// <summary>Energies of the 64 data tones for the 63 data symbols (order of transmission), and the energies of the sync tone for the sync symbols.</summary>
        private double[][] DataEnergies(float[] x, double freqHz, double startSeconds, out double syncMean, out double noiseMean, int smooth = 0)
        {
            var n = _nsps; var fft = _fft ??= new Fft2(n); var inp = new Complex[n]; var outp = new Complex[n];
            var kbase = (int)Math.Floor(freqHz / _bin); var shift = freqHz - kbase * _bin;                // mix so that the sync tone falls on bin kbase
            var win = new double[n]; var rot = Rotation(shift);
            var res = new double[Jt65Codec.DataSymbols][]; var di = 0; double sm = 0, nm = 0; var nn = 0; var ns = 0;
            for (var i = 0; i < Jt65Codec.Symbols; i++)
            {
                var i0 = (int)Math.Round(startSeconds * Rate + i * n);
                for (var q = 0; q < n; q++)
                {
                    var idx = i0 + q; double v = idx >= 0 && idx < x.Length ? x[idx] : 0;
                    inp[q] = new Complex(v * rot[q].Real, v * rot[q].Imaginary);
                }
                fft.Forward(inp, outp);
                double Bin(int kk) { var c = outp[((kk % n) + n) % n]; return c.Real * c.Real + c.Imaginary * c.Imaginary; }
                // the tones of a signal with Doppler spread are smeared over neighbouring bins: smoothing 1 / 2 = the [1 2 1] / [1 4 6 4 1] kernel across frequency
                double E(int k)
                {
                    var b0 = kbase + k * _step;
                    return smooth == 0 ? Bin(b0) : smooth == 1 ? 0.25 * Bin(b0 - 1) + 0.5 * Bin(b0) + 0.25 * Bin(b0 + 1)
                        : (Bin(b0 - 2) + 4 * Bin(b0 - 1) + 6 * Bin(b0) + 4 * Bin(b0 + 1) + Bin(b0 + 2)) / 16.0;
                }
                if (Jt65Codec.SyncPattern[i] == 1) { sm += E(0); ns++; }
                else
                {
                    var row = new double[64]; for (var k = 0; k < 64; k++) row[k] = E(k + 2); res[di++] = row;
                    nm += E(1); nn++;                                             // tone 1 is never sent: a free noise sample
                }
            }
            syncMean = sm / Math.Max(1, ns); noiseMean = nm / Math.Max(1, nn); _ = win;
            return res;
        }
        private Fft2? _fft;

        /// <summary>exp(-j 2 pi shift q / rate) for one symbol length, by recurrence (no trigonometry per sample).</summary>
        private Complex[] Rotation(double shiftHz)
        {
            var n = _nsps; var r = new Complex[n]; var w = Complex.FromPolarCoordinates(1, -2 * Math.PI * shiftHz / Rate); var cur = Complex.One;
            for (var q = 0; q < n; q++) { r[q] = cur; cur *= w; if ((q & 255) == 255) cur /= cur.Magnitude; }
            return r;
        }

        private Jt65Decode? TryCandidate(float[] x, Candidate cand)
        {
            var sw0 = System.Diagnostics.Stopwatch.StartNew();
            var (freq, start, syncMetric) = Refine(x, cand); var tR = sw0.ElapsedMilliseconds;
            if (syncMetric >= MinMetricForTrials) (freq, start) = RefineWithData(x, freq, start);
            Trace?.Invoke($"timing: refine sync {tR} ms, refine data {sw0.ElapsedMilliseconds - tR} ms");
            return DecodeAligned(x, freq, start, syncMetric, cand.Score);
        }

        private Jt65Decode? DecodeAligned(float[] x, double freq, double start, double syncMetric, double candScore)
        {
            // A: one look. B and C (tone spacing 2 and 4 bins, made for Doppler spread): also with the spectra smoothed across frequency
            for (var smooth = 0; smooth <= (Submode > 0 ? 2 : 0); smooth++)
            {
                var d = DecodeAligned(x, freq, start, syncMetric, candScore, smooth); if (d != null) return d;
            }
            return null;
        }

        private Jt65Decode? DecodeAligned(float[] x, double freq, double start, double syncMetric, double candScore, int smooth)
        {
            var m = Measure(x, freq, start, smooth); var (rx, rx2, prob, prob2, s3Rs, syncMean, noiseMean) = (m.Rx, m.Rx2, m.Prob, m.Prob2, m.S3Rs, m.SyncMean, m.NoiseMean);
            double Pp(int[] cw) { double sum = 0; for (var q = 0; q < 63; q++) sum += s3Rs[q][Jt65Codec.Gray(cw[q])]; return sum / 63; }

            if (Truth != null && Trace != null)
            {
                int nh = 0, ns = 0; var nsum0 = prob.Sum();
                for (var q = 0; q < 63; q++) if (Truth[q] != rx[q]) { nh++; if (Truth[q] != rx2[q]) ns += prob[q]; }
                Trace($"   truth: nhard {nh}, nsoft {63 * ns / Math.Max(1, nsum0)}, pp {Pp(Truth):0.00}, erasable-hard-errors {nh}");
            }
            int[]? best = null; var nhardMin = 32768; var nsoftMin = 32768; var ntotalMin = 32768; double pp1 = 0, pp2 = 0; var ncand = 0; var bestMis = 0;
            var syn = Jt65Codec.ComputeSyndromes(rx); var hardWord = Jt65Codec.RsDecode(rx, null, syn);
            if (hardWord != null) { best = hardWord; nhardMin = 0; for (var q = 0; q < 63; q++) if (hardWord[q] != rx[q]) nhardMin++; ntotalMin = 0; bestMis = nhardMin; pp1 = Pp(hardWord); ncand = 1; }
            else if (syncMetric >= MinMetricForTrials)
            {
                var nsum = prob.Sum(); var idx = Enumerable.Range(0, 63).OrderByDescending(q => prob[q]).ToArray();      // best first
                var thresh0 = new double[63];
                for (var rank = 0; rank < 63; rank++)
                {
                    var jx = idx[62 - rank]; var ratio = prob2[jx] / (prob[jx] + 0.01); var ii = Math.Min(7, (int)(7.999 * ratio)); var jj = (62 - rank) / 8;
                    thresh0[rank] = 1.3 * PErr[ii, jj];
                }
                var rnd = new Random(1); var truthHits = 0; _ = truthHits;
                for (var k = 1; k <= Trials && nsum > 0; k++)
                {
                    var era = new List<int>();
                    for (var rank = 0; rank < 63; rank++) if (rnd.Next(100) < thresh0[rank] && era.Count < 51) era.Add(idx[62 - rank]);
                    var cw = Jt65Codec.RsDecode(rx, era, syn);
                    if (cw == null) continue;
                    ncand++; int nhard = 0, nsoft = 0;
                    if (Truth != null && cw.SequenceEqual(Truth)) { truthHits++; Trace?.Invoke($"   truth found at trial {k} (pp {Pp(cw):0.00}, current best pp {pp1:0.00})"); }
                    for (var q = 0; q < 63; q++) if (cw[q] != rx[q]) { nhard++; if (cw[q] != rx2[q]) nsoft += prob[q]; }
                    nsoft = 63 * nsoft / nsum; var ntotal = nhard + nsoft; var pp = Pp(cw);
                    if (pp > pp1) { pp2 = pp1; pp1 = pp; best = cw; nhardMin = nhard; nsoftMin = nsoft; ntotalMin = ntotal; bestMis = nhard; }
                    else if (pp > pp2 && pp != pp1) pp2 = pp;
                    if (nhardMin <= 41 && ntotalMin <= 71) break;
                }
            }
            var rtt = pp1 > 0 ? pp2 / pp1 : 1000;
            Trace?.Invoke($"cand f {freq:0.0} start {start:0.00} sync-z {candScore:0.0} metric {syncMetric:0.000}: candidates {ncand}, nhard {nhardMin}, ntotal {ntotalMin}, rtt {rtt:0.00}");
            if (best == null || ntotalMin > 81 || rtt > 0.87) return null;
            var bestZ = (pp1 - 1) * Math.Sqrt(63);
            var text = Jt65Message.Unpack(best.Skip(51).ToArray());
            if (text == null) return null;
            // SNR: tone energy over noise, referred to 2500 Hz
            var snrRatio = Math.Max(1e-3, (syncMean / Math.Max(1e-12, noiseMean)) - 1);
            var snr = 10 * Math.Log10(snrRatio) + 10 * Math.Log10(_bin / 2500.0);
            return new Jt65Decode(text, freq, start - 1.0, snr, bestZ, bestMis);
        }


        /// <summary>Diagnosis: the data-based refinement from a given starting point.</summary>
        public (double Freq, double Start) RefineFrom(float[] x12k, double freqHz, double startSeconds) => RefineWithData(Resample(x12k), freqHz, startSeconds);

        /// <summary>Diagnosis: decode at a given frequency and start (no search).</summary>
        public Jt65Decode? DecodeAt(float[] x12k, double freqHz, double startSeconds) => DecodeAligned(Resample(x12k), freqHz, startSeconds, 1.0, 0);

        /// <summary>Diagnosis: with the exact frequency and start time, how many of the 63 hard decisions of the true word are right (the others cost RS errors).</summary>
        public (int Correct, double MeanTrueRatio) Analyse(float[] x12k, double freqHz, double startSeconds, int[] truthSent)
        {
            var x = Resample(x12k); var e = DataEnergies(x, freqHz, startSeconds, out _, out _);
            var tx = Jt65Codec.Interleave(truthSent, true).Select(Jt65Codec.Gray).ToArray();       // tone numbers (0..63) in order of transmission
            var correct = 0; double ratio = 0;
            for (var i = 0; i < 63; i++) { int b = 0; for (var k = 1; k < 64; k++) if (e[i][k] > e[i][b]) b = k; if (b == tx[i]) correct++; ratio += e[i][tx[i]] / (e[i].Sum() / 64); }
            return (correct, ratio / 63);
        }


        /// <summary>Diagnosis: for a known message, the frequency offset (Hz) at which each group of data symbols has most energy, to see drift.</summary>
        public List<string> DriftProfile(float[] x12k, double freqHz, double startSeconds, int[] truthSent, int groups = 7)
        {
            var x = Resample(x12k); var tones = Jt65Codec.Tones(truthSent.Skip(51).ToArray()); var res = new List<string>();
            var per = Jt65Codec.Symbols / groups;
            for (var g = 0; g < groups; g++)
            {
                double bestE = -1, bestD = 0; var sync = 0.0;
                for (var d = -30; d <= 30; d++)
                {
                    var dh = d * 0.1; double e = 0, es = 0;
                    for (var i = g * per; i < (g + 1) * per && i < Jt65Codec.Symbols; i++)
                    {
                        var f = freqHz + dh + tones[i] * _df; var en = ToneEnergy(x, startSeconds * Rate + i * _nsps, f);
                        e += en;
                    }
                    if (e > bestE) { bestE = e; bestD = dh; }
                }
                res.Add($"symbols {g * per}-{(g + 1) * per - 1}: best offset {bestD:+0.0;-0.0} Hz");
            }
            return res;
        }

        // ------------------------------------------------------------------ public

        public List<Jt65Decode> Decode(float[] x12k)
        {
            var found = new List<Jt65Decode>(); var sw = System.Diagnostics.Stopwatch.StartNew();
            var x = Resample(x12k); var tRes = sw.ElapsedMilliseconds;
            var cands = FindCandidates(x); var tCoarse = sw.ElapsedMilliseconds - tRes;
            Trace?.Invoke($"timing: resample {tRes} ms, coarse {tCoarse} ms, {cands.Count} candidates");
            foreach (var cand in cands)
            {
                var t0 = sw.ElapsedMilliseconds;
                var d = TryCandidate(x, cand);
                Trace?.Invoke($"timing: candidate f {cand.FreqHz:0.0} {sw.ElapsedMilliseconds - t0} ms");
                if (d != null && !found.Any(f => f.Text == d.Text)) found.Add(d);
            }
            return found;
        }
    }
}
