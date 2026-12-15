using System;

namespace SDRCrew.Web.Services.Soapy
{
    /// <summary>
    /// Changes the sample rate of a complex float stream (interleaved I,Q) by any ratio: a windowed-sinc kernel evaluated on a
    /// table of fractional positions. The modules of this app expect the rate they asked for (2.048 MS/s and the like) while
    /// a receiver may only offer a few fixed ones (an Airspy R2: 2.5 or 10 MS/s).
    /// </summary>
    internal sealed class IqResampler
    {
        private const int Phases = 512;
        private readonly double _step;
        private readonly int _taps;
        private readonly float[] _table;       // [Phases + 1][taps]
        private float[] _work;                 // interleaved: history, then the new samples
        private int _workCount;                // complex samples in _work
        private double _pos;                   // position of the next output, in complex samples from the start of _work

        public double InputRate { get; }
        public double OutputRate { get; }

        public IqResampler(double inputRate, double outputRate)
        {
            InputRate = inputRate; OutputRate = outputRate;
            _step = inputRate / outputRate;
            var wide = Math.Max(1.0, _step);
            _taps = Math.Min(160, ((int)Math.Ceiling(8 * wide) + 1) & ~1);
            if (_taps < 16) _taps = 16;
            var fc = 0.46 * Math.Min(1.0, 1.0 / _step);          // cut-off in cycles per input sample
            _table = new float[(Phases + 1) * _taps];
            for (var p = 0; p <= Phases; p++)
            {
                var frac = p / (double)Phases;
                double sum = 0;
                var row = new double[_taps];
                for (var j = 0; j < _taps; j++)
                {
                    var x = (j - _taps / 2 + 1) - frac;           // distance from the output position, in input samples
                    var arg = 2 * fc * x;
                    var sinc = Math.Abs(arg) < 1e-9 ? 1.0 : Math.Sin(Math.PI * arg) / (Math.PI * arg);
                    var w = x / (_taps / 2.0);                    // Blackman window over the kernel
                    var win = Math.Abs(w) >= 1 ? 0 : 0.42 + 0.5 * Math.Cos(Math.PI * w) + 0.08 * Math.Cos(2 * Math.PI * w);
                    row[j] = sinc * win; sum += row[j];
                }
                for (var j = 0; j < _taps; j++) _table[p * _taps + j] = (float)(row[j] / sum);
            }
            _work = new float[2 * (_taps + 4096)];
            _workCount = _taps;                                   // leading zeros: the first output sits on the first real sample
            _pos = _taps / 2;
        }

        /// <summary>Resamples <paramref name="count"/> complex samples. <paramref name="output"/> must hold at least count / ratio + 4 complex samples. Returns how many were produced.</summary>
        public int Process(float[] input, int count, float[] output)
        {
            var need = 2 * (_workCount + count);
            if (_work.Length < need) Array.Resize(ref _work, Math.Max(need, _work.Length * 2));
            Buffer.BlockCopy(input, 0, _work, 2 * _workCount * sizeof(float), 2 * count * sizeof(float));
            _workCount += count;

            var produced = 0;
            var half = _taps / 2 - 1;
            while (true)
            {
                var i0 = (int)Math.Floor(_pos);
                var ph = (int)Math.Round((_pos - i0) * Phases);
                if (ph == Phases) { ph = 0; i0++; }
                var first = i0 - half;
                if (first + _taps > _workCount) break;
                float re = 0, im = 0;
                var t = ph * _taps; var w = 2 * first;
                for (var j = 0; j < _taps; j++, w += 2)
                {
                    var c = _table[t + j];
                    re += c * _work[w]; im += c * _work[w + 1];
                }
                output[2 * produced] = re; output[2 * produced + 1] = im;
                produced++;
                _pos += _step;
            }

            // forget what no later output can use
            var keep = (int)Math.Floor(_pos) - half;
            if (keep > 0)
            {
                Buffer.BlockCopy(_work, 2 * keep * sizeof(float), _work, 0, 2 * (_workCount - keep) * sizeof(float));
                _workCount -= keep; _pos -= keep;
            }
            return produced;
        }

        public int MaxOutput(int inputCount) => (int)(inputCount / _step) + 4;
    }
}
