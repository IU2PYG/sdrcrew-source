using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Front end shared by the 1200 bit/s FFSK signalling decoders (MPT 1327, MDC-1200): the audio (8 kHz) is mixed down by 1500 Hz, low-passed,
    /// run through a frequency discriminator and integrated over one bit (6.67 samples). Eight bit-timing phases run in parallel, so no clock
    /// recovery is needed: every phase gives a bit stream (a bit is 1 when the frequency is above 1500 Hz, i.e. the 1800 Hz tone) and the
    /// receiver keeps whichever phase gives valid frames.
    /// </summary>
    public sealed class Ffsk1200Slicer
    {
        public const int Phases = 8;
        private const double Fs = ModeCatalog.InputRate, Baud = 1200, Fc = 1500;
        private const int Taps = 41;
        private static readonly double[] Lpf = BuildLpf();
        private static double[] BuildLpf()
        {
            var h = new double[Taps]; double s = 0;
            for (var i = 0; i < Taps; i++)
            {
                var m = i - (Taps - 1) / 2.0; var sinc = Math.Abs(m) < 1e-9 ? 2 * 1000 / Fs : Math.Sin(2 * Math.PI * 1000 / Fs * m) / (Math.PI * m);
                h[i] = sinc * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (Taps - 1))); s += h[i];
            }
            for (var i = 0; i < Taps; i++) h[i] /= s;
            return h;
        }

        /// <summary>Raised for every bit: phase (0..7), bit value, sample count at the end of the bit.</summary>
        public Action<int, byte, long>? OnBit;
        /// <summary>Samples fed so far.</summary>
        public long Samples { get; private set; }

        private readonly Complex[] _fir = new Complex[Taps]; private int _firPos; private double _mixPhase;
        private Complex _prev; private bool _hasPrev;
        private readonly List<double> _prefix = new() { 0 }; private long _prefixBase;
        private double _mean;
        private readonly double[] _nextEnd = new double[Phases];

        public Ffsk1200Slicer() { for (var p = 0; p < Phases; p++) _nextEnd[p] = (p / (double)Phases + 1) * Fs / Baud; }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm)
            {
                _mixPhase += 2 * Math.PI * Fc / Fs; if (_mixPhase > 2 * Math.PI) _mixPhase -= 2 * Math.PI;
                _fir[_firPos] = s * Complex.FromPolarCoordinates(1, -_mixPhase);
                _firPos = (_firPos + 1) % Taps;
                Complex a = 0; for (var k = 0; k < Taps; k++) a += _fir[(_firPos + k) % Taps] * Lpf[k];
                double d = 0;
                if (_hasPrev) { var q = a * Complex.Conjugate(_prev); d = Math.Atan2(q.Imaginary, q.Real); }
                _prev = a; _hasPrev = true;
                _prefix.Add(_prefix[^1] + d); Samples++;
                _mean += (d - _mean) * 0.0005;
                for (var p = 0; p < Phases; p++)
                    while (_nextEnd[p] <= Samples - 1)
                    {
                        var end = _nextEnd[p]; var start = end - Fs / Baud;
                        var sum = Integral(end) - Integral(start) - _mean * (Fs / Baud);
                        OnBit?.Invoke(p, sum > 0 ? (byte)1 : (byte)0, Samples);
                        _nextEnd[p] += Fs / Baud;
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
