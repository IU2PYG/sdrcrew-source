using System;
using System.Collections.Generic;
using SDRCrew.Web.Services.Tetra.Native;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Demodulator of the pi/4 differential QPSK of P25 phase 2 voice channels (6000 symbols/s): matched filter, Gardner timing recovery, phase change between
    /// successive symbols. Output in the same "levels" as the 4-level FSK demodulator (+3, +1, -1, -3 for +135, +45, -45, -135 degrees), so the receivers
    /// behind it read dibits the same way. A frequency error adds a constant angle to every step; it is estimated and removed (up to about 700 Hz).
    /// </summary>
    public sealed class HdqpskDemodulator
    {
        private readonly double _fs, _sps, _rate;
        private readonly float[] _taps, _hi, _hq;
        private readonly List<(float i, float q)> _mf = new();
        private int _hpos; private long _mfBase;
        private double _pos, _omega, _agc = 1, _center, _unit = Math.PI / 4; private long _count;
        private (double i, double q) _prev; private bool _havePrev;
        private const double KP = 0.08, KI = 0.0008;

        public HdqpskDemodulator(double sampleRateHz, double symbolRate = 6000, double rolloff = 1.0)
        {
            _fs = sampleRateHz; _rate = symbolRate; _sps = sampleRateHz / symbolRate; _omega = _sps; _pos = 8;
            _taps = TetraDemodulator.RootRaisedCosine(_sps, rolloff, 8);
            _hi = new float[_taps.Length]; _hq = new float[_taps.Length];
        }

        public double FrequencyOffsetHz { get; private set; }

        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q, List<float> symbols)
        {
            var nt = _taps.Length;
            for (var n = 0; n < i.Length; n++)
            {
                _hi[_hpos] = i[n]; _hq[_hpos] = q[n]; _hpos = (_hpos + 1) % nt;
                double ai = 0, aq = 0; var p = _hpos;
                for (var k = 0; k < nt; k++) { ai += _hi[p] * _taps[k]; aq += _hq[p] * _taps[k]; if (++p == nt) p = 0; }
                _mf.Add(((float)ai, (float)aq));
            }
            while (_pos + 2 < _mfBase + _mf.Count)
            {
                var y = Interp(_pos); var m = Interp(_pos - _omega / 2);
                _agc += 0.002 * (Math.Sqrt(y.i * y.i + y.q * y.q) - _agc);
                var s = 1.0 / Math.Max(_agc, 1e-9);
                y = (y.i * s, y.q * s); m = (m.i * s, m.q * s);
                if (_havePrev)
                {
                    var e = Math.Clamp(-((y.i - _prev.i) * m.i + (y.q - _prev.q) * m.q), -2, 2);      // Gardner
                    _omega = Math.Clamp(_omega + KI * e, _sps * 0.97, _sps * 1.03);
                    var delta = Math.Atan2(y.q * _prev.i - y.i * _prev.q, y.i * _prev.i + y.q * _prev.q);
                    // centre (a frequency error turns every step by the same angle) and size of the steps, from the signal itself: the four steps are balanced and
                    // their mean size is 2 units. A recording of FM audio gives the right shape with an unknown size, so the size is not assumed.
                    var g = Math.Max(0.002, 1.0 / (++_count + 4));
                    _center += g * (delta - _center);
                    _unit = Math.Clamp(_unit + g * (Math.Abs(delta - _center) / 2 - _unit), Math.PI / 12, Math.PI / 2.5);
                    FrequencyOffsetHz = _center * _rate / (2 * Math.PI);
                    symbols.Add((float)((delta - _center) / _unit));
                    _pos += _omega + KP * e;
                }
                else _pos += _omega;
                _prev = y; _havePrev = true;
            }
            var keepFrom = (long)Math.Floor(_pos - 2 * _omega) - 4;
            var drop = (int)Math.Max(0, Math.Min(_mf.Count - 8, keepFrom - _mfBase));
            if (drop > 4096) { _mf.RemoveRange(0, drop); _mfBase += drop; }
        }

        private (double i, double q) Interp(double pos)
        {
            var i0 = (long)Math.Floor(pos); var mu = pos - i0; var idx = (int)(i0 - _mfBase);
            if (idx < 1) idx = 1;
            if (idx + 2 >= _mf.Count) idx = _mf.Count - 3;
            var a = _mf[idx - 1]; var b = _mf[idx]; var c = _mf[idx + 1]; var d = _mf[idx + 2];
            double Cr(double p0, double p1, double p2, double p3) => 0.5 * (2 * p1 + (-p0 + p2) * mu + (2 * p0 - 5 * p1 + 4 * p2 - p3) * mu * mu + (-p0 + 3 * p1 - 3 * p2 + p3) * mu * mu * mu);
            return (Cr(a.i, b.i, c.i, d.i), Cr(a.q, b.q, c.q, d.q));
        }
    }
}
