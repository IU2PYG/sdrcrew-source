using System;

namespace SDRCrew.Web.Services.Dsp
{
    /// <summary>
    /// Low-pass FIR (windowed sinc) in front of a sample-rate reduction. Taking audio from a sound card at 44.1 or 48 kHz down to the 12 kHz of the FT8/FT4/JT65 decoders without it folds everything
    /// above 6 kHz (hiss, mains whine, the receiver's own noise) onto the 0-6 kHz band, which raises the noise floor under the signals by several dB and costs the weak calls.
    /// </summary>
    public sealed class AntiAliasFilter
    {
        private readonly double[] _taps;
        private readonly double[] _hist;
        private int _pos;

        public AntiAliasFilter(int sampleRateHz, double cutoffHz, int taps = 129)
        {
            if ((taps & 1) == 0) taps++;
            _taps = new double[taps]; _hist = new double[taps];
            var fc = cutoffHz / sampleRateHz; double sum = 0;
            for (var i = 0; i < taps; i++)
            {
                var x = i - (taps - 1) / 2.0;
                var s = Math.Abs(x) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x);
                var w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (taps - 1));   // Blackman: stopband below -70 dB
                _taps[i] = s * w; sum += _taps[i];
            }
            for (var i = 0; i < taps; i++) _taps[i] /= sum;
        }

        public double Process(double x)
        {
            _hist[_pos] = x;
            double acc = 0; var idx = _pos;
            for (var k = 0; k < _taps.Length; k++) { acc += _taps[k] * _hist[idx]; if (--idx < 0) idx = _hist.Length - 1; }
            if (++_pos == _hist.Length) _pos = 0;
            return acc;
        }
    }
}
