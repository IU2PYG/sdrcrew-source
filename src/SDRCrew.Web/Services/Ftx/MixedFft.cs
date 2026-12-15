using System;
using System.Numerics;

namespace SDRCrew.Web.Services.Ftx
{
    /// <summary>
    /// Complex FFT of any length whose prime factors are 2, 3 and 5 (decimation in time, one generic butterfly per factor). FT8 needs 3840 points at 12 kHz (2 x 1920 samples per symbol)
    /// and FT4 1152, neither of which is a power of two.
    /// </summary>
    public sealed class MixedFft
    {
        public int N { get; }
        private readonly int[] _factors; private readonly Complex[] _tw;
        private readonly Complex[] _scratch;

        public MixedFft(int n)
        {
            N = n; var f = new System.Collections.Generic.List<int>(); var m = n;
            foreach (var p in new[] { 4, 2, 3, 5 }) while (m % p == 0) { f.Add(p); m /= p; }
            if (m != 1) throw new ArgumentException("length must be of the form 2^a 3^b 5^c");
            _factors = f.ToArray(); _tw = new Complex[n]; _scratch = new Complex[8];
            for (var k = 0; k < n; k++) _tw[k] = Complex.FromPolarCoordinates(1, -2 * Math.PI * k / n);
        }

        /// <summary>Forward transform of <paramref name="input"/> (length N) into <paramref name="output"/> (length N).</summary>
        public void Forward(ReadOnlySpan<Complex> input, Span<Complex> output) => Work(output, 0, input, 0, 1, N, 0);

        private void Work(Span<Complex> fout, int fo, ReadOnlySpan<Complex> fin, int fi, int stride, int n, int fIdx)
        {
            var p = _factors[fIdx]; var m = n / p;
            if (m == 1) { for (var q = 0; q < p; q++) fout[fo + q] = fin[fi + q * stride]; }
            else for (var q = 0; q < p; q++) Work(fout, fo + q * m, fin, fi + q * stride, stride * p, m, fIdx + 1);
            // butterflies: X[u + m r] = sum_q F_q[u] W_n^(q (u + m r))
            Span<Complex> t = stackalloc Complex[p];
            for (var u = 0; u < m; u++)
            {
                for (var q = 0; q < p; q++) t[q] = fout[fo + u + q * m];
                for (var r = 0; r < p; r++)
                {
                    Complex acc = t[0];
                    for (var q = 1; q < p; q++) acc += t[q] * _tw[(int)((long)stride * q * (u + m * r) % N)];
                    fout[fo + u + r * m] = acc;
                }
            }
        }
    }
}
