using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Clean-up of a received SSTV picture (RGB24, row-major). In order:
    /// 1. lines wrecked by a fade or a lost sync (they differ from their neighbours far more than a normal line) are rebuilt from the good lines around them;
    /// 2. isolated bright/dark speckles are replaced by the median of their neighbours;
    /// 3. the picture is split into brightness and colour: colour (where the eye barely sees detail but sees every speck of noise) is smoothed hard,
    ///    brightness only where it is flat, so edges stay;
    /// 4. each colour channel is stretched to the full range (washed-out or tinted picture of a weak or mistuned signal);
    /// 5. a little sharpening, because the line-by-line demodulation smears horizontal edges.
    /// </summary>
    public static class SstvImageEnhancer
    {
        public static byte[] Enhance(byte[] rgb, int w, int h)
        {
            if (rgb.Length < w * h * 3 || w < 8 || h < 8) return rgb;
            var a = RepairRows(RepairRows((byte[])rgb.Clone(), w, h), w, h);   // twice: the first pass uncovers lines that sat next to a bad one
            a = RemoveSpeckles(a, w, h);
            a = Denoise(a, w, h);
            StretchLevels(a, w, h);
            return Sharpen(a, w, h);
        }

        // ---- 1. broken lines ----
        // A line is "broken" when it is far from the per-pixel median of the lines around it (a fade or a lost sync turns a whole line, or a
        // band of lines, to garbage or to a flat white/black streak). Broken lines are replaced by the median of the GOOD lines nearby.
        private static byte[] RepairRows(byte[] p, int w, int h)
        {
            var stride = w * 3;
            const int R = 4;
            var d = new double[h];
            var med = new byte[stride];
            var col = new int[2 * R + 3];
            for (var y = 0; y < h; y++)
            {
                var lo = Math.Max(0, y - R); var hi = Math.Min(h - 1, y + R);
                long sum = 0;
                for (var i = 0; i < stride; i++)
                {
                    var k = 0;
                    for (var yy = lo; yy <= hi; yy++) if (yy != y) col[k++] = p[yy * stride + i];
                    Array.Sort(col, 0, k);
                    sum += Math.Abs(p[y * stride + i] - col[k / 2]);
                }
                d[y] = sum / (double)stride;
            }
            var sorted = new List<double>(d);
            sorted.Sort();
            var typical = sorted[sorted.Count / 2];
            var bad = new bool[h];
            for (var y = 0; y < h; y++) bad[y] = d[y] > typical * 1.45 && d[y] > typical + 8;
            var dst = (byte[])p.Clone();
            for (var y = 0; y < h; y++)
            {
                if (!bad[y]) continue;
                var lo = Math.Max(0, y - R - 1); var hi = Math.Min(h - 1, y + R + 1);
                var good = 0;
                for (var yy = lo; yy <= hi; yy++) if (!bad[yy]) good++;
                if (good < 2) continue;
                for (var i = 0; i < stride; i++)
                {
                    var k = 0;
                    for (var yy = lo; yy <= hi; yy++) if (!bad[yy]) col[k++] = p[yy * stride + i];
                    Array.Sort(col, 0, k);
                    dst[y * stride + i] = (byte)col[k / 2];
                }
            }
            return dst;
        }

        // ---- 2. speckles ----
        private static byte[] RemoveSpeckles(byte[] src, int w, int h)
        {
            var dst = (byte[])src.Clone();
            var v = new int[5];
            for (var y = 1; y < h - 1; y++)
                for (var x = 1; x < w - 1; x++)
                    for (var c = 0; c < 3; c++)
                    {
                        var i = (y * w + x) * 3 + c;
                        v[0] = src[i]; v[1] = src[i - 3]; v[2] = src[i + 3]; v[3] = src[i - w * 3]; v[4] = src[i + w * 3];
                        var med = Median5(v);
                        if (Math.Abs(src[i] - med) > 40) dst[i] = (byte)med;
                    }
            return dst;
        }

        private static int Median5(int[] v)
        {
            for (var i = 1; i < 5; i++) { var k = v[i]; var j = i - 1; while (j >= 0 && v[j] > k) { v[j + 1] = v[j]; j--; } v[j + 1] = k; }
            return v[2];
        }

        // ---- 3. brightness / colour denoise ----
        private static byte[] Denoise(byte[] src, int w, int h)
        {
            var n = w * h;
            var Y = new float[n]; var Cb = new float[n]; var Cr = new float[n];
            for (var i = 0; i < n; i++)
            {
                float r = src[i * 3], g = src[i * 3 + 1], b = src[i * 3 + 2];
                Y[i] = 0.299f * r + 0.587f * g + 0.114f * b;
                Cb[i] = -0.168736f * r - 0.331264f * g + 0.5f * b;
                Cr[i] = 0.5f * r - 0.418688f * g - 0.081312f * b;
            }
            // brightness: 5x5 bilateral, two passes
            var Y2 = Bilateral(Bilateral(Y, null, w, h, 2, 22f), null, w, h, 2, 22f);
            // colour: 11x11 window, neighbours count only if their BRIGHTNESS is close (colour never bleeds across an edge)
            var Cb2 = Bilateral(Cb, Y2, w, h, 5, 20f);
            var Cr2 = Bilateral(Cr, Y2, w, h, 5, 20f);
            var dst = new byte[src.Length];
            for (var i = 0; i < n; i++)
            {
                var y = Y2[i]; var cb = Cb2[i]; var cr = Cr2[i];
                dst[i * 3] = Clamp(y + 1.402f * cr);
                dst[i * 3 + 1] = Clamp(y - 0.344136f * cb - 0.714136f * cr);
                dst[i * 3 + 2] = Clamp(y + 1.772f * cb);
            }
            return dst;
        }

        // value plane `v` smoothed with weights from how close the guide (or v itself) is
        private static float[] Bilateral(float[] v, float[] guide, int w, int h, int r, float sigma)
        {
            guide ??= v;
            var dst = new float[v.Length];
            var lut = new float[512];
            for (var d = 0; d < lut.Length; d++) lut[d] = (float)Math.Exp(-(double)d * d / (2.0 * sigma * sigma));
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var i = y * w + x;
                    float acc = 0, ws = 0;
                    for (var dy = -r; dy <= r; dy++)
                    {
                        var yy = y + dy; if (yy < 0 || yy >= h) continue;
                        for (var dx = -r; dx <= r; dx++)
                        {
                            var xx = x + dx; if (xx < 0 || xx >= w) continue;
                            var j = yy * w + xx;
                            var diff = (int)Math.Abs(guide[j] - guide[i]); if (diff > 511) diff = 511;
                            var wt = lut[diff];
                            acc += v[j] * wt; ws += wt;
                        }
                    }
                    dst[i] = acc / ws;
                }
            return dst;
        }

        private static byte Clamp(float o) => (byte)(o < 0 ? 0 : o > 255 ? 255 : o + 0.5f);

        // ---- 4. levels: per channel, 1% / 99% of the histogram become 0 / 255 (gain capped, so a plain dark picture is not blown up) ----
        private static void StretchLevels(byte[] p, int w, int h)
        {
            var n = w * h;
            for (var c = 0; c < 3; c++)
            {
                var hist = new int[256];
                for (var i = 0; i < n; i++) hist[p[i * 3 + c]]++;
                int lo = 0, hi = 255, acc = 0;
                for (; lo < 255; lo++) { acc += hist[lo]; if (acc > n * 0.01) break; }
                acc = 0;
                for (; hi > 0; hi--) { acc += hist[hi]; if (acc > n * 0.01) break; }
                if (hi - lo < 40) continue;
                var gain = Math.Min(255.0 / (hi - lo), 2.5);
                for (var i = 0; i < n; i++)
                {
                    var o = (p[i * 3 + c] - lo) * gain;
                    p[i * 3 + c] = (byte)(o < 0 ? 0 : o > 255 ? 255 : o);
                }
            }
        }

        // ---- 5. unsharp mask: original + 0.6 * (original - 3x3 average) ----
        private static byte[] Sharpen(byte[] src, int w, int h)
        {
            var dst = (byte[])src.Clone();
            for (var y = 1; y < h - 1; y++)
                for (var x = 1; x < w - 1; x++)
                    for (var c = 0; c < 3; c++)
                    {
                        var i = (y * w + x) * 3 + c;
                        var sum = 0;
                        for (var dy = -1; dy <= 1; dy++)
                            for (var dx = -1; dx <= 1; dx++) sum += src[i + dy * w * 3 + dx * 3];
                        var o = src[i] + 0.6 * (src[i] - sum / 9.0);
                        dst[i] = (byte)(o < 0 ? 0 : o > 255 ? 255 : o);
                    }
            return dst;
        }
    }
}
