using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>
    /// Native TETRA demodulator, written from ETSI EN 300 392-2 clause 5 (no code of other programs): complex baseband of ONE 25 kHz channel in,
    /// modulation bits out (two per symbol, 18 000 symbols/s = 36 kbit/s). Chain: root-raised-cosine matched filter (roll-off 0,35, clause 5.5),
    /// Gardner symbol timing recovery with a cubic interpolator, differential pi/4-DQPSK decision (table 5.1), and a slow estimate of the carrier
    /// offset from the symbol-to-symbol rotation (a frequency error only adds a constant angle to every phase transition).
    /// </summary>
    public sealed class TetraDemodulator
    {
        public const double SymbolRate = 18000.0;

        private readonly double _fs, _sps;
        private readonly float[] _taps;
        private readonly List<(float i, float q)> _mf = new();   // matched-filter output, kept as a rolling buffer
        private readonly float[] _hi, _hq;                         // input history for the filter
        private int _hpos;
        private long _mfBase;                                      // absolute index of _mf[0]
        private double _pos;                                       // next strobe position (absolute sample index)
        private double _omega;                                     // current symbol period in samples (tracked)
        private (double i, double q) _prev;
        private bool _havePrev;
        private double _agc = 1.0;
        private double _biasSin, _biasCos = -1;                    // running mean of exp(j*4*delta): its angle is pi + 4*bias
        private readonly double _loopKp, _loopKi;

        public double TimingSign { get; set; } = -1;   // verified on a real recording: with +1 the loop drifts (phase error 0,37 rad), with -1 it locks (0,05 rad)
        public double FrequencyOffsetHz { get; private set; }
        /// <summary>Mean distance (radians, 0 = perfect) of the phase transitions from the four ideal ones; ~0.1-0.3 on a good signal, ~0.8 on noise.</summary>
        public double PhaseError { get; private set; } = 1;
        public long Symbols { get; private set; }

        public TetraDemodulator(double sampleRateHz, double loopBandwidth = 0.01)
        {
            _fs = sampleRateHz; _sps = sampleRateHz / SymbolRate; _omega = _sps;
            _taps = RootRaisedCosine(_sps, 0.35, 10);
            _hi = new float[_taps.Length]; _hq = new float[_taps.Length];
            _loopKp = loopBandwidth * 4; _loopKi = loopBandwidth * loopBandwidth * 2;
            _pos = 8;
        }

        /// <summary>Taps of a root-raised-cosine filter: <paramref name="sps"/> samples per symbol (not necessarily an integer), <paramref name="spanSymbols"/> symbols long.</summary>
        public static float[] RootRaisedCosine(double sps, double beta, int spanSymbols)
        {
            var n = (int)Math.Round(spanSymbols * sps) | 1;
            var h = new float[n]; double sum = 0;
            for (var k = 0; k < n; k++)
            {
                var t = (k - (n - 1) / 2.0) / sps;   // in symbol periods
                double v;
                if (Math.Abs(t) < 1e-9) v = 1.0 - beta + 4 * beta / Math.PI;
                else if (Math.Abs(Math.Abs(4 * beta * t) - 1.0) < 1e-9)
                    v = beta / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * beta)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * beta)));
                else
                    v = (Math.Sin(Math.PI * t * (1 - beta)) + 4 * beta * t * Math.Cos(Math.PI * t * (1 + beta))) / (Math.PI * t * (1 - Math.Pow(4 * beta * t, 2)));
                h[k] = (float)v; sum += v;
            }
            for (var k = 0; k < n; k++) h[k] = (float)(h[k] / sum);
            return h;
        }

        /// <summary>Feeds baseband samples (I and Q, any scale); appends the demodulated bits (0/1, one per byte) to <paramref name="bits"/>.</summary>
        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q, List<byte> bits)
        {
            var nt = _taps.Length;
            for (var n = 0; n < i.Length; n++)
            {
                _hi[_hpos] = i[n]; _hq[_hpos] = q[n]; _hpos = (_hpos + 1) % nt;
                double ai = 0, aq = 0; var p = _hpos;
                for (var k = 0; k < nt; k++) { ai += _hi[p] * _taps[k]; aq += _hq[p] * _taps[k]; p++; if (p == nt) p = 0; }
                _mf.Add(((float)ai, (float)aq));
            }
            // symbol strobes while there is enough filtered signal ahead of the interpolator
            while (_pos + 2 < _mfBase + _mf.Count)
            {
                var y = Interp(_pos);
                var m = Interp(_pos - _omega / 2);
                // automatic gain: the timing error is normalised by the signal power
                var mag = Math.Sqrt(y.i * y.i + y.q * y.q);
                _agc += 0.001 * (mag - _agc);
                var s = 1.0 / Math.Max(_agc, 1e-9);
                y = (y.i * s, y.q * s); m = (m.i * s, m.q * s);

                if (_havePrev)
                {
                    // Gardner error: e = Re{ (y[k] - y[k-1]) * conj(mid) }
                    var e = TimingSign * ((y.i - _prev.i) * m.i + (y.q - _prev.q) * m.q);
                    e = Math.Clamp(e, -2, 2);
                    // proportional + integral correction of the symbol period (the integral part follows a sample-clock error)
                    _omega += _loopKi * e; _omega = Math.Clamp(_omega, _sps * 0.97, _sps * 1.03);
                    // differential decision: phase change from the previous symbol
                    var di = y.i * _prev.i + y.q * _prev.q;       // Re{ y * conj(prev) }
                    var dq = y.q * _prev.i - y.i * _prev.q;       // Im{ y * conj(prev) }
                    var delta = Math.Atan2(dq, di);
                    // carrier offset: exp(j*4*delta) should be -1; its mean angle shows the constant rotation added by a frequency error
                    _biasCos += 0.002 * (Math.Cos(4 * delta) - _biasCos); _biasSin += 0.002 * (Math.Sin(4 * delta) - _biasSin);
                    var bias = (Math.Atan2(_biasSin, _biasCos) - (Math.Atan2(_biasSin, _biasCos) > 0 ? Math.PI : -Math.PI)) / 4;
                    FrequencyOffsetHz = bias * SymbolRate / (2 * Math.PI);
                    var d = Wrap(delta - bias);
                    // ideal values: +pi/4 (00), +3pi/4 (01), -pi/4 (10), -3pi/4 (11)   [table 5.1]
                    byte b0, b1;
                    if (d >= 0) { if (d < Math.PI / 2) { b0 = 0; b1 = 0; } else { b0 = 0; b1 = 1; } }
                    else { if (d > -Math.PI / 2) { b0 = 1; b1 = 0; } else { b0 = 1; b1 = 1; } }
                    bits.Add(b0); bits.Add(b1);
                    var ideal = Math.Round((d - Math.PI / 4) / (Math.PI / 2)) * (Math.PI / 2) + Math.PI / 4;
                    PhaseError += 0.002 * (Math.Abs(d - ideal) - PhaseError);
                    // timing loop proportional step (moves the next strobe)
                    _pos += _omega + _loopKp * e;
                    Symbols++;
                }
                else _pos += _omega;
                _prev = y; _havePrev = true;
            }
            // drop filtered samples that can no longer be needed
            var keepFrom = (long)Math.Floor(_pos - 2 * _omega) - 4;
            var drop = (int)Math.Max(0, Math.Min(_mf.Count - 8, keepFrom - _mfBase));
            if (drop > 4096) { _mf.RemoveRange(0, drop); _mfBase += drop; }
        }

        private static double Wrap(double a) { while (a > Math.PI) a -= 2 * Math.PI; while (a < -Math.PI) a += 2 * Math.PI; return a; }

        // cubic (Catmull-Rom) interpolation of the filtered signal at a fractional absolute position
        private (double i, double q) Interp(double pos)
        {
            var i0 = (long)Math.Floor(pos); var mu = pos - i0;
            var idx = (int)(i0 - _mfBase);
            if (idx < 1) idx = 1;
            if (idx + 2 >= _mf.Count) idx = _mf.Count - 3;
            var a = _mf[idx - 1]; var b = _mf[idx]; var c = _mf[idx + 1]; var d = _mf[idx + 2];
            double Cr(double p0, double p1, double p2, double p3, double t) =>
                0.5 * ((2 * p1) + (-p0 + p2) * t + (2 * p0 - 5 * p1 + 4 * p2 - p3) * t * t + (-p0 + 3 * p1 - 3 * p2 + p3) * t * t * t);
            return (Cr(a.i, b.i, c.i, d.i, mu), Cr(a.q, b.q, c.q, d.q, mu));
        }
    }
}
