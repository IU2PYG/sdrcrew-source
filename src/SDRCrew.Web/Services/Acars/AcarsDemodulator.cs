using System;

namespace SDRCrew.Web.Services.Acars
{
    // ACARS physical layer for one channel: the AM envelope of the channel carries a 2400 baud MSK signal (tones of 1200 Hz
    // and 2400 Hz, i.e. 1800 Hz +- 600 Hz). The envelope arrives at 12 kHz (5 samples per bit). It is mixed down by 1800 Hz and
    // low-pass filtered, so the two tones become -600 Hz and +600 Hz; an FM discriminator averaged over one bit gives the
    // sign of the bit (a phase step of -pi/2 or +pi/2 per bit). Several slicers with different thresholds run in parallel,
    // each with its own clock recovery, and every resulting bit stream is framed in four ways (as is, inverted, and both of
    // those NRZI decoded): which of them is the right one shows in the first block that passes its CRC.
    // Candidate blocks go to `BlockFramed`.
    public sealed class AcarsDemodulator
    {
        private const double CenterHz = 1800;
        private const int Baud = 2400;
        private static readonly double[] ThresholdOffsets = { 0, -0.35, 0.35 };

        private readonly int _fs;
        private readonly int _win;
        private readonly double _stepRe, _stepIm;
        private double _rotRe = 1, _rotIm;
        private readonly double _alpha;
        private double _aRe, _aIm, _bRe, _bIm;      // two cascaded one-pole low-pass filters
        private double _prevRe, _prevIm;
        private readonly double[] _ring;
        private double _ringSum;
        private int _pos;
        private readonly Slicer[] _slicers;

        /// <summary>A block of raw bytes (after SOH, with its BCS) as framed from the bits; not yet checked.</summary>
        public event Action<byte[], int, float[], bool>? BlockFramed;

        public AcarsDemodulator(int sampleRate = 12000)
        {
            _fs = sampleRate;
            _win = Math.Max(2, (int)Math.Round(sampleRate / (double)Baud));
            _ring = new double[_win];
            _stepRe = Math.Cos(-2 * Math.PI * CenterHz / sampleRate);
            _stepIm = Math.Sin(-2 * Math.PI * CenterHz / sampleRate);
            _alpha = 1 - Math.Exp(-2 * Math.PI * 1400 / sampleRate);
            _slicers = new Slicer[ThresholdOffsets.Length];
            for (var i = 0; i < _slicers.Length; i++) _slicers[i] = new Slicer(ThresholdOffsets[i], sampleRate, (b, n, soft, integrating) => BlockFramed?.Invoke(b, n, soft, integrating));
        }

        private double _dc;
        private float[] _env = new float[0];

        /// <summary>AM-detects a channel given as complex baseband (12 kHz) and demodulates it.</summary>
        public void ProcessBaseband(float[] re, float[] im, int count)
        {
            if (_env.Length < count) _env = new float[count];
            for (var i = 0; i < count; i++)
            {
                var m = Math.Sqrt(re[i] * re[i] + im[i] * im[i]);
                _dc += (m - _dc) * 0.05;               // the carrier is a large DC term: remove it within a couple of ms
                _env[i] = (float)(m - _dc);
            }
            Process(_env, count);
        }

        public void Process(float[] audio, int count)
        {
            for (var n = 0; n < count; n++)
            {
                var x = audio[n];
                var zr = x * _rotRe;
                var zi = x * _rotIm;
                var t = _rotRe * _stepRe - _rotIm * _stepIm;
                _rotIm = _rotRe * _stepIm + _rotIm * _stepRe;
                _rotRe = t;

                _aRe += _alpha * (zr - _aRe); _aIm += _alpha * (zi - _aIm);
                _bRe += _alpha * (_aRe - _bRe); _bIm += _alpha * (_aIm - _bIm);

                // phase step between consecutive samples, summed over one bit period
                var d = Math.Atan2(_bIm * _prevRe - _bRe * _prevIm, _bRe * _prevRe + _bIm * _prevIm);
                _prevRe = _bRe; _prevIm = _bIm;
                _ringSum += d - _ring[_pos]; _ring[_pos] = d;
                _pos = (_pos + 1) % _win;

                // The audio tones sit symmetrically around the 1800 Hz we mixed with (the envelope does not depend on the radio
                // channel's own frequency error), so the decision level is simply zero: a tracked mean would follow the long
                // runs of one tone in the pre-key and mislead the slicer.
                foreach (var s in _slicers) s.Feed(_ringSum > s.Offset * Math.PI / 2, (float)Math.Abs(_ringSum - s.Offset * Math.PI / 2));
            }
            if ((_n++ & 0xFFF) == 0) { var m = Math.Sqrt(_rotRe * _rotRe + _rotIm * _rotIm); _rotRe /= m; _rotIm /= m; }
        }

        private int _n;

        // ---------------------------------------------------------------------------------------------------------
        private sealed class Slicer
        {
            private readonly int _pllStep;
            private int _pll;
            private bool _prevData, _prevRaw;
            private readonly AcarsFramer[] _framers = new AcarsFramer[6];
            private bool _acc;

            public double Offset { get; }

            public Slicer(double offset, int fs, Action<byte[], int, float[], bool> emit)
            {
                Offset = offset;
                _pllStep = unchecked((int)Math.Round(4294967296.0 * Baud / fs));
                for (var i = 0; i < _framers.Length; i++)
                {
                    var integrating = i >= 4;
                    _framers[i] = new AcarsFramer((b, n, soft) => emit(b, n, soft, integrating));
                }
            }

            public void Feed(bool data, float softValue = 1f)
            {
                var previous = _pll;
                _pll = unchecked(_pll + _pllStep);
                if (_pll < 0 && previous > 0) Bit(data, softValue);
                if (data != _prevData) _pll = (int)(_pll * 0.7);
                _prevData = data;
            }

            private void Bit(bool raw, float soft)
            {
                var nrzi = raw == _prevRaw;
                _prevRaw = raw;
                _framers[0].Feed(raw, soft);
                _framers[1].Feed(!raw, soft);
                _framers[2].Feed(nrzi, soft);
                _framers[3].Feed(!nrzi, soft);
                // MSK sends the tone as the XNOR of a bit with the one before it (the frequency steps follow the change of
                // the bits), so the bits are the running XNOR of the tones. This is what real ACARS signals use (found by
                // decoding recorded transmissions); the framers above are kept for transmitters that code the bits directly.
                _acc ^= !raw;
                _framers[4].Feed(!_acc, soft);
                _framers[5].Feed(_acc, soft);
            }
        }
    }
}
