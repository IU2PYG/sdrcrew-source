using System;

namespace SDRCrew.Web.Services.Aac
{
    /// <summary>Complex FFT of any size made of the factors 2, 3, 5 (and a plain DFT for other primes): AAC needs 512 (1024-frames) and 480 (960-frames) points.</summary>
    internal sealed class MixedFft
    {
        private readonly int _n; private readonly int[] _factors; private readonly float[] _twRe, _twIm;
        private readonly float[] _tr, _ti;

        public MixedFft(int n)
        {
            _n = n; var f = new System.Collections.Generic.List<int>(); var m = n;
            foreach (var p in new[] { 4, 2, 3, 5 }) while (m % p == 0) { f.Add(p); m /= p; }
            for (var p = 7; m > 1; p += 2) while (m % p == 0) { f.Add(p); m /= p; }
            _factors = f.ToArray(); _twRe = new float[n]; _twIm = new float[n]; _tr = new float[n]; _ti = new float[n];
            for (var i = 0; i < n; i++) { var a = -2 * Math.PI * i / n; _twRe[i] = (float)Math.Cos(a); _twIm[i] = (float)Math.Sin(a); }
        }

        /// <summary>In-place forward FFT (e^{-i...}).</summary>
        public void Transform(float[] re, float[] im)
        {
            Rec(re, im, 0, 1, _n, 0, _tr, _ti);
            Array.Copy(_tr, re, _n); Array.Copy(_ti, im, _n);
        }

        // decimation in time: out[0..n) = DFT of x[off + stride*j], j < n
        private void Rec(float[] xr, float[] xi, int off, int stride, int n, int fi, float[] or_, float[] oi)
        {
            if (n == 1) { or_[0] = xr[off]; oi[0] = xi[off]; return; }
            var p = _factors[fi]; var m = n / p;
            // sub-transforms written into consecutive blocks of the output
            var sr = new float[n]; var si = new float[n];
            for (var q = 0; q < p; q++)
            {
                var br = new float[m]; var bi = new float[m];
                Rec(xr, xi, off + q * stride, stride * p, m, fi + 1, br, bi);
                Array.Copy(br, 0, sr, q * m, m); Array.Copy(bi, 0, si, q * m, m);
            }
            var twStep = _n / n;
            for (var k = 0; k < m; k++)
            {
                for (var r = 0; r < p; r++)
                {
                    var kk = k + r * m; double ar = 0, ai = 0;
                    for (var q = 0; q < p; q++)
                    {
                        var idx = (q * kk) % n; var w = idx * twStep;
                        var wr = _twRe[w]; var wi = _twIm[w];
                        ar += sr[q * m + k] * wr - si[q * m + k] * wi; ai += sr[q * m + k] * wi + si[q * m + k] * wr;
                    }
                    or_[kk] = (float)ar; oi[kk] = (float)ai;
                }
            }
        }
    }

    /// <summary>IMDCT of M coefficients into 2M samples (the AAC definition, scale 2/(2M)), via a DCT-IV computed with an M/2-point complex FFT.</summary>
    internal sealed class Imdct
    {
        public readonly int M; private readonly MixedFft _fft; private readonly float[] _preRe, _preIm, _postRe, _postIm, _re, _im, _u;
        public Imdct(int m)
        {
            M = m; _fft = new MixedFft(m / 2); var h = m / 2;
            _preRe = new float[h]; _preIm = new float[h]; _postRe = new float[h]; _postIm = new float[h]; _re = new float[h]; _im = new float[h]; _u = new float[m];
            for (var n = 0; n < h; n++)
            {
                var a = -Math.PI * (n + 0.25) / m; _preRe[n] = (float)Math.Cos(a); _preIm[n] = (float)Math.Sin(a);
                var b = -Math.PI * n / m; _postRe[n] = (float)Math.Cos(b); _postIm[n] = (float)Math.Sin(b);
            }
        }

        private void DctIv(float[] x)
        {
            var h = M / 2;
            for (var n = 0; n < h; n++)
            {
                float a = x[2 * n], b = x[M - 1 - 2 * n];
                _re[n] = a * _preRe[n] - b * _preIm[n]; _im[n] = a * _preIm[n] + b * _preRe[n];
            }
            _fft.Transform(_re, _im);
            for (var k = 0; k < h; k++)
            {
                var zr = _re[k] * _postRe[k] - _im[k] * _postIm[k]; var zi = _re[k] * _postIm[k] + _im[k] * _postRe[k];
                _u[2 * k] = zr; _u[M - 1 - 2 * k] = -zi;
            }
        }

