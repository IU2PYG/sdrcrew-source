using System;

namespace SDRCrew.Web.Services.DigitalVoice
{
    /// <summary>
    /// Plain narrow FM listening of the 48 kHz baseband channel: what a conventional FM receiver (the Panadapter in NFM) would play on this frequency. For a digital repeater it is the
    /// buzzing of the 4FSK or the silence between transmissions, which is exactly what tells by ear whether a digital signal is there. 8 kHz mono, no squelch.
    /// </summary>
    public sealed class FmMonitor
    {
        private const int Decimation = 6, Taps = 63;
        private readonly float[] _taps = new float[Taps];
        private readonly float[] _hist = new float[Taps];
        private int _pos, _phase;
        private float _pr = 1, _pi;

        public FmMonitor()
        {
            double cut = 3_400.0 / 48_000, sum = 0;
            for (var i = 0; i < Taps; i++)
            {
                var x = i - (Taps - 1) / 2.0;
                var s = Math.Abs(x) < 1e-9 ? 2 * cut : Math.Sin(2 * Math.PI * cut * x) / (Math.PI * x);
                var w = 0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (Taps - 1));
                _taps[i] = (float)(s * w); sum += _taps[i];
            }
            for (var i = 0; i < Taps; i++) _taps[i] = (float)(_taps[i] / sum);
        }

        /// <summary>Demodulates a block of baseband I/Q at 48 kHz; returns the audio at 8 kHz.</summary>
        public short[] Process(ReadOnlySpan<float> re, ReadOnlySpan<float> im)
        {
            var o = new short[re.Length / Decimation + 1]; var count = 0;
            for (var n = 0; n < re.Length; n++)
            {
                // phase step between two samples = the instantaneous frequency (deviation 2.5 kHz at 48 kHz = 0.33 rad)
                var d = (float)Math.Atan2(im[n] * _pr - re[n] * _pi, re[n] * _pr + im[n] * _pi);
                _pr = re[n]; _pi = im[n];
                _hist[_pos] = Math.Clamp(d / 0.7f, -1f, 1f);
                _pos = (_pos + 1) % Taps;
                if (++_phase < Decimation) continue;
                _phase = 0;
                float acc = 0; var idx = _pos;
                for (var k = 0; k < Taps; k++) { acc += _taps[k] * _hist[idx]; if (++idx == Taps) idx = 0; }
                o[count++] = (short)(Math.Clamp(acc, -1f, 1f) * 24000);
            }
            if (count == o.Length) return o;
            Array.Resize(ref o, count); return o;
        }
    }
}
