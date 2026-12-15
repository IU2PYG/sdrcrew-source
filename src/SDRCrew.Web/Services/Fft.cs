using System;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Radix-2 in-place FFT. The twiddle factors are computed once per length (a table of cos/sin) and the butterflies work on plain doubles:
    /// several times faster than multiplying <see cref="Complex"/> values with a running rotation, which matters because the spectrum
    /// engine runs a 16,384-point transform 25 times a second.
    /// </summary>
    public static class Fft
    {
        private static readonly ConcurrentDictionary<int, (double[] Cos, double[] Sin, int[] Rev)> Tables = new();

        private static (double[] Cos, double[] Sin, int[] Rev) TableFor(int n) => Tables.GetOrAdd(n, len =>
        {
            var cos = new double[len / 2];
            var sin = new double[len / 2];
            for (var k = 0; k < len / 2; k++)
            {
                var angle = -2 * Math.PI * k / len;
                cos[k] = Math.Cos(angle); sin[k] = Math.Sin(angle);
            }
            var rev = new int[len];
            for (int i = 1, j = 0; i < len; i++)
            {
                var bit = len >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                rev[i] = j;
            }
            return (cos, sin, rev);
        });

        public static void Forward(Complex[] buffer)
        {
            var n = buffer.Length;
            if (n <= 1) return;
            if ((n & (n - 1)) != 0) throw new ArgumentException("FFT length must be a power of two.");
            var (cos, sin, rev) = TableFor(n);

            for (var i = 1; i < n; i++)
            {
                var j = rev[i];
                if (i < j) (buffer[i], buffer[j]) = (buffer[j], buffer[i]);
            }

            // Complex is two doubles (real, imaginary) one after the other: the transform runs on them directly
            var d = MemoryMarshal.Cast<Complex, double>(buffer);
            for (var len = 2; len <= n; len <<= 1)
            {
                var half = len >> 1;
                var stride = n / len;                                  // step in the twiddle table
                for (var start = 0; start < n; start += len)
                {
                    for (int k = 0, t = 0; k < half; k++, t += stride)
                    {
                        var wr = cos[t]; var wi = sin[t];
                        var a = 2 * (start + k); var b = 2 * (start + k + half);
                        var xr = d[b] * wr - d[b + 1] * wi;
                        var xi = d[b] * wi + d[b + 1] * wr;
                        d[b] = d[a] - xr; d[b + 1] = d[a + 1] - xi;
                        d[a] += xr; d[a + 1] += xi;
                    }
                }
            }
        }
    }
}
