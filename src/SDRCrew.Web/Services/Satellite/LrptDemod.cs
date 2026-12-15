using System;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Native demodulator for the Meteor-M "LRPT" downlink at 137 MHz: OQPSK at 72 000 symbols/s, root-raised-cosine pulses.
    /// Takes complex baseband (any rate that is a whole multiple of 36 kHz, 144 kHz or 288 kHz is typical) and produces one soft value per half symbol,
    /// alternating between the two rails (so a symbol pair is two consecutive values). Carrier recovery is a Costas loop, timing recovery
    /// a Gardner detector steering a polyphase matched filter. Written from the textbook description of those loops.
    /// </summary>
    public sealed class LrptDemod
    {
        private readonly double _symbolRate;
        private const int Arms = 32;                    // fractional-delay arms of the matched filter
        private const int SpanSymbols = 8;              // filter length, in symbols

        private readonly double _fs, _sps;
        private readonly int _len;
        private readonly float[][] _h;                  // [arm][tap], real RRC
        // input buffer (already mixed to near baseband)
        private float[] _re = new float[1 << 16], _im = new float[1 << 16];
        private int _count;                             // valid samples in the buffer
        private long _base;                             // absolute index of buffer[0]
        private double _pos;                            // absolute position of the next output instant
        // coarse oscillator
        private double _mixPhase, _mixFreq;             // radians per input sample
        private bool _haveFreq;
        // carrier loop (works on filter output, after the coarse mixer)
        private double _theta, _cfreq;
        private readonly double _alpha, _beta;
        // timing loop
        private double _stepAdj, _gp = 0.002, _gi = 0.00003;
        private int _step;                              // half-step counter (rail = step & 1)
        private Complex _z1, _z2;                       // previous two outputs (derotated, normalised)
        private double _agc = 1;
        private float _lastOther;                       // value of the previous half-step on the other rail
        public double LockQuality { get; private set; }
        public double TimingAdj => _stepAdj;
        public double CarrierHz => (_mixFreq + _cfreq) * _fs / (2 * Math.PI);
        private double _lqAcc; private int _lqN;

        public LrptDemod(double sampleRate, double symbolRate = 72000, double rolloff = 0.6, double carrierBw = 0.0007)
        {
            _fs = sampleRate; _symbolRate = symbolRate; _sps = sampleRate / symbolRate;
            _len = 2 * (int)Math.Round(SpanSymbols * _sps) + 1;
            _h = new float[Arms][];
            var beta = rolloff;
            for (var a = 0; a < Arms; a++)
            {
                _h[a] = new float[_len]; double sum = 0;
                for (var j = 0; j < _len; j++)
                {
                    var tau = (a / (double)Arms + _len / 2 - j) / _sps;      // time in symbols
                    var v = Rrc(tau, beta); _h[a][j] = (float)v; sum += v;
                }
                // unity gain per arm is not needed (AGC follows) but keeps the arms matched in level
                for (var j = 0; j < _len; j++) _h[a][j] = (float)(_h[a][j] / sum * 1.0);
            }
            // second order loop, damping 0.707, noise bandwidth about 0.7 % of the half-step rate
            var bw = carrierBw; const double zeta = 0.7071;
            var d = 1 + 2 * zeta * bw + bw * bw;
            _alpha = 4 * zeta * bw / d; _beta = 4 * bw * bw / d;
            _pos = _len;
        }

        private static double Rrc(double t, double beta)
        {
            if (Math.Abs(t) < 1e-9) return 1 - beta + 4 * beta / Math.PI;
            if (Math.Abs(Math.Abs(4 * beta * t) - 1) < 1e-9)
                return beta / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * beta)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * beta)));
            var num = Math.Sin(Math.PI * t * (1 - beta)) + 4 * beta * t * Math.Cos(Math.PI * t * (1 + beta));
            var den = Math.PI * t * (1 - Math.Pow(4 * beta * t, 2));
            return num / den;
        }

        /// <summary>Estimates the carrier offset (Hz) from the centre of mass of the power spectrum.</summary>
        public static double EstimateOffset(ReadOnlySpan<float> iq, double fs, bool lineSearch = true)
        {
            const int N = 2048; var blocks = Math.Min(iq.Length / 2 / N, 64);
            if (blocks < 1) return 0;
            var p = new double[N]; var re = new double[N]; var im = new double[N];
            for (var b = 0; b < blocks; b++)
            {
                for (var i = 0; i < N; i++)
                {
                    var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N);
                    re[i] = iq[(b * N + i) * 2] * w; im[i] = iq[(b * N + i) * 2 + 1] * w;
                }
                SatIqPostDecoder.Fft(re, im);
                for (var i = 0; i < N; i++) p[i] += re[i] * re[i] + im[i] * im[i];
            }
            var sorted = (double[])p.Clone(); Array.Sort(sorted); var floor = sorted[N / 2] * 1.5;
            // the satellite leaves a narrow residual carrier line in the middle of the signal: if there is a clear one, use it
            if (lineSearch)
            {
                var bi = -1; double bp = 0, bratio = 0;
                for (var i = 0; i < N; i++)
                {
                    var f = (i < N / 2 ? i : i - N) * fs / N; if (Math.Abs(f) > 0.3 * fs) continue;
                    double nb = 0; var cnt = 0;
                    for (var k = 4; k <= 16; k++) { nb += p[(i + k) % N] + p[(i - k + N) % N]; cnt += 2; }
                    var ratio = p[i] / (nb / cnt + 1e-30);
                    if (ratio > bratio) { bratio = ratio; bp = p[i]; bi = i; }
                }
                if (bi >= 0 && bratio > 3)
                {
                    var l = p[(bi + N - 1) % N]; var r = p[(bi + 1) % N]; var d = (r - l) / Math.Max(1e-30, l + bp + r);
                    return ((bi < N / 2 ? bi : bi - N) + d) * fs / N;
                }
            }
            double sw = 0, sf = 0;
            for (var i = 0; i < N; i++)
            {
                var f = (i < N / 2 ? i : i - N) * fs / N;
                if (Math.Abs(f) > 0.45 * fs) continue;
                var w = Math.Max(0, p[i] - floor); sw += w; sf += w * f;
            }
            return sw > 0 ? sf / sw : 0;
        }

        // ---- tracking of the satellite's residual carrier line (it moves with the Doppler shift, about 15 Hz/s)
        private const int BlkLen = 1 << 15;
        private readonly double[] _blkRe = new double[BlkLen], _blkIm = new double[BlkLen];
        private int _blkN; private double _mixSlope, _lastLineHz = double.NaN; private int _lineMisses;
        private void TrackLine()
        {
            var re = new double[BlkLen]; var im = new double[BlkLen];
            for (var i = 0; i < BlkLen; i++) { var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / BlkLen); re[i] = _blkRe[i] * w; im[i] = _blkIm[i] * w; }
            SatIqPostDecoder.Fft(re, im);
            var p = new double[BlkLen]; for (var i = 0; i < BlkLen; i++) p[i] = re[i] * re[i] + im[i] * im[i];
            var binHz = _fs / BlkLen; var cur = double.IsNaN(_lastLineHz) ? _mixFreq * _fs / (2 * Math.PI) : _lastLineHz;
            // search +-200 Hz around where the line should be (the mixer frequency at the middle of the block)
            var centre = cur; int lo = (int)Math.Floor((centre - 200) / binHz), hi = (int)Math.Ceiling((centre + 200) / binHz);
            int bi = 0; double bp = 0;
            for (var k = lo; k <= hi; k++) { var i = ((k % BlkLen) + BlkLen) % BlkLen; if (p[i] > bp) { bp = p[i]; bi = k; } }
            double nb = 0; var cnt = 0;
            for (var k = 40; k <= 160; k++) { nb += p[(((bi + k) % BlkLen) + BlkLen) % BlkLen] + p[(((bi - k) % BlkLen) + BlkLen) % BlkLen]; cnt += 2; }
            var ratio = bp / (nb / cnt + 1e-30);
            if (ratio < 3) { if (++_lineMisses > 6) _lastLineHz = double.NaN; return; }
            _lineMisses = 0;
            var l = p[(((bi - 1) % BlkLen) + BlkLen) % BlkLen]; var r = p[(((bi + 1) % BlkLen) + BlkLen) % BlkLen]; var d = (r - l) / Math.Max(1e-30, l + bp + r);
            var hz = (bi + d) * binHz;                                   // line frequency at the middle of this block (relative to baseband, before our mixer)
            // the block was mixed with the running mixer, but we analysed the raw samples: hz is absolute
            var dtBlock = BlkLen / _fs;
            double slope = 0;
            if (!double.IsNaN(_lastLineHz)) slope = (hz - _lastLineHz) / dtBlock;       // Hz per second
            _lastLineHz = hz;
            // mixer at the end of this block: hz + slope * dt/2, then continues with the slope
            _mixFreq = 2 * Math.PI * (hz + slope * dtBlock / 2) / _fs;
            _mixSlope = 2 * Math.PI * slope / _fs / _fs;
            _lineTracked = true;
        }
        private bool _lineTracked;

        /// <summary>False for signals without a residual carrier line: the mixer then stays where <see cref="SetCoarseOffset"/> put it and the loop does the rest.</summary>
        public bool TrackResidualLine { get; set; } = true;
        /// <summary>
        /// False to leave the frequency estimate inside the carrier loop. The periodic hand-over to the input mixer loses it when a whole recording is pushed in one
        /// call (the samples are already mixed); Meteor LRPT and Aero work well as they are on real recordings and keep it.
        /// </summary>
        public bool HandOverToMixer { get; set; } = true;
        public void SetCoarseOffset(double hz) { _mixFreq = 2 * Math.PI * hz / _fs; _haveFreq = true; }

        /// <summary>Feeds interleaved I/Q floats; soft half-symbol values are appended to <paramref name="outValues"/>.</summary>
        /// <summary>Multiplies several filter taps at once. The sums are rounded in another order, and on a weak signal that changes which frames come out: Meteor and Aero keep the plain loop.</summary>
        public bool FastFilter { get; set; }
        private static void Filter(ReadOnlySpan<float> h, ReadOnlySpan<float> re, ReadOnlySpan<float> im, out float yr, out float yi)
        {
            var hv = MemoryMarshal.Cast<float, Vector<float>>(h); var rv = MemoryMarshal.Cast<float, Vector<float>>(re); var iv = MemoryMarshal.Cast<float, Vector<float>>(im);
            var ar = Vector<float>.Zero; var ai = Vector<float>.Zero;
            for (var k = 0; k < hv.Length; k++) { ar += rv[k] * hv[k]; ai += iv[k] * hv[k]; }
            yr = Vector.Sum(ar); yi = Vector.Sum(ai);
            for (var j = hv.Length * Vector<float>.Count; j < h.Length; j++) { yr += re[j] * h[j]; yi += im[j] * h[j]; }
        }

        public void Push(ReadOnlySpan<float> iq, List<float> outValues)
        {
            var n = iq.Length / 2;
            if (!_haveFreq) { SetCoarseOffset(EstimateOffset(iq, _fs)); }
            if (_count + n > _re.Length) { Array.Resize(ref _re, Math.Max(_re.Length * 2, _count + n)); Array.Resize(ref _im, _re.Length); }
            for (var i = 0; i < n; i++)
            {
                var c = Math.Cos(_mixPhase); var s = -Math.Sin(_mixPhase);            // e^{-j phase}
                var xr = iq[2 * i]; var xi = iq[2 * i + 1];
                _re[_count + i] = (float)(xr * c - xi * s); _im[_count + i] = (float)(xr * s + xi * c);
                _blkRe[_blkN] = xr; _blkIm[_blkN] = xi; if (++_blkN == BlkLen) { if (TrackResidualLine) TrackLine(); _blkN = 0; }
                _mixFreq += _mixSlope;
                _mixPhase += _mixFreq; if (_mixPhase > Math.PI) _mixPhase -= 2 * Math.PI; else if (_mixPhase < -Math.PI) _mixPhase += 2 * Math.PI;
            }
            _count += n;

            var half = _len / 2;
            while (true)
            {
                var abs = _pos; var idx = (long)Math.Floor(abs); var frac = abs - idx;
                var arm = (int)Math.Round(frac * Arms); if (arm >= Arms) { arm = 0; idx++; }
                var first = (int)(idx - _base) - half;
                if (first + _len > _count) break;
                if (first < 0) { _pos += _sps / 2; continue; }
                var h = _h[arm]; float yr = 0, yi = 0;
                if (FastFilter) Filter(h, _re.AsSpan(first, _len), _im.AsSpan(first, _len), out yr, out yi);
                else for (var j = 0; j < _len; j++) { yr += _re[first + j] * h[j]; yi += _im[first + j] * h[j]; }
                var y = new Complex(yr, yi);
                // carrier derotation
                var z = y * new Complex(Math.Cos(-_theta), Math.Sin(-_theta));
                var mag = Math.Abs(z.Real) + Math.Abs(z.Imaginary);
                _agc += 0.001 * (mag - _agc); if (_agc < 1e-9) _agc = 1e-9;
                z /= _agc * 0.5;                                                   // rails now average about 1
                var rail = _step & 1;
                var v = rail == 0 ? (float)z.Real : (float)z.Imaginary;
                // Costas error from the two adjacent rail values
                double a, b;
                if (rail == 0) { a = v; b = _lastOther; } else { a = _lastOther; b = v; }
                var err = Math.Sign(a) * b - Math.Sign(b) * a;
                err = Math.Clamp(err, -2, 2);
                _cfreq += _beta * err; _theta += _cfreq + _alpha * err;
                if (_theta > Math.PI) _theta -= 2 * Math.PI; else if (_theta < -Math.PI) _theta += 2 * Math.PI;
                // lock indicator: how far the rails sit from the decision points
                _lqAcc += Math.Abs(v); _lqN++;
                if (_lqN >= 20000) { LockQuality = _lqAcc / _lqN; _lqAcc = 0; _lqN = 0; }
                // Gardner timing error on the current rail
                double tErr = 0;
                if (_step >= 2)
                {
                    double cur = v, prev2 = rail == 0 ? _z2.Real : _z2.Imaginary, mid = rail == 0 ? _z1.Real : _z1.Imaginary;
                    tErr = Math.Clamp((cur - prev2) * mid, -2, 2);
                }
                _stepAdj += _gi * tErr;
                _stepAdj = Math.Clamp(_stepAdj, -0.05 * _sps / 2, 0.05 * _sps / 2);
                _pos += _sps / 2 - (_gp * tErr + _stepAdj);
                _z2 = _z1; _z1 = z; _lastOther = v; _step++;
                outValues.Add(v);
                // hand the carrier loop's integrator to the coarse mixer now and then so the matched filter sees a centred signal
                if (HandOverToMixer && !_lineTracked && (_step & 0x1FFF) == 0) { _mixFreq += _cfreq / (_sps / 2); _cfreq = 0; }
            }
            // discard consumed input
            var keep = (int)(Math.Floor(_pos) - _base) - _len;
            if (keep > 4096)
            {
                Array.Copy(_re, keep, _re, 0, _count - keep); Array.Copy(_im, keep, _im, 0, _count - keep);
                _count -= keep; _base += keep;
            }
        }
    }
}
