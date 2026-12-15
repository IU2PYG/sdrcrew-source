using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>What the acquisition found out about a DRM signal in a stretch of complex baseband.</summary>
    internal sealed class DrmAcquisition
    {
        public DrmMode Mode; public int SampleRate;
        public double Coherence;            // how well the guard interval matches the end of the symbol (0..1), the proof that this is DRM
        public int GuardStart;              // sample index (in the analysed buffer) where a guard interval starts
        public double FracFreqHz;           // frequency offset smaller than half a carrier spacing
        public int CarrierShift;            // whole carriers the spectrum is displaced from the nominal place
        public int FramePhase;              // symbol number, in the buffer's symbols, of the first symbol of a frame
        public double PilotScore;           // frame-sync metric at the winner and at the runner-up
        public double PilotScoreRunnerUp;
        public double TotalFreqHz(int fftSize) => FracFreqHz + CarrierShift * (double)SampleRate / fftSize;
        public override string ToString() => $"mode {Mode}, guard coherence {Coherence:0.00}, frac {FracFreqHz:0.0} Hz, shift {CarrierShift} carriers, frame phase {FramePhase} (score {PilotScore:0.00} vs {PilotScoreRunnerUp:0.00})";
    }

    /// <summary>
    /// The first stages of a DRM receiver working on complex baseband: which robustness mode (correlation of the guard interval with the end of the symbol, ES 201 980 8.2),
    /// symbol timing and the fractional frequency offset from the same correlation, the whole-carrier offset from the frequency pilots, the start of a frame from all pilots.
    /// Own implementation from the standard's structure; the cell grid comes from the port of Dream's table (DrmCellMap).
    /// </summary>
    internal static class DrmFrontEnd
    {
        public static int FftSizeOf(DrmMode m, int rate) => (m switch { DrmMode.A => 1152, DrmMode.B => 1024, DrmMode.C => 704, _ => 448 }) * rate / 48000;
        public static int GuardOf(DrmMode m, int rate) { var n = FftSizeOf(m, rate); return m switch { DrmMode.A => n / 9, DrmMode.B => n / 4, DrmMode.C => n * 4 / 11, _ => n * 11 / 14 }; }

        /// <summary>Guard-interval correlation of every mode over the first <paramref name="maxSymbols"/> symbols; returns the best.</summary>
        public static DrmAcquisition DetectMode(Complex[] x, int start, int length, int rate, out List<(DrmMode mode, double coherence)> all)
        {
            all = new List<(DrmMode, double)>(); DrmAcquisition? best = null;
            foreach (DrmMode m in Enum.GetValues(typeof(DrmMode)))
            {
                var tu = FftSizeOf(m, rate); var tg = GuardOf(m, rate); var ts = tu + tg;
                if (length < ts * 8 + tu) continue;
                var n = length - tu;
                // z[t] = x[t] x*[t + Tu]; window sums over the guard length by running sum
                var fold = new Complex[ts]; var foldEnergy = new double[ts];
                Complex run = 0; double runE = 0;
                for (var i = 0; i < tg; i++) { var a = x[start + i]; var b = x[start + i + tu]; run += a * Complex.Conjugate(b); runE += 0.5 * (a.Real * a.Real + a.Imaginary * a.Imaginary + b.Real * b.Real + b.Imaginary * b.Imaginary); }
                for (var t = 0; t + tg < n; t++)
                {
                    fold[t % ts] += run; foldEnergy[t % ts] += runE;
                    var a0 = x[start + t]; var b0 = x[start + t + tu]; var a1 = x[start + t + tg]; var b1 = x[start + t + tg + tu];
                    run += a1 * Complex.Conjugate(b1) - a0 * Complex.Conjugate(b0);
                    runE += 0.5 * (a1.Real * a1.Real + a1.Imaginary * a1.Imaginary + b1.Real * b1.Real + b1.Imaginary * b1.Imaginary - a0.Real * a0.Real - a0.Imaginary * a0.Imaginary - b0.Real * b0.Real - b0.Imaginary * b0.Imaginary);
                }
                var bp = 0; var bv = -1.0;
                for (var p = 0; p < ts; p++) { var v = fold[p].Magnitude / Math.Max(1e-9, foldEnergy[p]); if (v > bv) { bv = v; bp = p; } }
                all.Add((m, bv));
                if (best == null || bv > best.Coherence)
                    best = new DrmAcquisition { Mode = m, SampleRate = rate, Coherence = bv, GuardStart = start + bp, FracFreqHz = -Math.Atan2(fold[bp].Imaginary, fold[bp].Real) * rate / (2 * Math.PI * tu) };
            }
            return best ?? new DrmAcquisition();
        }

        /// <summary>Applies a frequency shift to the samples (in place copy).</summary>
        public static Complex[] Shift(Complex[] x, double hz, int rate)
        {
            var y = new Complex[x.Length]; var w = Complex.FromPolarCoordinates(1, -2 * Math.PI * hz / rate); var ph = Complex.One;
            for (var i = 0; i < x.Length; i++) { y[i] = x[i] * ph; ph *= w; if ((i & 1023) == 1023) ph /= ph.Magnitude; }
            return y;
        }

        /// <summary>FFT of consecutive symbols: row s holds bins 0..N-1 of the useful part of symbol s, derotated by the timing offset <paramref name="backoff"/> samples (the window starts that many samples before the end of the guard interval).</summary>
        public static Complex[][] Demodulate(Complex[] x, int guardStart, DrmMode mode, int rate, int symbols, int backoff = 2)
        {
            var n = FftSizeOf(mode, rate); var tg = GuardOf(mode, rate); var ts = n + tg; var fft = new DrmFft(n);
            var y = new Complex[symbols][]; var rot = new Complex[n];
            for (var b = 0; b < n; b++) { var k = b < n / 2 ? b : b - n; rot[b] = Complex.FromPolarCoordinates(1, 2 * Math.PI * k * backoff / n); }   // the window started `backoff` samples early: undo the linear phase
            for (var s = 0; s < symbols; s++)
            {
                var o = guardStart + s * ts + tg - backoff;
                if (o < 0 || o + n > x.Length) { Array.Resize(ref y, s); break; }
                y[s] = new Complex[n]; fft.Forward(x, o, y[s]);
                for (var b = 0; b < n; b++) y[s][b] *= rot[b];
            }
            return y;
        }

        /// <summary>
        /// The recording is not centred on the carrier grid: carrier k sits in bin k + shift and the signal is not shifted by whole carriers in the time domain, so the radio-frequency phase of
        /// every bin advances from symbol to symbol by 2 pi shift (Tu + Tg) / Tu = 2 pi shift Tg / Tu (mod 2 pi) (mode B, shift 254: half a turn; mode C, shift 177: 131 degrees).
        /// The transmitter's cells do not rotate, so the rows are derotated before any channel estimation; without it only recordings centred on a multiple of 1/Ts (all the baseband ones) decode.
        /// </summary>
        public static void Derotate(Complex[][] y, DrmMode mode, int rate, int shift)
        {
            var n = FftSizeOf(mode, rate); var tg = GuardOf(mode, rate);
            var frac = (((long)shift * tg) % n + n) % n / (double)n; if (frac == 0) return;
            for (var s = 0; s < y.Length; s++) { var r = Complex.FromPolarCoordinates(1, -2 * Math.PI * ((frac * s) % 1.0)); for (var b = 0; b < y[s].Length; b++) y[s][b] *= r; }
        }

        /// <summary>Whole-carrier offset from the three frequency pilots, which stay constant from symbol to symbol: the shift that makes their cross-symbol products add up.</summary>
        public static int FindCarrierShift(Complex[][] y, DrmMode mode, int rate, out double score)
        {
            var n = y[0].Length; var fp = mode switch { DrmMode.A => DrmTables.TableFreqPilRobModA, DrmMode.B => DrmTables.TableFreqPilRobModB, DrmMode.C => DrmTables.TableFreqPilRobModC, _ => DrmTables.TableFreqPilRobModD };
            var best = int.MinValue; var bestScore = -1.0; var second = 0.0; var limit = n / 2 - 5;
            var scores = new double[2 * limit + 1];
            for (var d = -limit; d <= limit; d++)
            {
                double sc = 0;
                for (var p = 0; p < fp.Length; p++)
                {
                    var k = fp[p][0] + d; var b = ((k % n) + n) % n; Complex acc = 0; double e = 0;
                    for (var s = 1; s < y.Length; s++)
                    {
                        var q = y[s][b] * Complex.Conjugate(y[s - 1][b]);
                        if (mode == DrmMode.D && p != fp.Length - 1 && (s & 1) == 1) q = -q;     // the first two pilots of mode D change sign every other symbol
                        acc += q; e += y[s][b].Magnitude * y[s - 1][b].Magnitude;
                    }
                    sc += acc.Magnitude / Math.Max(1e-9, e);
                }
                scores[d + limit] = sc;
                if (sc > bestScore) { second = bestScore; bestScore = sc; best = d; } else if (sc > second) second = sc;
            }
            score = bestScore / fp.Length;
            return best;
        }

        /// <summary>Start of the frame: the pilot pattern of each of the frame's symbols is compared with the received cells; the right phase makes the pilots agree in phase with their neighbours.</summary>
        public static int FindFramePhase(Complex[][] y, DrmCellMap map, int shift, out double best, out double runnerUp)
        {
            var n = y[0].Length; var spf = map.SymbolsPerFrame; var scores = new double[spf];
            // per frame symbol, the pilot cells in carrier order
            var pil = new List<(int car, Complex val)>[spf];
            for (var fs = 0; fs < spf; fs++)
            {
                pil[fs] = new List<(int, Complex)>();
                for (var c = 0; c < map.NumCarriers; c++) if (DrmCellMap.IsPilot(map.Map[fs][c])) pil[fs].Add((c + map.Kmin, map.Pilots[fs][c]));
            }
            for (var phi = 0; phi < spf; phi++)
            {
                double sc = 0; var cnt = 0;
                for (var s = 0; s < y.Length; s++)
                {
                    var fs = (s + phi) % spf; var list = pil[fs]; Complex prev = 0; var havePrev = false;
                    foreach (var (car, val) in list)
                    {
                        var b = (((car + shift) % n) + n) % n; var h = y[s][b] * Complex.Conjugate(val);
                        var mag = h.Magnitude; if (mag < 1e-9) { havePrev = false; continue; }
                        h /= mag;
                        if (havePrev) { sc += (h * Complex.Conjugate(prev)).Real; cnt++; }
                        prev = h; havePrev = true;
                    }
                }
                scores[phi] = cnt > 0 ? sc / cnt : 0;
            }
            var bi = 0; for (var i = 1; i < spf; i++) if (scores[i] > scores[bi]) bi = i;
            best = scores[bi]; runnerUp = double.MinValue; for (var i = 0; i < spf; i++) if (i != bi && scores[i] > runnerUp) runnerUp = scores[i];
            return bi;
        }

        /// <summary>The whole acquisition on a buffer: mode and timing, fractional and whole-carrier frequency, frame phase.</summary>
        public static DrmAcquisition Acquire(Complex[] x, int rate, int seconds = 3)
        {
            var len = Math.Min(x.Length, rate * seconds);
            var acq = DetectMode(x, 0, len, rate, out _);
            if (acq.Coherence < 0.05) return acq;
            var xs = Shift(x, acq.FracFreqHz, rate);
            var n = FftSizeOf(acq.Mode, rate); var ts = n + GuardOf(acq.Mode, rate);
            var syms = Math.Min(60, (len - acq.GuardStart) / ts - 1);
            var y = Demodulate(xs, acq.GuardStart, acq.Mode, rate, syms);
            acq.CarrierShift = FindCarrierShift(y, acq.Mode, rate, out _);
            Derotate(y, acq.Mode, rate, acq.CarrierShift);
            var map = new DrmCellMap(acq.Mode, 3, rate);
            acq.FramePhase = FindFramePhase(y, map, acq.CarrierShift, out var b, out var r); acq.PilotScore = b; acq.PilotScoreRunnerUp = r;
            return acq;
        }

    }
}
