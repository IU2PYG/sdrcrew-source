using System;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>Small DSP helpers shared by the stream decoders.</summary>
    internal static class ModeDsp
    {
        /// <summary>In-place radix-2 complex FFT (size must be a power of two).</summary>
        public static void Fft(double[] re, double[] im)
        {
            var n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                var bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
            }
            for (var len = 2; len <= n; len <<= 1)
            {
                var ang = -2 * Math.PI / len;
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (var i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (var k = 0; k < len / 2; k++)
                    {
                        var ur = re[i + k]; var ui = im[i + k];
                        var vr = re[i + k + len / 2] * cr - im[i + k + len / 2] * ci;
                        var vi = re[i + k + len / 2] * ci + im[i + k + len / 2] * cr;
                        re[i + k] = ur + vr; im[i + k] = ui + vi;
                        re[i + k + len / 2] = ur - vr; im[i + k + len / 2] = ui - vi;
                        var t = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = t;
                    }
                }
            }
        }

        public static double[] Hann(int n)
        {
            var w = new double[n];
            for (var i = 0; i < n; i++) w[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
            return w;
        }

        public static double Median(double[] a, int from, int to)
        {
            var c = new double[to - from];
            Array.Copy(a, from, c, 0, c.Length);
            Array.Sort(c);
            return c[c.Length / 2];
        }
    }

    /// <summary>Accumulates audio into FFT blocks and keeps a smoothed power spectrum.</summary>
    internal sealed class AudioSpectrum
    {
        private readonly int _n;
        private readonly int _rate;
        private readonly double[] _win, _re, _im;
        private readonly double[] _buf;
        private int _fill;
        private readonly double _smooth;

        public double[] Power { get; }
        public int Blocks { get; private set; }
        public double BinHz => (double)_rate / _n;
        public event Action? BlockDone;

        public AudioSpectrum(int n, int rate, double smooth = 0.6)
        {
            _n = n; _rate = rate; _smooth = smooth;
            _win = ModeDsp.Hann(n); _re = new double[n]; _im = new double[n]; _buf = new double[n];
            Power = new double[n / 2];
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm)
            {
                _buf[_fill++] = s;
                if (_fill < _n) continue;
                _fill = 0;
                for (var i = 0; i < _n; i++) { _re[i] = _buf[i] * _win[i]; _im[i] = 0; }
                ModeDsp.Fft(_re, _im);
                for (var k = 0; k < _n / 2; k++)
                {
                    var p = _re[k] * _re[k] + _im[k] * _im[k];
                    Power[k] = Blocks == 0 ? p : _smooth * Power[k] + (1 - _smooth) * p;
                }
                Blocks++;
                BlockDone?.Invoke();
            }
        }

        public int BinOf(double hz) => (int)Math.Round(hz / BinHz);
    }
}
