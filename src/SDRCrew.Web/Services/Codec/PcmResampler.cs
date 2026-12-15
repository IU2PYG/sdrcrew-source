using System;

namespace SDRCrew.Web.Services.Codec
{
    /// <summary>Streaming windowed-sinc sample rate converter for float PCM (one instance per channel).</summary>
    public sealed class PcmResampler
    {
        private readonly double _ratio; private readonly int _half; private readonly double _cut;
        private float[] _hist; private int _histLen; private double _pos;   // _pos: position of the next output sample in input samples, relative to _hist[0]

        public PcmResampler(int inRate, int outRate, int taps = 16)
        {
            _ratio = (double)inRate / outRate; _half = taps; _cut = Math.Min(1.0, (double)outRate / inRate) * 0.97;
            _hist = new float[0]; _histLen = 0; _pos = 0;
        }

        /// <summary>Resamples a block; the returned array is exactly the output produced so far for this block.</summary>
        public float[] Process(float[] input)
        {
            var all = new float[_histLen + input.Length]; Array.Copy(_hist, all, _histLen); Array.Copy(input, 0, all, _histLen, input.Length);
            var outList = new System.Collections.Generic.List<float>((int)(input.Length / _ratio) + 4);
            // an output sample at position p needs inputs p-_half+1 .. p+_half
            while (_pos + _half < all.Length)
            {
                var c = (int)Math.Floor(_pos); var frac = _pos - c; double acc = 0;
                for (var k = -_half + 1; k <= _half; k++)
                {
                    var idx = c + k; if (idx < 0) continue;
                    var x = k - frac; var sinc = Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * x * _cut) / (Math.PI * x * _cut);
                    var w = 0.5 + 0.5 * Math.Cos(Math.PI * x / _half);     // Hann window over +-_half
                    acc += all[idx] * sinc * w * _cut;
                }
                outList.Add((float)acc); _pos += _ratio;
            }
            // keep what later outputs still need
            var keepFrom = Math.Max(0, (int)Math.Floor(_pos) - _half + 1);
            _histLen = all.Length - keepFrom; if (_histLen < 0) _histLen = 0;
            _hist = new float[_histLen]; Array.Copy(all, keepFrom, _hist, 0, _histLen); _pos -= keepFrom;
            return outList.ToArray();
        }
    }
}
