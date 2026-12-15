using System;
using System.Numerics;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>Complex FFT of any size made of small prime factors (the DRM sizes 112, 176, 224, 256, 288, 352, 512, 576 and so on): decimation in time with a direct DFT for each prime radix.</summary>
    internal sealed class DrmFft
    {
        public int Size { get; }
        private readonly int[] _factors; private readonly Complex[] _tw; private readonly Complex[] _a, _b;

        public DrmFft(int size)
        {
            Size = size; var n = size; var f = new System.Collections.Generic.List<int>();
            foreach (var p in new[] { 4, 2, 3, 5, 7, 11, 13 }) while (n % p == 0) { f.Add(p); n /= p; }
            for (var p = 17; n > 1; p++) while (n % p == 0) { f.Add(p); n /= p; }
            _factors = f.ToArray(); _tw = new Complex[size]; for (var i = 0; i < size; i++) _tw[i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * i / size);
            _a = new Complex[size]; _b = new Complex[size];
        }

        /// <summary>Forward transform (e^{-j...}) of <paramref name="input"/> (Size samples starting at <paramref name="offset"/>) into <paramref name="output"/>.</summary>
        public void Forward(Complex[] input, int offset, Complex[] output)
        {
            Array.Copy(input, offset, _a, 0, Size);
            Rec(_a, 0, 1, Size, output, 0, 0);
        }

        // out[o .. o+n) = DFT of in[i0], in[i0+stride], ... (n samples); fac = index of the next radix
        private void Rec(Complex[] inp, int i0, int stride, int n, Complex[] outp, int o, int fac)
        {
            if (n == 1) { outp[o] = inp[i0]; return; }
            var r = _factors[fac]; var m = n / r;
            for (var q = 0; q < r; q++) Rec(inp, i0 + q * stride, stride * r, m, outp, o + q * m, fac + 1);
            var twStep = Size / n;
            if (r == 2)
            {
                for (var k = 0; k < m; k++) { var t = outp[o + m + k] * _tw[k * twStep]; var u = outp[o + k]; outp[o + k] = u + t; outp[o + m + k] = u - t; }
                return;
            }
            var tmp = new Complex[r];
            for (var k = 0; k < m; k++)
            {
                for (var q = 0; q < r; q++) tmp[q] = outp[o + q * m + k] * _tw[(q * k * twStep) % Size];
                for (var s = 0; s < r; s++)
                {
                    Complex sum = tmp[0];
                    for (var q = 1; q < r; q++) sum += tmp[q] * _tw[(q * s * (Size / r)) % Size];
                    outp[o + s * m + k] = sum;
                }
            }
        }
    }
}
