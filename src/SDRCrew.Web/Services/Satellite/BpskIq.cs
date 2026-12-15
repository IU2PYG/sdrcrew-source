using System;
using System.Collections.Generic;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// BPSK from complex baseband (a recording of an L-band downlink such as GOES HRIT, 927 kbaud at 2 MS/s): the carrier of a suppressed-carrier signal is
    /// the line of the squared signal at twice its frequency, the signal is mixed down and low-passed, a Costas loop removes the rest, and a Gardner
    /// loop with a cubic interpolator recovers the symbol clock even at barely two samples per symbol. Soft symbols come out, the sign is ambiguous.
    /// </summary>
    public static class BpskIq
    {
        public static double FindCarrier(float[] re, float[] im, double fs, int start, int length, double searchHz = 0)
        {
            var m = 1; while (m < length) m <<= 1; if (start + m > re.Length) m >>= 1;
            var xr = new double[m]; var xi = new double[m];
            for (var k = 0; k < m; k++) { var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * k / m); var a = re[start + k]; var b = im[start + k]; xr[k] = (a * a - b * b) * w; xi[k] = 2 * a * b * w; }
            Fft(xr, xi);
            double best = 0; var bk = 0;
            for (var k = 0; k < m; k++) { var p = xr[k] * xr[k] + xi[k] * xi[k]; if (p > best) { best = p; bk = k; } }
            var ks = bk > m / 2 ? bk - m : bk; return ks * fs / m / 2;
        }

        /// <summary>Soft symbols, one per symbol time.</summary>
        /// <summary>Carrier removal and low-pass filter of the whole piece: output k is the filter over the samples up to k.</summary>
        private static void FilterAhead(float[] re, float[] im, double step, double[] h, float[] yr, float[] yi)
        {
            var n = re.Length; var taps = h.Length; var mr = new float[n + taps]; var mi = new float[n + taps]; double ph = 0;
            for (var k = 0; k < n; k++)
            {
                ph += step; if (ph < -Math.PI) ph += 2 * Math.PI;
                var (s, c) = Math.SinCos(ph);
                mr[k + taps - 1] = (float)(re[k] * c - im[k] * s); mi[k + taps - 1] = (float)(re[k] * s + im[k] * c);
            }
            var w = System.Numerics.Vector<float>.Count; var padded = (taps + w - 1) / w * w; var hf = new float[padded];
            for (var t = 0; t < taps; t++) hf[t] = (float)h[t];
            for (var k = 0; k < n; k++)
            {
                var ar = System.Numerics.Vector<float>.Zero; var ai = System.Numerics.Vector<float>.Zero;
                if (k + padded <= mr.Length)
                {
                    for (var t = 0; t < padded; t += w)
                    {
                        var c = new System.Numerics.Vector<float>(hf, t);
                        ar += c * new System.Numerics.Vector<float>(mr, k + t); ai += c * new System.Numerics.Vector<float>(mi, k + t);
                    }
                    yr[k] = System.Numerics.Vector.Dot(ar, System.Numerics.Vector<float>.One); yi[k] = System.Numerics.Vector.Dot(ai, System.Numerics.Vector<float>.One);
                }
                else
                {
                    float sr = 0, si = 0; for (var t = 0; t < taps; t++) { sr += hf[t] * mr[k + t]; si += hf[t] * mi[k + t]; }
                    yr[k] = sr; yi[k] = si;
                }
            }
        }

        public static float[] Demodulate(float[] re, float[] im, double fs, double baud, double carrierHz, double lowpassRatio = 0.55, double kp = 0.02, double ki = 0.0002, double rrcAlpha = 0, double costasAlpha = 0.02, double costasBeta = 0.0002, bool fast = false)
        {
            var n = re.Length; var taps = rrcAlpha > 0 ? 2 * (int)Math.Ceiling(4 * fs / baud) + 1 : 61; var h = new double[taps]; double sum = 0; var fc = lowpassRatio * baud / fs;
            if (rrcAlpha > 0)
                for (var i = 0; i < taps; i++) { h[i] = Rrc((i - (taps - 1) / 2.0) * baud / fs, rrcAlpha); sum += h[i]; }
            else
            for (var i = 0; i < taps; i++) { var x = i - (taps - 1) / 2.0; var s = Math.Abs(x) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x); h[i] = s * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (taps - 1))); sum += h[i]; }
            for (var i = 0; i < taps; i++) h[i] /= sum;
            var yr = new float[n]; var yi = new float[n];
            var hr = new double[taps]; var hi = new double[taps]; var hp = 0; double th = 0, fr = 0; var al = costasAlpha; var be = costasBeta;
            var step = -2 * Math.PI * carrierHz / fs; double ph = 0;
            // the fast way for long recordings: the mix is done first and the filter eight samples at a time (the rounding differs in the last digits)
            if (fast) FilterAhead(re, im, step, h, yr, yi);
            for (var k = 0; k < n; k++)
            {
                if (fast)
                {
                    var (s0, c0) = Math.SinCos(-th); var r0 = yr[k] * c0 - yi[k] * s0; var i0 = yr[k] * s0 + yi[k] * c0;
                    var e0 = Math.Sign(r0) * i0 / (Math.Sqrt(r0 * r0 + i0 * i0) + 1e-12);
                    fr += be * e0; th += fr + al * e0; if (th > Math.PI) th -= 2 * Math.PI; else if (th < -Math.PI) th += 2 * Math.PI;
                    yr[k] = (float)r0; continue;
                }
                ph += step; if (ph < -Math.PI) ph += 2 * Math.PI;
                double c = Math.Cos(ph), s = Math.Sin(ph);
                hr[hp] = re[k] * c - im[k] * s; hi[hp] = re[k] * s + im[k] * c; hp = (hp + 1) % taps;
                double ar = 0, ai = 0; var p = hp;
                for (var t = 0; t < taps; t++) { ar += hr[p] * h[t]; ai += hi[p] * h[t]; if (++p == taps) p = 0; }
                // Costas loop for BPSK
                double cc = Math.Cos(-th), ss = Math.Sin(-th); var vr = ar * cc - ai * ss; var vi = ar * ss + ai * cc;
                var e = Math.Sign(vr) * vi / (Math.Sqrt(vr * vr + vi * vi) + 1e-12);
                fr += be * e; th += fr + al * e; if (th > Math.PI) th -= 2 * Math.PI; else if (th < -Math.PI) th += 2 * Math.PI;
                yr[k] = (float)vr;
            }
            double mean = 0; for (var k = 0; k < n; k++) mean += Math.Abs(yr[k]); mean /= n; for (var k = 0; k < n; k++) yr[k] /= (float)mean;
            // Gardner clock with cubic interpolation
            var per = fs / baud; var o = new List<float>((int)(n / per) + 8);
            double pos = per * 2, frq = 0, prev = 0; var warm = 8;
            float At(double p)
            {
                var k = (int)p; var f = (float)(p - k); float a = yr[k - 1], b = yr[k], c2 = yr[k + 1], d = yr[k + 2];
                return b + 0.5f * f * (c2 - a + f * (2 * a - 5 * b + 4 * c2 - d + f * (3 * (b - c2) + d - a)));
            }
            while (pos + per + 3 < n)
            {
                var s = At(pos); var mid = At(pos - per / 2); var e = Math.Clamp((s - prev) * mid, -1.0, 1.0);
                if (warm > 0) { e = 0; warm--; }
                frq -= ki * e; frq = Math.Clamp(frq, -0.01, 0.01); pos += per * (1 + frq) - kp * e * per; prev = s; o.Add(s);
            }
            return o.ToArray();
        }

        /// <summary>Root-raised-cosine pulse, time in symbols.</summary>
        public static double Rrc(double t, double a)
        {
            if (Math.Abs(t) < 1e-9) return 1 - a + 4 * a / Math.PI;
            if (Math.Abs(Math.Abs(t) - 1 / (4 * a)) < 1e-9) return a / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * a)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * a)));
            return (Math.Sin(Math.PI * t * (1 - a)) + 4 * a * t * Math.Cos(Math.PI * t * (1 + a))) / (Math.PI * t * (1 - 16 * a * a * t * t));
        }

        private static void Fft(double[] re, double[] im)
        {
            var n = re.Length;
            for (int a = 1, j = 0; a < n; a++) { var bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit; if (a < j) { (re[a], re[j]) = (re[j], re[a]); (im[a], im[j]) = (im[j], im[a]); } }
            for (var len = 2; len <= n; len <<= 1)
            {
                var ang = -2 * Math.PI / len; double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (var s = 0; s < n; s += len)
                {
                    double cr = 1, ci = 0;
                    for (var k = 0; k < len / 2; k++)
                    {
                        int a = s + k, b = s + k + len / 2; double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - tr; im[b] = im[a] - ti; re[a] += tr; im[a] += ti;
                        var nr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = nr;
                    }
                }
            }
        }
    }
}
