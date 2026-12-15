using System;
using System.Numerics;

namespace SDRCrew.Web.Services.Jt65
{
    /// <summary>Iterative radix-2 complex FFT for power-of-two lengths (forward transform, in place on a copy).</summary>
    public sealed class Fft2
    {
        private readonly int _n; private readonly int[] _rev; private readonly double[] _cos, _sin;

        public Fft2(int n)
        {
            if ((n & (n - 1)) != 0) throw new ArgumentException("power of two required");
            _n = n; _rev = new int[n]; var bits = 0; while ((1 << bits) < n) bits++;
            for (var i = 0; i < n; i++) { var r = 0; for (var b = 0; b < bits; b++) if ((i >> b & 1) != 0) r |= 1 << (bits - 1 - b); _rev[i] = r; }
            _cos = new double[n / 2]; _sin = new double[n / 2];
            for (var k = 0; k < n / 2; k++) { _cos[k] = Math.Cos(-2 * Math.PI * k / n); _sin[k] = Math.Sin(-2 * Math.PI * k / n); }
        }

        /// <summary>Forward transform of <paramref name="input"/> into <paramref name="output"/> (both length n).</summary>
        public void Forward(Complex[] input, Complex[] output)
        {
            var n = _n;
            for (var i = 0; i < n; i++) output[_rev[i]] = input[i];
            for (var len = 2; len <= n; len <<= 1)
            {
                var half = len >> 1; var step = n / len;
                for (var i = 0; i < n; i += len)
                    for (var j = 0; j < half; j++)
                    {
                        double wr = _cos[j * step], wi = _sin[j * step];
                        var a = output[i + j]; var b = output[i + j + half];
                        double tr = b.Real * wr - b.Imaginary * wi, ti = b.Real * wi + b.Imaginary * wr;
                        output[i + j] = new Complex(a.Real + tr, a.Imaginary + ti);
                        output[i + j + half] = new Complex(a.Real - tr, a.Imaginary - ti);
                    }
            }
        }
    }
}
