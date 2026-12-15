using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Bit slicer for two-tone FSK on audio (8 kHz) at any baud rate: the audio is mixed down by the centre frequency, low-passed, run through a frequency discriminator and integrated over
    /// one bit; eight bit-timing phases run side by side, so no clock recovery is needed. A bit is 1 when the frequency is ABOVE the centre. Used by the EAS SAME, FMS, CLIP and
    /// UFSK 1200 decoders.
    /// </summary>
    public sealed class AfskSlicer
    {
        public const int Phases = 8;
        private const double Fs = ModeCatalog.InputRate;
        private readonly double _baud, _fc, _bitSamples;
        private readonly double[] _lpf; private readonly int _taps;
        private readonly Complex[] _fir; private int _firPos; private double _mixPhase;
        private Complex _prev; private bool _hasPrev;
        private readonly List<double> _prefix = new() { 0 }; private long _prefixBase;
        private double _mean;
        private readonly double[] _nextEnd = new double[Phases];

        /// <summary>Raised for every bit: phase (0..7), bit value (1 = above the centre), sample count at the end of the bit.</summary>
        public Action<int, byte, long>? OnBit;
        public long Samples { get; private set; }

        public AfskSlicer(double centreHz, double baud, double lowPassHz)
        {
            _fc = centreHz; _baud = baud; _bitSamples = Fs / baud;
            _taps = 41; _lpf = new double[_taps]; double s = 0;
            for (var i = 0; i < _taps; i++)
            {
                var m = i - (_taps - 1) / 2.0; var sinc = Math.Abs(m) < 1e-9 ? 2 * lowPassHz / Fs : Math.Sin(2 * Math.PI * lowPassHz / Fs * m) / (Math.PI * m);
                _lpf[i] = sinc * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (_taps - 1))); s += _lpf[i];
            }
            for (var i = 0; i < _taps; i++) _lpf[i] /= s;
            _fir = new Complex[_taps];
            for (var p = 0; p < Phases; p++) _nextEnd[p] = (p / (double)Phases + 1) * _bitSamples;
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var smp in pcm)
            {
                _mixPhase += 2 * Math.PI * _fc / Fs; if (_mixPhase > 2 * Math.PI) _mixPhase -= 2 * Math.PI;
                _fir[_firPos] = smp * Complex.FromPolarCoordinates(1, -_mixPhase);
                _firPos = (_firPos + 1) % _taps;
                Complex a = 0; for (var k = 0; k < _taps; k++) a += _fir[(_firPos + k) % _taps] * _lpf[k];
                double d = 0;
                if (_hasPrev) { var q = a * Complex.Conjugate(_prev); d = Math.Atan2(q.Imaginary, q.Real); }
                _prev = a; _hasPrev = true;
                _prefix.Add(_prefix[^1] + d); Samples++;
                _mean += (d - _mean) * 0.0003;
                for (var p = 0; p < Phases; p++)
                    while (_nextEnd[p] <= Samples - 1)
                    {
                        var end = _nextEnd[p]; var start = end - _bitSamples;
                        var sum = Integral(end) - Integral(start) - _mean * _bitSamples;
                        OnBit?.Invoke(p, sum > 0 ? (byte)1 : (byte)0, Samples);
                        _nextEnd[p] += _bitSamples;
                    }
                if (_prefix.Count > 64000) { _prefix.RemoveRange(0, 32000); _prefixBase += 32000; }
            }
        }

        private double Integral(double t)
        {
            var i = (long)Math.Floor(t); var f = t - i;
            var idx = (int)(i - _prefixBase);
            if (idx < 0) return 0;
            if (idx + 1 >= _prefix.Count) return _prefix[^1];
            return _prefix[idx] + f * (_prefix[idx + 1] - _prefix[idx]);
        }
    }
}