        /// <summary>coefs: M values; out: 2M values.</summary>
        public void Process(float[] coefs, float[] o)
        {
            DctIv(coefs); var s = 1f / M; var h = M / 2;
            for (var n = 0; n < h; n++) o[n] = _u[n + h] * s;
            for (var n = h; n < 3 * h; n++) o[n] = -_u[3 * h - 1 - n] * s;
            for (var n = 3 * h; n < 2 * M; n++) o[n] = -_u[n - 3 * h] * s;
        }

        /// <summary>The O(M^2) definition, for tests.</summary>
        public static void Naive(float[] coefs, float[] o)
        {
            var m = coefs.Length; var n0 = (m + 1) / 2.0;
            for (var n = 0; n < 2 * m; n++) { double s = 0; for (var k = 0; k < m; k++) s += coefs[k] * Math.Cos(Math.PI / m * (n + n0) * (k + 0.5)); o[n] = (float)(s / m); }
        }
    }

    /// <summary>Windowing and overlap-add of one channel (all four window sequences, sine and KBD shapes, frame length 1024 or 960).</summary>
    internal sealed class AacFilterbank
    {
        private readonly int _n, _ns; private readonly Imdct _long, _short;
        private readonly float[] _overlap, _buf, _tmp, _winOut;
        private static readonly System.Collections.Generic.Dictionary<(int, int), float[]> Cache = new();
        private int _prevShape;

        public AacFilterbank(int frameLength) { _n = frameLength; _ns = frameLength / 8; _long = new Imdct(_n); _short = new Imdct(_ns); _overlap = new float[_n]; _buf = new float[2 * _n]; _tmp = new float[_n]; _winOut = new float[2 * _n]; }

        // rising half of a window with m points: shape 0 = sine, 1 = KBD (alpha 4 for the long, 6 for the short window)
        private static float[] Rise(int m, int shape)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue((m, shape), out var w)) return w;
                w = new float[m];
                if (shape == 0) for (var i = 0; i < m; i++) w[i] = (float)Math.Sin(Math.PI * (i + 0.5) / (2 * m));
                else
                {
                    var alpha = m >= 480 ? 4.0 : 6.0; var k = new double[m + 1]; double sum = 0;
                    for (var i = 0; i <= m; i++) { var r = 2.0 * i / m - 1; k[i] = Bessel0(Math.PI * alpha * Math.Sqrt(1 - r * r)); sum += k[i]; }
                    double acc = 0; for (var i = 0; i < m; i++) { acc += k[i]; w[i] = (float)Math.Sqrt(acc / sum); }
                }
                Cache[(m, shape)] = w; return w;
            }
        }

        private static double Bessel0(double x) { double s = 1, t = 1; for (var k = 1; k < 60; k++) { t *= (x / (2 * k)) * (x / (2 * k)); s += t; if (t < 1e-14 * s) break; } return s; }

        /// <summary>coefs: N coefficients (for the 8 short windows, 8 blocks of N/8 in window order). Writes N output samples.</summary>
        public void Process(int sequence, int shape, float[] coefs, float[] output, int outOff)
        {
            Array.Clear(_buf, 0, _buf.Length);
            var n = _n; var ns = _ns; var prev = _prevShape;
            if (sequence != 2)
            {
                var cb = new float[n]; Array.Copy(coefs, cb, n); _long.Process(cb, _winOut);
                var lw = Rise(n, prev); var rw = Rise(n, shape);
                for (var i = 0; i < n; i++)
                {
                    float wl, wr;
                    // left half
                    if (sequence == 3) { var z = (n - ns) / 2; wl = i < z ? 0 : i < z + ns ? Rise(ns, prev)[i - z] : 1; }
                    else wl = lw[i];
                    // right half
                    if (sequence == 1) { var z = (n - ns) / 2; wr = i < z ? 1 : i < z + ns ? Rise(ns, shape)[ns - 1 - (i - z)] : 0; }
                    else wr = rw[n - 1 - i];
                    _buf[i] = _winOut[i] * wl; _buf[n + i] = _winOut[n + i] * wr;
                }
            }
            else
            {
                var sb = new float[ns]; var so = new float[2 * ns]; var start = (n - ns) / 2;
                for (var w = 0; w < 8; w++)
                {
                    Array.Copy(coefs, w * ns, sb, 0, ns); _short.Process(sb, so);
                    var lw = Rise(ns, w == 0 ? prev : shape); var rw = Rise(ns, shape);
                    for (var i = 0; i < ns; i++) { _buf[start + w * ns + i] += so[i] * lw[i]; _buf[start + w * ns + ns + i] += so[ns + i] * rw[ns - 1 - i]; }
                }
            }
            for (var i = 0; i < n; i++) { output[outOff + i] = _overlap[i] + _buf[i]; _overlap[i] = _buf[n + i]; }
            _prevShape = shape;
        }
    }
}
