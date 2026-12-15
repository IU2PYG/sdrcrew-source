using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>What a waterfall picture of the signal database shows, as numbers that do not depend on its size or on the frequency span.</summary>
    /// <param name="Lines">How many separate spectral lines stand out (0..8).</param>
    /// <param name="TimeVariation">Variation of the row energy over time (std / mean): high for keyed or bursty signals, low for steady ones.</param>
    /// <param name="Fill">Share of the width occupied (columns above a third of the strongest one).</param>
    public sealed record SpectrumProfile(int Lines, double TimeVariation, double Fill);

    /// <summary>
    /// Reads the waterfall picture of a signal (8-bit RGB PNG with a blue-to-red colour scale, no axes) and reduces it to a <see cref="SpectrumProfile"/>.
    /// The pictures come in all sizes and spans, so only things that survive that are measured: how many lines, how much the energy changes in time, how much of the width is used.
    /// </summary>
    public static class SpectrumImage
    {
        private static readonly Dictionary<string, SpectrumProfile?> Cache = new();

        public static SpectrumProfile? Profile(string path)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue(path, out var c)) return c;
                SpectrumProfile? p = null;
                try { var (w, h, v) = Load(path); p = Analyze(w, h, v); } catch { p = null; }
                return Cache[path] = p;
            }
        }

        public static SpectrumProfile? Analyze(int w, int h, float[] v)
        {
            if (w < 16 || h < 16) return null;
            // ignore the frame: 3 % on each side
            int x0 = (int)(w * 0.03), x1 = w - x0, y0 = (int)(h * 0.03), y1 = h - y0;
            var col = new double[w]; var row = new double[h];
            for (var y = y0; y < y1; y++) for (var x = x0; x < x1; x++) { var s = v[y * w + x]; col[x] += s; row[y] += s; }
            for (var x = x0; x < x1; x++) col[x] /= (y1 - y0);
            for (var y = y0; y < y1; y++) row[y] /= (x1 - x0);
            var r = row.Skip(y0).Take(y1 - y0).ToArray();
            var mean = r.Average(); if (mean < 1e-4) return null;
            var cv = Math.Sqrt(r.Average(z => (z - mean) * (z - mean))) / mean;

            var cs = col.Skip(x0).Take(x1 - x0).ToArray();
            var max = cs.Max(); if (max < 1e-4) return null;
            // light smoothing over 3 pixels, then peaks above half of the strongest and at least 3 pixels apart
            var sm = cs.Select((_, i) => (cs[Math.Max(i - 1, 0)] + cs[i] + cs[Math.Min(i + 1, cs.Length - 1)]) / 3).ToArray();
            var peaks = new List<int>();
            for (var i = 1; i < sm.Length - 1; i++)
                if (sm[i] >= max * 0.5 && sm[i] >= sm[i - 1] && sm[i] > sm[i + 1] && !peaks.Any(p => Math.Abs(p - i) < 3)) peaks.Add(i);
            var fill = cs.Count(z => z > max / 3) / (double)cs.Length;
            return new SpectrumProfile(Math.Min(peaks.Count, 8), cv, fill);
        }

        // ---- a small PNG reader (8-bit RGB or RGBA, no interlacing): enough for these pictures; anything else throws and the picture is skipped

        private static (int W, int H, float[] V) Load(string path)
        {
            var b = File.ReadAllBytes(path);
            if (b.Length < 33 || b[0] != 0x89 || b[1] != 'P') throw new InvalidDataException("not a PNG");
            int pos = 8, w = 0, h = 0, depth = 0, color = 0, interlace = 0; var idat = new MemoryStream();
            while (pos + 8 <= b.Length)
            {
                var len = (b[pos] << 24) | (b[pos + 1] << 16) | (b[pos + 2] << 8) | b[pos + 3];
                var type = System.Text.Encoding.ASCII.GetString(b, pos + 4, 4);
                if (type == "IHDR")
                {
                    w = (b[pos + 8] << 24) | (b[pos + 9] << 16) | (b[pos + 10] << 8) | b[pos + 11];
                    h = (b[pos + 12] << 24) | (b[pos + 13] << 16) | (b[pos + 14] << 8) | b[pos + 15];
                    depth = b[pos + 16]; color = b[pos + 17]; interlace = b[pos + 20];
                }
                else if (type == "IDAT") idat.Write(b, pos + 8, len);
                else if (type == "IEND") break;
                pos += 12 + len;
            }
            if (depth != 8 || (color != 2 && color != 6) || interlace != 0 || w <= 0 || h <= 0) throw new NotSupportedException("PNG format");
            var bpp = color == 2 ? 3 : 4; var stride = w * bpp;
            idat.Position = 2;                                  // skip the zlib header
            var raw = new byte[(stride + 1) * h];
            using (var z = new DeflateStream(idat, CompressionMode.Decompress)) { var got = 0; while (got < raw.Length) { var n = z.Read(raw, got, raw.Length - got); if (n <= 0) break; got += n; } }
            var pix = new byte[stride * h];
            for (var y = 0; y < h; y++)
            {
                var f = raw[y * (stride + 1)]; var src = y * (stride + 1) + 1; var dst = y * stride;
                for (var i = 0; i < stride; i++)
                {
                    int a = i >= bpp ? pix[dst + i - bpp] : 0, up = y > 0 ? pix[dst - stride + i] : 0, c = i >= bpp && y > 0 ? pix[dst - stride + i - bpp] : 0;
                    int x = raw[src + i];
                    pix[dst + i] = (byte)(f switch
                    {
                        0 => x, 1 => x + a, 2 => x + up, 3 => x + ((a + up) >> 1),
                        4 => x + Paeth(a, up, c), _ => throw new InvalidDataException("filter"),
                    });
                }
            }
            // blue-to-red scale: dark blue = nothing, yellow/red = strong. Red + half the green tracks that well.
            var v = new float[w * h];
            for (var i = 0; i < w * h; i++) v[i] = Math.Min(1f, (pix[i * bpp] + 0.5f * pix[i * bpp + 1]) / 255f);
            return (w, h, v);
        }

        private static int Paeth(int a, int b, int c)
        {
            var p = a + b - c; var pa = Math.Abs(p - a); var pb = Math.Abs(p - b); var pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }
    }
}
