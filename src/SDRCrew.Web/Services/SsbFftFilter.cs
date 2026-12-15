using System;
using System.Numerics;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Single-sideband selection in the frequency domain, on the complex baseband (the carrier at 0 Hz): blocks of 1024 new samples are zero-padded to a
    /// 2048-point FFT, the band-pass response (a Blackman-windowed sinc between the low cut and the bandwidth) is applied to the wanted half of the spectrum,
    /// the whole opposite half is set to zero, and the blocks are rejoined by overlap-add. The opposite sideband is cut at the carrier itself instead of by a
    /// filter slope, which is how SDRangel's SSB demodulator works; the real part of the result is the audio.
    /// It replaces the cascade of 2-pole filters, which left a tone 300 Hz on the wrong side of the carrier only 17 dB down (46 dB at 1 kHz, 66 dB at 2 kHz).
    /// Latency: one block (1024 samples, 32 ms at 32 kS/s) plus the filter's own delay.
    /// </summary>
    internal sealed class SsbFftFilter
    {
        private const int N = 2048, H = 1024;
        private readonly Complex[] _resp = new Complex[N];
        private readonly Complex[] _data = new Complex[N];
        private readonly Complex[] _overlap = new Complex[H];
        private readonly double[] _out = new double[H];
        private int _in, _outPos = H;
        private bool _usb = true;
        private double _low = -1, _high = -1, _fs = -1;

        public void Reset()
        {
            Array.Clear(_data); Array.Clear(_overlap); Array.Clear(_out);
            _in = 0; _outPos = H;
        }

        /// <summary>The wanted band, in Hz above the carrier (USB) or below it (LSB). Cheap to call on every sample: the response is rebuilt only when something changed.</summary>
        public void Configure(bool usb, double lowHz, double highHz, double sampleRate)
        {
            if (usb == _usb && lowHz == _low && highHz == _high && sampleRate == _fs) return;
            if (usb != _usb) Reset();
            _usb = usb; _low = lowHz; _high = highHz; _fs = sampleRate;
            Design();
        }

        private void Design()
        {
            Array.Clear(_resp);
            static double Sinc(double fc, int i) { var t = i - H / 2; return t == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * t) / (Math.PI * t); }
            var high = Math.Clamp(_high / _fs, 0.001, 0.49);
            var low = Math.Clamp(_low / _fs, 0, high * 0.95);
            for (var i = 0; i < H; i++)
            {
                var w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (H - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (H - 1));   // Blackman
                _resp[i] = (Sinc(high, i) - (low > 0 ? Sinc(low, i) : 0)) * w;
            }
            Fft.Forward(_resp);
            var peak = 0.0;
            for (var k = 0; k < H; k++) peak = Math.Max(peak, _resp[k].Magnitude);
            if (peak > 0) for (var k = 0; k < N; k++) _resp[k] /= peak;
        }

        /// <summary>One complex baseband sample in, one audio sample out (delayed by about 50 ms).</summary>
        public double Process(double i, double q)
        {
            var y = _outPos < H ? _out[_outPos++] : 0;
            _data[_in++] = new Complex(i, q);
            if (_in == H) { RunBlock(); _in = 0; _outPos = 0; }
            return y;
        }

        private void RunBlock()
        {
            for (var k = H; k < N; k++) _data[k] = Complex.Zero;
            Fft.Forward(_data);
            _data[0] = Complex.Zero; _data[H] = Complex.Zero;
            if (_usb)
                for (var k = 1; k < H; k++) { _data[k] *= _resp[k]; _data[N - k] = Complex.Zero; }
            else
                for (var k = 1; k < H; k++) { _data[N - k] *= Complex.Conjugate(_resp[k]); _data[k] = Complex.Zero; }
            // inverse FFT through the forward one (conjugate, transform, conjugate, scale)
            for (var k = 0; k < N; k++) _data[k] = Complex.Conjugate(_data[k]);
            Fft.Forward(_data);
            for (var k = 0; k < H; k++)
            {
                _out[k] = (_overlap[k] + Complex.Conjugate(_data[k]) / N).Real;
                _overlap[k] = Complex.Conjugate(_data[k + H]) / N;
            }
            Array.Clear(_data);
        }
    }
}
