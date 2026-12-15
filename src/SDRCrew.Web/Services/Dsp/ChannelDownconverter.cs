using System;

namespace SDRCrew.Web.Services.Dsp
{
    // Picks one narrow channel out of a wideband unsigned 8-bit IQ stream (as rtl_tcp delivers it): mixes the channel to
    // DC, averages and decimates by `boxcar`, then low-pass filters (windowed-sinc FIR) and decimates by `firDecimation`.
    // Used by the AIS and ACARS receivers, which listen to several channels of one dongle at once.
    public sealed class ChannelDownconverter
    {
        private double _stepRe, _stepIm;
        private double _rotRe = 1, _rotIm;
        private readonly int _boxcar;
        private readonly int _firDecimation;
        private readonly double[] _taps;
        private readonly double[] _histRe, _histIm;
        private int _histPos;
        private double _accRe, _accIm;
        private int _accCount;
        private int _sinceOutput;

        public int InputRate { get; }

        /// <summary>Moves the channel centre (frequency of the channel minus the tuned centre) without breaking the phase of the mixer.</summary>
        public void SetOffsetHz(double offsetHz)
        {
            var step = -2 * Math.PI * offsetHz / InputRate;
            _stepRe = Math.Cos(step);
            _stepIm = Math.Sin(step);
        }
        public int OutputRate { get; }

        // offsetHz: channel frequency minus the tuned centre frequency.
        public ChannelDownconverter(int inputRate, double offsetHz, int boxcar, int firDecimation, double cutoffHz, int taps = 63)
        {
            InputRate = inputRate;
            _boxcar = boxcar;
            _firDecimation = firDecimation;
            OutputRate = inputRate / (boxcar * firDecimation);
            var step = -2 * Math.PI * offsetHz / inputRate;
            _stepRe = Math.Cos(step);
            _stepIm = Math.Sin(step);

            var midRate = inputRate / (double)boxcar;
            _taps = new double[taps | 1];
            var m = _taps.Length - 1;
            double sum = 0;
            for (var i = 0; i < _taps.Length; i++)
            {
                var x = i - m / 2.0;
                var sinc = Math.Abs(x) < 1e-9 ? 2 * cutoffHz / midRate : Math.Sin(2 * Math.PI * cutoffHz / midRate * x) / (Math.PI * x);
                var window = 0.54 - 0.46 * Math.Cos(2 * Math.PI * i / m);
                _taps[i] = sinc * window;
                sum += _taps[i];
            }
            for (var i = 0; i < _taps.Length; i++) _taps[i] /= sum;
            _histRe = new double[_taps.Length];
            _histIm = new double[_taps.Length];
        }

        // Processes `frames` IQ pairs from `iq` and appends the output samples (I and Q) to outRe / outIm starting at 0.
        // Returns how many were produced. The output arrays must hold at least frames / (boxcar * firDecimation) + 2.
        public int Process(byte[] iq, int frames, float[] outRe, float[] outIm)
        {
            var produced = 0;
            double rr = _rotRe, ri = _rotIm;
            for (var n = 0; n < frames; n++)
            {
                var si = (iq[2 * n] - 127.5) / 127.5;
                var sq = (iq[2 * n + 1] - 127.5) / 127.5;
                // z = s * rotor
                var zr = si * rr - sq * ri;
                var zi = si * ri + sq * rr;
                var t = rr * _stepRe - ri * _stepIm;
                ri = rr * _stepIm + ri * _stepRe;
                rr = t;

                _accRe += zr; _accIm += zi;
                if (++_accCount < _boxcar) continue;
                var xr = _accRe / _boxcar;
                var xi = _accIm / _boxcar;
                _accRe = 0; _accIm = 0; _accCount = 0;

                _histRe[_histPos] = xr;
                _histIm[_histPos] = xi;
                _histPos = (_histPos + 1) % _taps.Length;
                if (++_sinceOutput < _firDecimation) continue;
                _sinceOutput = 0;

                double yr = 0, yi = 0;
                var idx = _histPos;
                for (var k = _taps.Length - 1; k >= 0; k--)
                {
                    // oldest sample is at _histPos; taps are symmetric so the direction does not matter
                    yr += _taps[k] * _histRe[idx];
                    yi += _taps[k] * _histIm[idx];
                    if (++idx == _taps.Length) idx = 0;
                }
                outRe[produced] = (float)yr;
                outIm[produced] = (float)yi;
                produced++;
            }
            var mag = Math.Sqrt(rr * rr + ri * ri);
            _rotRe = rr / mag; _rotIm = ri / mag;
            return produced;
        }
    }
}
