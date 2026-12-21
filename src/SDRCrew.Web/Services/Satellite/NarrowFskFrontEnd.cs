using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Front end for FSK/GFSK/GMSK downlinks recorded with a wide bandwidth (288 kS/s): finds the signal on the spectrum, follows its frequency (Doppler and receiver
    /// error), mixes it to zero, filters it to a width that fits the signal and only then takes the FM discriminator, at 48 kS/s. Straight on the wide band the
    /// discriminator is below its threshold on a weak signal and gives noise clicks; with the band cut to the signal the same signal is a few dB above it.
    /// One or more filter widths can run on the same mixed signal.
    /// </summary>
    public sealed class NarrowFskFrontEnd
    {
        public const int OutRate = 48_000;
        private const int Block = 28_800;           // 0.1 s at 288 kS/s: one frequency estimate per block
        private const int FftN = 4096;

        private readonly int _rate, _decim;
        private readonly double[] _cutoffs;
        private readonly double[][] _taps;
        private readonly double[][] _hre, _him; private readonly int[] _hp; private readonly int[] _count;
        private readonly double[] _prevRe, _prevIm;
        private readonly List<float>[] _audio;
        private readonly double[] _re, _im; private int _fill;
        private readonly double[] _win = new double[FftN], _fr = new double[FftN], _fi = new double[FftN], _pow = new double[FftN];
        private double _offset, _phase; private bool _locked;
        /// <summary>Called with a block of discriminator audio (48 kS/s) for filter number <c>index</c>.</summary>
        public Action<int, float[]>? OnAudio;

        public double OffsetHz => _offset;
        public bool Locked => _locked;

        /// <summary>True when the rate can be brought to 48 kS/s by a whole decimation.</summary>
        public static bool Supports(int rate) => rate >= OutRate * 2 && rate % OutRate == 0;

        public NarrowFskFrontEnd(int rate, params double[] cutoffsHz)
        {
            if (!Supports(rate)) throw new ArgumentException("rate must be a multiple of 48000", nameof(rate));
            _rate = rate; _decim = rate / OutRate; _cutoffs = cutoffsHz; var n = cutoffsHz.Length;
            _taps = new double[n][]; _hre = new double[n][]; _him = new double[n][]; _hp = new int[n]; _count = new int[n];
            _prevRe = new double[n]; _prevIm = new double[n]; _audio = new List<float>[n];
            for (var k = 0; k < n; k++)
            {
                var len = ((int)(5.0 * rate / Math.Max(3000.0, 2 * cutoffsHz[k])) | 1); len = Math.Clamp(len, 31, 1201);
                var t = new double[len]; var fc = cutoffsHz[k] / rate; double sum = 0;
                for (var i = 0; i < len; i++)
                {
                    var x = i - (len - 1) / 2.0; var s = Math.Abs(x) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x);
                    var w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (len - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (len - 1));     // Blackman
                    t[i] = s * w; sum += t[i];
                }
                for (var i = 0; i < len; i++) t[i] /= sum;
                _taps[k] = t; _hre[k] = new double[2 * len]; _him[k] = new double[2 * len]; _audio[k] = new List<float>(4096);
            }
            _re = new double[Block]; _im = new double[Block];
            for (var i = 0; i < FftN; i++) _win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / FftN);
        }

        /// <summary>Feeds interleaved unsigned 8-bit I/Q (<paramref name="bytes"/> long).</summary>
        public void Push(byte[] buf, int bytes)
        {
            for (var i = 0; i + 1 < bytes; i += 2)
            {
                _re[_fill] = (buf[i] - 127.5) / 127.5; _im[_fill] = (buf[i + 1] - 127.5) / 127.5;
                if (++_fill == Block) { Process(_fill); _fill = 0; }
            }
        }

        /// <summary>The samples left over at the end of the input.</summary>
        public void Finish()
        {
            if (_fill > FftN) Process(_fill);
            _fill = 0;
            for (var k = 0; k < _audio.Length; k++) EmitAudio(k);
        }

        private void Process(int n)
        {
            var est = Estimate(n);
            var target = est ?? _offset;
            if (est != null) { if (!_locked) { _locked = true; _offset = target; } }
            var from = _offset; var to = _locked ? (Math.Abs(target - _offset) > 20000 ? target : _offset + 0.6 * (target - _offset)) : _offset;
            for (var i = 0; i < n; i++)
            {
                var f = from + (to - from) * i / n;
                _phase -= 2 * Math.PI * f / _rate; if (_phase < -Math.PI) _phase += 2 * Math.PI;
                double c = Math.Cos(_phase), s = Math.Sin(_phase);
                var mr = _re[i] * c - _im[i] * s; var mi = _re[i] * s + _im[i] * c;
                for (var k = 0; k < _taps.Length; k++) Filter(k, mr, mi);
            }
            _offset = to;
        }

        private void Filter(int k, double re, double im)
        {
            var t = _taps[k]; var len = t.Length; var h = _hre[k]; var g = _him[k]; var p = _hp[k];
            h[p] = h[p + len] = re; g[p] = g[p + len] = im; p++; if (p == len) p = 0; _hp[k] = p;
            if (++_count[k] < _decim) return;
            _count[k] = 0;
            double yr = 0, yi = 0;
            for (var i = 0; i < len; i++) { yr += t[i] * h[p + i]; yi += t[i] * g[p + i]; }
            // FM discriminator: the phase step from the previous output sample
            var d = Math.Atan2(yi * _prevRe[k] - yr * _prevIm[k], yr * _prevRe[k] + yi * _prevIm[k]);
            _prevRe[k] = yr; _prevIm[k] = yi;
            _audio[k].Add((float)d);
            if (_audio[k].Count >= 4096) EmitAudio(k);
        }

        private void EmitAudio(int k)
        {
            if (_audio[k].Count == 0) return;
            var a = _audio[k].ToArray(); _audio[k].Clear(); OnAudio?.Invoke(k, a);
        }

        /// <summary>The centre of the strongest signal-wide bump on the spectrum of this block (Hz from the centre), or null when nothing stands out.</summary>
        private double? Estimate(int n)
        {
            Array.Clear(_pow);
            var blocks = 0;
            for (var s = 0; s + FftN <= n; s += FftN)
            {
                for (var i = 0; i < FftN; i++) { _fr[i] = _re[s + i] * _win[i]; _fi[i] = _im[s + i] * _win[i]; }
                SatIqPostDecoder.Fft(_fr, _fi);
                for (var i = 0; i < FftN; i++) _pow[i] += _fr[i] * _fr[i] + _fi[i] * _fi[i];
                blocks++;
            }
            if (blocks == 0) return null;
            var hz = (double)_rate / FftN;
            // power by frequency from low to high
            var p = new double[FftN]; for (var i = 0; i < FftN; i++) p[i] = _pow[(i + FftN / 2) % FftN];
            var half = (int)Math.Round(6500 / hz); var lo = (int)Math.Round(-110000 / hz) + FftN / 2; var hi = (int)Math.Round(110000 / hz) + FftN / 2;
            lo = Math.Max(lo, half); hi = Math.Min(hi, FftN - 1 - half);
            var cum = new double[FftN + 1]; for (var i = 0; i < FftN; i++) cum[i + 1] = cum[i] + p[i];
            double best = -1; var bi = -1; var sm = new double[hi - lo + 1];
            for (var i = lo; i <= hi; i++) { var v = cum[i + half + 1] - cum[i - half]; sm[i - lo] = v; if (v > best) { best = v; bi = i; } }
            if (bi < 0) return null;
            var sorted = (double[])sm.Clone(); Array.Sort(sorted); var median = sorted[sorted.Length / 2] + 1e-12;
            if (best < median * 2.0) return null;                                    // under 3 dB over the noise floor: keep the old estimate
            // centroid of what is above the floor around the peak
            var floor = median / (2 * half + 1) * 1.0; double num = 0, den = 0;
            for (var i = bi - half; i <= bi + half; i++) { var w = Math.Max(0, p[i] - floor); num += w * (i - FftN / 2); den += w; }
            return den > 0 ? num / den * hz : (bi - FftN / 2) * hz;
        }
    }
}
