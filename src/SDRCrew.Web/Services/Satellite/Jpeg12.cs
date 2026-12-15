using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Minimal JPEG decoder for what .NET cannot read: sequential Huffman JPEG (SOF0/SOF1) with 8 or 12-bit samples, one component, restart intervals. Written from the JPEG standard (ITU-T T.81);
    /// the 8x8 inverse DCT is the plain separable floating-point form. Returns the samples row by row, or null when the stream is not of this kind or is damaged.
    /// </summary>
    public static class Jpeg12
    {
        public sealed record Image(int Width, int Height, int Precision, ushort[] Pixels);
        private static readonly int[] Zig = { 0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28, 35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63 };
        private static readonly double[,] Cos = BuildCos();
        private static double[,] BuildCos() { var c = new double[8, 8]; for (var x = 0; x < 8; x++) for (var u = 0; u < 8; u++) c[x, u] = (u == 0 ? Math.Sqrt(0.125) : 0.5) * Math.Cos((2 * x + 1) * u * Math.PI / 16); return c; }

        private sealed class Huff
        {
            public int[] MinCode = new int[17], MaxCode = new int[18], ValPtr = new int[17]; public byte[] Vals = Array.Empty<byte>();
            public Huff(byte[] counts, byte[] vals)
            {
                Vals = vals; var code = 0; var k = 0;
                for (var l = 1; l <= 16; l++) { ValPtr[l] = k; MinCode[l] = code; code += counts[l - 1]; k += counts[l - 1]; MaxCode[l] = counts[l - 1] == 0 ? -1 : code - 1; code <<= 1; }
            }
        }

        public static Image? Decode(byte[] d)
        {
            try { return DecodeInner(d); } catch (Exception) { return null; }
        }

        private static Image? DecodeInner(byte[] d)
        {
            if (d.Length < 4 || d[0] != 0xFF || d[1] != 0xD8) return null;
            var q = new int[8][]; var dc = new Huff?[4]; var ac = new Huff?[4]; int w = 0, h = 0, prec = 0, tq = 0, ri = 0; var i = 2; int tdc = 0, tac = 0; var sosAt = -1;
            while (i + 4 <= d.Length)
            {
                if (d[i] != 0xFF) return null; var m = d[i + 1]; if (m == 0xFF) { i++; continue; } var len = (d[i + 2] << 8) | d[i + 3]; var s = i + 4; var e = i + 2 + len; if (e > d.Length) return null;
                if (m == 0xDB) { while (s < e) { var pq = d[s] >> 4; var id = d[s] & 15; s++; var t = new int[64]; for (var k = 0; k < 64; k++) { t[Zig[k]] = pq == 0 ? d[s] : (d[s] << 8) | d[s + 1]; s += pq == 0 ? 1 : 2; } if (id < 8) q[id] = t; } }
                else if (m == 0xC4) { while (s < e) { var tc = d[s] >> 4; var id = d[s] & 15; s++; var cnt = new byte[16]; var tot = 0; for (var k = 0; k < 16; k++) { cnt[k] = d[s + k]; tot += cnt[k]; } s += 16; var v = new byte[tot]; Array.Copy(d, s, v, 0, tot); s += tot; if (id < 4) { if (tc == 0) dc[id] = new Huff(cnt, v); else ac[id] = new Huff(cnt, v); } } }
                else if (m == 0xC0 || m == 0xC1) { prec = d[s]; h = (d[s + 1] << 8) | d[s + 2]; w = (d[s + 3] << 8) | d[s + 4]; if (d[s + 5] != 1) return null; tq = d[s + 8] & 7; }
                else if (m >= 0xC2 && m <= 0xCF && m != 0xC4 && m != 0xC8 && m != 0xCC) return null;
                else if (m == 0xDD) ri = (d[s] << 8) | d[s + 1];
                else if (m == 0xDA) { tdc = d[s + 2] >> 4; tac = d[s + 2] & 15; sosAt = e; break; }
                i = e;
            }
            if (sosAt < 0 || w <= 0 || h <= 0 || q[tq] == null || dc[tdc] == null || ac[tac] == null || prec < 8 || prec > 12) return null;
            var qt = q[tq]!; var hd = dc[tdc]!; var ha = ac[tac]!;
            // entropy-coded data with the byte stuffing removed; restart markers split it into pieces
            var pieces = new List<byte[]>(); var marks = new List<int>(); var cur = new List<byte>(); for (var k = sosAt; k < d.Length; k++) { if (d[k] == 0xFF) { if (k + 1 >= d.Length) break; var n = d[k + 1]; if (n == 0) { cur.Add(0xFF); k++; } else if (n >= 0xD0 && n <= 0xD7) { pieces.Add(cur.ToArray()); marks.Add(n - 0xD0); cur = new(); k++; } else break; } else cur.Add(d[k]); }
            pieces.Add(cur.ToArray());
            var bw = (w + 7) / 8; var bh = (h + 7) / 8; var outp = new ushort[bw * 8 * bh * 8]; var piece = 0; var blk = 0; var maxv = (1 << prec) - 1; var half = 1 << (prec - 1);
            var buf = pieces[0]; var pos = 0; var bits = 0; var nb = 0; var pred = 0;
            int Bit() { if (nb == 0) { if (pos >= buf.Length) throw new InvalidOperationException(); bits = buf[pos++]; nb = 8; } nb--; return (bits >> nb) & 1; }
            int Rd(int n) { var v = 0; for (var k = 0; k < n; k++) v = (v << 1) | Bit(); return v; }
            int Sym(Huff hf) { var code = 0; for (var l = 1; l <= 16; l++) { code = (code << 1) | Bit(); if (hf.MaxCode[l] >= 0 && code <= hf.MaxCode[l] && code >= hf.MinCode[l]) return hf.Vals[hf.ValPtr[l] + code - hf.MinCode[l]]; } throw new InvalidOperationException(); }
            int Ext(int v, int n) => n == 0 ? 0 : v < (1 << (n - 1)) ? v - (1 << n) + 1 : v;
            var coef = new double[64]; var tmp = new double[64];
            for (blk = 0; blk < bw * bh; blk++)
            {
                if (ri > 0 && blk > 0 && blk % ri == 0)
                {
                    // the marker number says which interval a piece belongs to: pieces lost with a dropped packet leave their intervals blank
                    piece++; if (piece >= pieces.Count) break;
                    var cur0 = blk / ri - 1; var target = cur0 + 1 + (((marks[piece - 1] - cur0 % 8) % 8) + 8) % 8;
                    if (target > blk / ri) { blk = target * ri; if (blk >= bw * bh) break; }
                    buf = pieces[piece]; pos = 0; nb = 0; pred = 0;
                }
                Array.Clear(coef);
                try
                {
                    var t = Sym(hd); pred += Ext(Rd(t), t); coef[0] = pred * qt[0];
                    for (var k = 1; k < 64;) { var rs = Sym(ha); var r = rs >> 4; var sz = rs & 15; if (sz == 0) { if (r == 15) { k += 16; continue; } break; } k += r; if (k > 63) break; coef[Zig[k]] = Ext(Rd(sz), sz) * qt[Zig[k]]; k++; }
                }
                catch (InvalidOperationException) { if (ri <= 0) break; blk = (blk / ri + 1) * ri - 1; continue; }
                for (var y = 0; y < 8; y++) for (var x = 0; x < 8; x++) { double a = 0; for (var u = 0; u < 8; u++) a += Cos[x, u] * coef[y * 8 + u]; tmp[y * 8 + x] = a; }
                var bx = blk % bw; var by = blk / bw;
                for (var x = 0; x < 8; x++) for (var y = 0; y < 8; y++) { double a = 0; for (var v = 0; v < 8; v++) a += Cos[y, v] * tmp[v * 8 + x]; outp[(by * 8 + y) * bw * 8 + bx * 8 + x] = (ushort)Math.Clamp((int)Math.Round(a) + half, 0, maxv); }
            }
            var res = new ushort[w * h]; for (var y = 0; y < h; y++) Array.Copy(outp, y * bw * 8, res, y * w, w);
            return new Image(w, h, prec, res);
        }
    }
}
