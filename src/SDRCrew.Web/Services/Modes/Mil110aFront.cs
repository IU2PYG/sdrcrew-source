using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Front end shared by the single-tone HF modems on an 1800 Hz sub-carrier at 2400 baud: mixes the 8 kHz audio down by 1800 Hz,
    /// low-passes it and resamples it onto a 9600 Hz grid (4 samples per symbol). The complex samples are kept in a growing buffer
    /// whose absolute index never changes, so the receiver can look back and forth freely and drop old samples with <see cref="Trim"/>.
    /// </summary>
    public sealed class Baseband4Sps
    {
        private const int Fs = ModeCatalog.InputRate;
        private const double Fc = 1800.0;
        private static readonly double[] Lpf = DesignLowPass(101, 1800.0 / Fs);
        private readonly Complex[] _fir = new Complex[Lpf.Length];
        private int _firPos;
        private double _mixPhase;
        private readonly List<Complex> _y = new();
        private long _yBase;
        private double _nextPos = 2;
        private readonly List<Complex> _z = new();
        private long _zBase;

        /// <summary>Absolute index of the first sample still held.</summary>
        public long Base => _zBase;
        /// <summary>Absolute index one past the last sample.</summary>
        public long End => _zBase + _z.Count;
        public Complex this[long abs] => _z[(int)(abs - _zBase)];

        private static double[] DesignLowPass(int n, double fc)
        {
            var h = new double[n]; var m = (n - 1) / 2.0; double sum = 0;
            for (var i = 0; i < n; i++)
            {
                var x = i - m;
                var s = Math.Abs(x) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x);
                h[i] = s * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (n - 1)));
                sum += h[i];
            }
            for (var i = 0; i < n; i++) h[i] /= sum;
            return h;
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm)
            {
                _mixPhase += 2 * Math.PI * Fc / Fs; if (_mixPhase > 2 * Math.PI) _mixPhase -= 2 * Math.PI;
                _fir[_firPos] = new Complex(s * Math.Cos(_mixPhase), -s * Math.Sin(_mixPhase));
                _firPos = (_firPos + 1) % Lpf.Length;
                double re = 0, im = 0;
                for (var i = 0; i < Lpf.Length; i++) { var c = _fir[(_firPos + i) % Lpf.Length]; re += c.Real * Lpf[i]; im += c.Imaginary * Lpf[i]; }
                _y.Add(new Complex(re, im));
                Resample();
            }
        }

        private void Resample()
        {
            // Catmull-Rom cubic interpolation of the 8 kHz samples onto a 9600 Hz grid
            while (true)
            {
                var i0 = (long)Math.Floor(_nextPos);
                if (i0 + 2 >= _yBase + _y.Count) return;
                var mu = _nextPos - i0;
                Complex p0 = _y[(int)(i0 - 1 - _yBase)], p1 = _y[(int)(i0 - _yBase)], p2 = _y[(int)(i0 + 1 - _yBase)], p3 = _y[(int)(i0 + 2 - _yBase)];
                var a = -0.5 * p0 + 1.5 * p1 - 1.5 * p2 + 0.5 * p3;
                var b = p0 - 2.5 * p1 + 2 * p2 - 0.5 * p3;
                var c = -0.5 * p0 + 0.5 * p2;
                _z.Add(((a * mu + b) * mu + c) * mu + p1);
                _nextPos += Fs / 9600.0;
                if (_y.Count > 4096 && i0 - _yBase > 2048) { var drop = (int)(i0 - _yBase) - 2; _y.RemoveRange(0, drop); _yBase += drop; }
            }
        }

        /// <summary>Forgets everything before the absolute index <paramref name="keepFrom"/>.</summary>
        public void Trim(long keepFrom)
        {
            var drop = keepFrom - _zBase;
            if (drop > 8192 && drop < _z.Count) { _z.RemoveRange(0, (int)drop); _zBase += drop; }
        }

        /// <summary>Forgets all the samples held (a new search starts from what arrives next).</summary>
        public void Clear() { _zBase += _z.Count; _z.Clear(); }
    }
}
