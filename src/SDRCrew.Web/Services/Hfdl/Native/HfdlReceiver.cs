using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Hfdl.Native
{
    /// <summary>Choices the specification leaves open in the text (bit and chip order, direction of the cyclic shift...), kept switchable so they can be fixed on real recordings.</summary>
    public sealed class HfdlHypothesis
    {
        public bool M1ShiftLeft = true;
        public bool ChipLsbFirst;
        public bool InvertB;
        public bool SwapChips;
        public bool ScramblerOnAllSymbols;
        public int ScramblerOffset;
        public int Interleaver;             // 0: as derived from the text, 1: write and read roles swapped
        public bool Equalize = true;
        public double RollOff = 0.6;
        public override string ToString() => $"shiftL={M1ShiftLeft} chipLsb={ChipLsbFirst} invB={InvertB} swap={SwapChips} scrAll={ScramblerOnAllSymbols} scrOff={ScramblerOffset} il={Interleaver} eq={Equalize} a={RollOff}";
    }

    /// <summary>One burst found on the channel: what its preamble says and the octets that came out of the decoder.</summary>
    public sealed class HfdlBurst
    {
        public long StartSample;
        public int BitRate; public bool LongInterleaver;
        public double FrequencyOffsetHz;                 // of the carrier, seen from the channel centre
        public double PreambleScore, SnrDb, PathMetric, PathRatio, PairAgree;
        public byte[] Octets = Array.Empty<byte>();
        public int Symbols;
        public override string ToString() => $"{BitRate} bit/s {(LongInterleaver ? "4.2s" : "1.8s")} off {FrequencyOffsetHz:0.0} Hz score {PreambleScore:0.00} snr {SnrDb:0.0} dB";
    }

    /// <summary>
    /// HFDL burst receiver for one channel, written from ARINC 635: the channel arrives as complex baseband with the carrier (the suppressed carrier plus 1440 Hz) moved to zero.
    /// Matched filter, search of the A-A preamble with a differential correlation (insensitive to the carrier offset), carrier and phase from the known symbols, the M1 sequence
    /// that tells the bit rate and the interleaver, the probe symbols that follow every 30 data symbols to track the phase, descrambling, PSK demapping, deinterleaving and the
    /// soft decision Viterbi decoder. The octets come out as the link layer expects them.
    /// </summary>
    public sealed class HfdlReceiver
    {
        public event Action<HfdlBurst>? BurstReceived;
        public HfdlHypothesis Hyp { get; set; } = new();
        public long Bursts { get; private set; }
        public double DetectionThreshold { get; set; } = 0.22;
        /// <summary>A burst whose whole known preamble does not match at least this well (0..1) is not decoded.</summary>
        public double MinPreambleScore { get; set; } = 0.35;

        private readonly double _fs, _sps;
        private readonly Complex[] _taps; private readonly Complex[] _ring;
        private int _ringPos;
        private readonly List<Complex> _y = new(); private long _base;      // filtered samples and the absolute index of _y[0]
        private long _next;
        private bool _inPeak; private double _bestRho; private long _bestIdx;
        private readonly List<long> _pending = new();
        private readonly int _needA, _needBurst;
        private const int MaxBurstSymbols = HfdlTables.PreambleSymbols + 168 * HfdlTables.FrameSymbols + 30;

        public HfdlReceiver(double sampleRateHz, HfdlHypothesis? hyp = null)
        {
            if (hyp != null) Hyp = hyp;
            _fs = sampleRateHz; _sps = sampleRateHz / HfdlTables.SymbolRate;
            if (_sps < 3) throw new ArgumentException("at least 3 samples per symbol are needed");
            var span = 4; var n = (int)Math.Round(span * 2 * _sps) | 1;
            _taps = new Complex[n]; _ring = new Complex[n];
            double sum = 0; var a = Hyp.RollOff;
            for (var k = 0; k < n; k++)
            {
                var t = (k - n / 2) / _sps; var h = Srrc(t, a); _taps[k] = h; sum += h * h;
            }
            var norm = 1 / Math.Sqrt(sum); for (var k = 0; k < n; k++) _taps[k] *= norm;
            _needA = (int)(254 * _sps) + 4; _needBurst = (int)(MaxBurstSymbols * _sps) + 8;
        }

        private static double Srrc(double t, double a)
        {
            if (Math.Abs(t) < 1e-9) return 1 - a + 4 * a / Math.PI;
            if (Math.Abs(Math.Abs(4 * a * t) - 1) < 1e-9) return a / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * a)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * a)));
            return (Math.Sin(Math.PI * t * (1 - a)) + 4 * a * t * Math.Cos(Math.PI * t * (1 + a))) / (Math.PI * t * (1 - Math.Pow(4 * a * t, 2)));
        }

        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q)
        {
            for (var k = 0; k < i.Length; k++)
            {
                _ring[_ringPos] = new Complex(i[k], q[k]);
                Complex acc = 0; var idx = _ringPos; var n = _taps.Length;
                for (var j = 0; j < n; j++) { acc += _ring[idx] * _taps[j]; if (--idx < 0) idx = n - 1; }
                _ringPos = (_ringPos + 1) % n;
                _y.Add(acc);
            }
            Detect();
            Decodes();
            Trim();
        }

        private Complex At(double p)
        {
            var idx = (long)Math.Floor(p) - _base; var f = p - Math.Floor(p);
            return _y[(int)idx] * (1 - f) + _y[(int)idx + 1] * f;
        }

        /// <summary>Differential correlation of the 254 symbols of A-A starting at the (fractional) position p; 0..1.</summary>
        private double Rho(double p)
        {
            var y = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_y);
            var basePos = p - _base; var sps = _sps;
            double cr = 0, ci = 0, energy = 0; double pr = 0, pi = 0, prevA = HfdlTables.A[0];
            for (var k = 0; k < 254; k++)
            {
                var pos = basePos + k * sps; var i0 = (int)pos; var f = pos - i0;
                var a0 = y[i0]; var a1 = y[i0 + 1];
                var xr = a0.Real + (a1.Real - a0.Real) * f; var xi = a0.Imaginary + (a1.Imaginary - a0.Imaginary) * f;
                if (k > 0)
                {
                    // d = x * conj(prev)
                    var dr = xr * pr + xi * pi; var di = xi * pr - xr * pi;
                    var a = HfdlTables.A[k % 127]; var t = a * prevA;
                    cr += dr * t; ci += di * t; energy += Math.Sqrt(dr * dr + di * di);
                    prevA = a;
                }
                pr = xr; pi = xi;
            }
            return energy < 1e-12 ? 0 : Math.Sqrt(cr * cr + ci * ci) / energy;
        }

        private void Detect()
        {
            if (_next < _base) _next = _base;
            while (_next + _needA < _base + _y.Count)
            {
                var r = Rho(_next);
                if (r > DetectionThreshold)
                {
                    if (!_inPeak || r > _bestRho) { _bestRho = r; _bestIdx = _next; }
                    _inPeak = true;
                }
                else if (_inPeak && _next > _bestIdx + (long)(2 * _sps)) { _pending.Add(_bestIdx); _inPeak = false; _bestRho = 0; }
                _next++;
            }
        }

        private void Decodes()
        {
            while (_pending.Count > 0 && _pending[0] + _needBurst < _base + _y.Count)
            {
                var c = _pending[0]; _pending.RemoveAt(0);
                try { var b = Decode(c); if (b != null) { Bursts++; BurstReceived?.Invoke(b); } } catch (Exception) { }
            }
        }

        private void Trim()
        {
            var keep = _next - 2; if (_pending.Count > 0) keep = Math.Min(keep, _pending[0] - 4);
            var drop = (int)Math.Max(0, keep - _base);
            if (drop > 20000) { _y.RemoveRange(0, drop); _base += drop; }
        }

        // ---------------------------------------------------------------------------------------------------------------------------------

        private HfdlBurst? Decode(long cand)
        {
            // fine timing: the best of a few sub-sample positions around the candidate
            double p0 = cand, best = -1;
            for (var d = -1.0; d <= 1.0; d += 0.25) { var r = Rho(cand + d); if (r > best) { best = r; p0 = cand + d; } }
            var total = MaxBurstSymbols;
            var s = new Complex[total];
            for (var k = 0; k < total; k++) s[k] = At(p0 + k * _sps);

            // carrier offset and phase from A-A
            var z = new Complex[254]; for (var k = 0; k < 254; k++) z[k] = s[k] * (double)HfdlTables.A[k % 127];
            Complex acc = 0; for (var k = 0; k < 253; k++) acc += z[k + 1] * Complex.Conjugate(z[k]);
            var w = Math.Atan2(acc.Imaginary, acc.Real);

            // which M1: the shift tells the bit rate and the interleaver length
            var bestShift = -1; double bestC = 0, second = 0;
            for (var sh = 0; sh < 8; sh++)
            {
                var m1 = HfdlTables.M1(HfdlTables.M1Shifts[sh], Hyp.M1ShiftLeft);
                Complex c = 0; for (var k = 0; k < 127; k++) c += s[254 + k] * Complex.FromPolarCoordinates(1, -w * (254 + k)) * (double)m1[k];
                var m = c.Magnitude;
                if (m > bestC) { second = bestC; bestC = m; bestShift = sh; } else if (m > second) second = m;
            }
            if (bestShift < 0 || bestC < 1.6 * Math.Max(second, 1e-9)) return null;
            var m1b = HfdlTables.M1(HfdlTables.M1Shifts[bestShift], Hyp.M1ShiftLeft);
            var bps = new[] { 1, 1, 2, 3 }[bestShift % 4]; var rate = HfdlTables.BitRates[bestShift % 4]; var longIl = bestShift >= 4;
            var frames = longIl ? 168 : 72; var nSym = HfdlTables.PreambleSymbols + frames * HfdlTables.FrameSymbols;

            // known symbols of the preamble: A A M1 M2 T*9
            var known = new double[HfdlTables.PreambleSymbols];
            for (var k = 0; k < 254; k++) known[k] = HfdlTables.A[k % 127];
            for (var k = 0; k < 127; k++) known[254 + k] = m1b[k];
            for (var k = 0; k < 15; k++) known[381 + k] = m1b[k];
            for (var t = 0; t < 9; t++) for (var k = 0; k < 15; k++) known[396 + 15 * t + k] = HfdlTables.T[k];
            var zz = new Complex[known.Length]; for (var k = 0; k < known.Length; k++) zz[k] = s[k] * known[k];
            acc = 0; for (var k = 0; k + 1 < known.Length; k++) acc += zz[k + 1] * Complex.Conjugate(zz[k]);
            w = Math.Atan2(acc.Imaginary, acc.Real);
            Complex ph = 0; for (var k = 0; k < known.Length; k++) ph += zz[k] * Complex.FromPolarCoordinates(1, -w * k);
            var phase0 = Math.Atan2(ph.Imaginary, ph.Real);
            var score = ph.Magnitude / Math.Max(1e-12, Sum(zz));
            if (score < MinPreambleScore) return null;

            // anchors: the probes (9 in the preamble, one after each 30 data symbols)
            var anchors = new List<(double c, double theta, double amp)>();
            double thPrev = phase0 + w * 0;      // the phase of symbol 0
            var cx = new List<double>();
            void Anchor(int start)
            {
                var c = start + 7.0; Complex a = 0;
                for (var k = 0; k < 15; k++) a += s[start + k] * (double)HfdlTables.T[k] * Complex.FromPolarCoordinates(1, -w * (start + k - c));
                var th = Math.Atan2(a.Imaginary, a.Real);
                var pred = anchors.Count == 0 ? phase0 + w * c : anchors[^1].theta + w * (c - anchors[^1].c);
                th = pred + Wrap(th - pred);
                anchors.Add((c, th, a.Magnitude / 15));
                // follow the frequency slowly
                if (anchors.Count >= 2) { var (c1, t1, _) = anchors[^2]; var wn = (th - t1) / (c - c1); w = 0.7 * w + 0.3 * wn; }
            }
            for (var t = 0; t < 9; t++) Anchor(396 + 15 * t);
            for (var f = 0; f < frames; f++) Anchor(HfdlTables.PreambleSymbols + HfdlTables.FrameSymbols * f + HfdlTables.FrameData);
            _ = thPrev; _ = cx;

            // noise: scatter of the probes around the ideal
            double noise = 0, sig = 0; var cnt = 0;
            for (var a = 0; a < anchors.Count; a++)
            {
                var (c, th, amp) = anchors[a]; var start = (int)(c - 7);
                var e = Complex.FromPolarCoordinates(1, -(InterpTheta(anchors, start + 7.0, a)));
                for (var k = 0; k < 15; k++)
                {
                    var x = s[start + k] * e * (double)HfdlTables.T[k] / Math.Max(1e-9, amp);
                    noise += (x - 1).Magnitude * (x - 1).Magnitude; sig += 1; cnt++;
                }
            }
            var sigma2 = Math.Max(0.02, noise / Math.Max(1, cnt) / 2);

            var ctx = new Context { S = s, Anchors = anchors, Frames = frames, Bps = bps, Rate = rate, LongIl = longIl, NSym = nSym, W = w, Score = score, Sigma2 = sigma2, Cand = cand };
            if (SweepResult != null && Sweep != null) foreach (var h in Sweep) { try { var r = Finish(ctx, h); if (r != null) SweepResult(h, r); } catch (Exception) { } }
            return Finish(ctx, Hyp);
        }

        /// <summary>What a burst needs after its preamble has been found: the symbols, the phase anchors and the noise.</summary>
        private sealed class Context
        {
            public Complex[] S = Array.Empty<Complex>(); public List<(double c, double theta, double amp)> Anchors = new();
            public int Frames, Bps, Rate, NSym; public bool LongIl; public double W, Score, Sigma2; public long Cand;
        }

        /// <summary>For tests of the open choices: every burst found is decoded again with each of these, and reported through <see cref="SweepResult"/>.</summary>
        public List<HfdlHypothesis>? Sweep { get; set; }
        public Action<HfdlHypothesis, HfdlBurst>? SweepResult { get; set; }
        /// <summary>Test hook: the soft chips of a burst in the order they were transmitted (before the deinterleaver), with the rate and the interleaver length.</summary>
        public Action<float[], int, bool, double>? ChipsDump { get; set; }

        private HfdlBurst? Finish(Context c, HfdlHypothesis h)
        {
            var s = c.S; var anchors = c.Anchors; var frames = c.Frames; var bps = c.Bps; var rate = c.Rate; var longIl = c.LongIl; var nSym = c.NSym; var w = c.W; var score = c.Score; var sigma2 = c.Sigma2; var cand = c.Cand;
            // data symbols
            var nData = frames * HfdlTables.FrameData; var xs = new Complex[nData]; var di = 0;
            for (var f = 0; f < frames; f++)
            {
                var start = HfdlTables.PreambleSymbols + HfdlTables.FrameSymbols * f;
                var aPrev = f == 0 ? 8 : 9 + f - 1; var aNext = 9 + f;              // anchor indices bracketing this frame's data
                for (var k = 0; k < HfdlTables.FrameData; k++)
                {
                    var idx = start + k;
                    var (c0, t0, g0) = anchors[aPrev]; var (c1, t1, g1) = anchors[aNext];
                    var u = (idx - c0) / (c1 - c0);
                    var th = t0 + (t1 - t0) * u; var g = Math.Max(1e-9, g0 + (g1 - g0) * u);
                    var x = s[idx] * Complex.FromPolarCoordinates(1 / g, -th);
                    var si = h.ScramblerOnAllSymbols ? f * HfdlTables.FrameSymbols + k : di;
                    if (HfdlTables.Scrambler[(si + h.ScramblerOffset) % 120] == 1) x = -x;
                    xs[di++] = x;
                }
            }

            // soft chips
            var chips = Demap(xs, bps, sigma2, h);
            ChipsDump?.Invoke(chips, rate, longIl, c.Cand);
            var L = chips.Length;
            if (L % 40 != 0) return null;
            var deint = Deinterleave(chips, longIl, h);
            float[] soft; double agree = 0;
            if (rate == 300) { var same = 0; for (var k = 0; k + 1 < deint.Length; k += 2) if ((deint[k] > 0) == (deint[k + 1] > 0)) same++; agree = same / (double)(deint.Length / 2); }
            if (rate == 300) { soft = new float[L / 2]; for (var k = 0; k < soft.Length; k++) soft[k] = 0.5f * (deint[2 * k] + deint[2 * k + 1]); }
            else soft = deint;
            if (h.SwapChips) for (var k = 0; k + 1 < soft.Length; k += 2) (soft[k], soft[k + 1]) = (soft[k + 1], soft[k]);
            var bits = HfdlViterbi.Decode(soft, h.InvertB, out var pm);
            double sumAbs = 0; foreach (var v in soft) sumAbs += Math.Abs(v);
            var oct = new byte[bits.Length / 8];
            for (var k = 0; k < oct.Length; k++) { var v = 0; for (var b = 0; b < 8; b++) v |= bits[8 * k + b] << b; oct[k] = (byte)v; }
            return new HfdlBurst
            {
                StartSample = cand, BitRate = rate, LongInterleaver = longIl, FrequencyOffsetHz = w * HfdlTables.SymbolRate / (2 * Math.PI), PreambleScore = score,
                SnrDb = 10 * Math.Log10(1 / (2 * sigma2)), PathMetric = pm, PathRatio = sumAbs > 0 ? pm / sumAbs : 0, PairAgree = agree, Octets = oct, Symbols = nSym,
            };
        }

        private static double Sum(Complex[] z) { double s = 0; foreach (var c in z) s += c.Magnitude; return s; }
        private static double Wrap(double a) { while (a > Math.PI) a -= 2 * Math.PI; while (a < -Math.PI) a += 2 * Math.PI; return a; }
        private static double InterpTheta(List<(double c, double theta, double amp)> an, double c, int idx) => an[idx].theta;

        // constellation: index (as the bits read MSB first) -> phase
        private static readonly double[] P2 = { 0, 180 };
        private static readonly double[] P4 = { 0, 90, 270, 180 };                         // 00, 01, 10, 11 -> 0, 90, 270, 180
        private static readonly double[] P8 = { 0, 45, 135, 90, 315, 270, 180, 225 };      // 000..111 -> 0 45 135 90 315 270 180 225

        private static float[] Demap(Complex[] x, int bps, double sigma2, HfdlHypothesis h)
        {
            var phases = bps == 1 ? P2 : bps == 2 ? P4 : P8; var m = 1 << bps;
            var pts = new Complex[m]; for (var i = 0; i < m; i++) pts[i] = Complex.FromPolarCoordinates(1, phases[i] * Math.PI / 180);
            var o = new float[x.Length * bps];
            for (var n = 0; n < x.Length; n++)
                for (var b = 0; b < bps; b++)
                {
                    double d0 = double.MaxValue, d1 = double.MaxValue;
                    for (var i = 0; i < m; i++)
                    {
                        var d = (x[n] - pts[i]).Magnitude; d *= d;
                        var bit = h.ChipLsbFirst ? (i >> b) & 1 : (i >> (bps - 1 - b)) & 1;
                        if (bit == 0) { if (d < d0) d0 = d; } else if (d < d1) d1 = d;
                    }
                    o[n * bps + b] = (float)((d1 - d0) / (2 * sigma2));
                }
            return o;
        }

        private static float[] Deinterleave(float[] rx, bool longIl, HfdlHypothesis h)
        {
            var L = rx.Length; var N = L / 40; var shift = longIl ? 23 : 17; var o = new float[L];
            var map = new int[40 * N];                       // (row,col) -> chip index i of the stream that was written
            for (var i = 0; i < L; i++) { var row = 9 * (i % 40) % 40; var col = i / 40; map[row * N + col] = i; }
            for (var j = 0; j < L; j++)
            {
                var row = j % 40; var col = (((j / 40) - (long)shift * j) % N + N) % N;       // every chip: the next row and 17 (23) columns back; after row 39 one column on
                if (h.Interleaver == 0) o[map[row * N + col]] = rx[j];
                else
                {
                    // roles swapped: the received chip j goes to the (row,col) of the read order, and the stream is read in the write order
                    o[j] = rx[map[row * N + col]];
                }
            }
            return o;
        }
    }
}
