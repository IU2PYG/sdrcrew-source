// Hierarchical MSC modes of DRM (ETSI ES 201 980 clauses 7.3 and 7.4): 64-QAM with a very strongly protected part (VSPP, the hierarchical frame = stream 0) on top of the standard protected part (SPP).
//   HMsym: three levels like the standard mapping, but level 0 carries the VSPP on the sign bits (I and Q) and levels 1 and 2 the SPP.
//   HMmix: six independent encoders, one per bit of the real and imaginary axis; the real axis follows the hierarchical mapping, the imaginary axis the standard one.
using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Drm
{
    internal static class DrmMlcHm
    {
        private static readonly double[] AxisSm = { 7, -1, 3, -5, 5, -3, 1, -7 };        // index (b0 b1 b2) -> amplitude in units of 1/sqrt(42) (figure 26)
        private static readonly double[] AxisHm = { 7, 3, 5, 1, -1, -5, -3, -7 };        // figure 27/28: b0 is the sign (the very strongly protected bit)
        private static readonly double Unit = 1 / Math.Sqrt(42);

        public sealed class Layout
        {
            public bool Mix; public int Streams, N0, N1;
            public int[,] M = new int[6, 2]; public int[][] Steps = new int[6][]; public int[] T0 = new int[6];
            public int HierBits => M[0, 1];                                          // bits of the hierarchical frame
            public int BitsA { get { var b = 0; for (var p = 1; p < Streams; p++) b += M[p, 0]; return b; } }
            public int BitsB { get { var b = 0; for (var p = 1; p < Streams; p++) b += M[p, 1]; return b; } }
            /// <summary>Size of one coded stream and of its higher protected part (the interleaver works on the two parts separately).</summary>
            public int CodedLength => Mix ? N0 + N1 : 2 * (N0 + N1);
            public int PartA => Mix ? N0 : 2 * N0;
            public double[] Table(bool imag) => Mix && imag ? AxisSm : AxisHm;
        }

        /// <summary>Layout from the cells of a logical frame, the bytes of part A of streams 1.., and the protection levels of parts A, B and of the hierarchical frame. Null for impossible values.</summary>
        public static Layout? Make(bool mix, int cellsPerFrame, int bytesPartA, int protA, int protB, int protHier)
        {
            var tab = mix ? DrmMlcTables.CodRateCombMSC64HMmix : DrmMlcTables.CodRateCombMSC64HMsym;
            if (protA < 0 || protA >= tab.Length || protB < 0 || protB >= tab.Length || protHier < 0 || protHier >= tab.Length) return null;
            var s = mix ? 6 : 3; var ra = tab[protA]; var rb = tab[protB]; var rh = tab[protHier]; var ry = ra[s];
            double sum = 0; for (var p = 1; p < s; p++) { var pt = DrmMlcTables.PuncturingPatterns[ra[p]]; sum += (double)pt[0] / pt[1]; }
            var n0 = (int)(Math.Ceiling(8.0 * bytesPartA / ((mix ? 1 : 2) * ry * sum)) * ry); if (n0 > cellsPerFrame) n0 = 0;
            var l = new Layout { Mix = mix, Streams = s, N0 = n0, N1 = cellsPerFrame - n0 };
            if (mix) { l.T0[2] = l.T0[3] = 13; l.T0[4] = l.T0[5] = 21; } else { l.T0[1] = 13; l.T0[2] = 21; }
            var total = cellsPerFrame; var scale = mix ? 1 : 2; var scheme = mix ? 1 : 2;
            var ph = DrmMlcTables.PuncturingPatterns[rh[0]];
            l.M[0, 1] = ph[0] * (int)((double)(scale * total - 12) / ph[1]);
            l.Steps[0] = DrmCoding.PunctureSteps(0, l.M[0, 1], rh[0], rh[0], false, l.N0, l.N1, 0, scheme);
            for (var p = 1; p < s; p++)
            {
                var pa = DrmMlcTables.PuncturingPatterns[ra[p]]; var pb = DrmMlcTables.PuncturingPatterns[rb[p]];
                l.M[p, 0] = (int)(scale * l.N0 * (double)pa[0] / pa[1]);
                l.M[p, 1] = pb[0] * (int)((double)(scale * l.N1 - 12) / pb[1]);
                l.Steps[p] = DrmCoding.PunctureSteps(l.M[p, 0], l.M[p, 1], ra[p], rb[p], false, l.N0, l.N1, p, scheme);
            }
            return l;
        }

        private static double[] Deinterleave(double[] x, Layout l, int t0)
        {
            if (t0 == 0) return x;
            var o = new double[x.Length]; var a = l.PartA; var b = l.CodedLength - a;
            if (a > 0) { var t = DrmCoding.InterleaverTable(a, t0); for (var i = 0; i < a; i++) o[t[i]] = x[i]; }
            var t2 = DrmCoding.InterleaverTable(b, t0); for (var i = 0; i < b; i++) o[a + t2[i]] = x[a + i];
            return o;
        }

        private static byte[] Interleave(byte[] x, Layout l, int t0)
        {
            if (t0 == 0) return x;
            var o = new byte[x.Length]; var a = l.PartA; var b = l.CodedLength - a;
            if (a > 0) { var t = DrmCoding.InterleaverTable(a, t0); for (var i = 0; i < a; i++) o[i] = x[t[i]]; }
            var t2 = DrmCoding.InterleaverTable(b, t0); for (var i = 0; i < b; i++) o[a + i] = x[a + t2[i]];
            return o;
        }

        // where the bit of stream s at coded index j sits: cell, axis (false real, true imaginary) and bit position inside the axis index
        private static (int cell, bool imag, int pos) Place(Layout l, int s, int j) => l.Mix ? (j, (s & 1) == 1, s >> 1) : (j >> 1, (j & 1) == 1, s);
        // the coded index of the bit of stream-position pos on the given axis of a cell, and its stream
        private static (int stream, int j) Source(Layout l, int cell, bool imag, int pos) => l.Mix ? (2 * pos + (imag ? 1 : 0), cell) : (pos, 2 * cell + (imag ? 1 : 0));

        /// <summary>The transmitter side (tests): SPP bits (part A of streams 1.., then part B), VSPP bits -> cells. Both are scrambled here.</summary>
        public static Complex[] Encode(byte[] spp, byte[] vspp, Layout l)
        {
            var s = (byte[])spp.Clone(); DrmCoding.Disperse(s); var v = (byte[])vspp.Clone(); DrmCoding.Disperse(v);
            var coded = new byte[l.Streams][]; var posA = 0; var posB = l.BitsA;
            for (var p = 0; p < l.Streams; p++)
            {
                var info = new byte[l.M[p, 0] + l.M[p, 1]];
                if (p == 0) Array.Copy(v, 0, info, 0, Math.Min(v.Length, info.Length));
                else { Array.Copy(s, posA, info, 0, l.M[p, 0]); Array.Copy(s, posB, info, l.M[p, 0], l.M[p, 1]); posA += l.M[p, 0]; posB += l.M[p, 1]; }
                coded[p] = Interleave(DrmCoding.Encode(info, l.Steps[p]), l, l.T0[p]);
            }
            var cells = new Complex[l.N0 + l.N1];
            for (var c = 0; c < cells.Length; c++)
            {
                int ir = 0, qi = 0;
                for (var pos = 0; pos < 3; pos++) { var (sr, jr) = Source(l, c, false, pos); var (sq, jq) = Source(l, c, true, pos); ir = ir << 1 | coded[sr][jr]; qi = qi << 1 | coded[sq][jq]; }
                cells[c] = new Complex(l.Table(false)[ir] * Unit, l.Table(true)[qi] * Unit);
            }
            return cells;
        }

        private static double Metric(double x, double[] table, int pos, int prefix)
        {
            double d0 = double.MaxValue, d1 = double.MaxValue; var shift = 3 - pos;
            for (var idx = 0; idx < 8; idx++)
            {
                if ((idx >> shift) != prefix) continue;
                var d = x - table[idx] * Unit; d *= d;
                if (((idx >> (shift - 1)) & 1) == 0) { if (d < d0) d0 = d; } else if (d < d1) d1 = d;
            }
            return d1 - d0;
        }

        /// <summary>Decodes one logical frame: returns the SPP bits (part A of streams 1.., then part B) and the VSPP bits, descrambled.</summary>
        public static (byte[] spp, byte[] vspp) Decode(Complex[] z, double[] w, Layout l)
        {
            var n = z.Length; var len = l.CodedLength; var cod = new byte[l.Streams][]; var dec = new byte[l.Streams][];
            for (var p = 0; p < l.Streams; p++) cod[p] = new byte[len];
            // successive decoding by bit position (sign bits first), then further passes in which every stream knows all the others
            for (var pos = 0; pos < 3; pos++)
                foreach (var st in StreamsAt(l, pos)) Pass(z, w, l, st, cod, dec, false);
            for (var it = 1; it < DrmMlcSm.Iterations; it++)
                for (var st = 0; st < l.Streams; st++) Pass(z, w, l, st, cod, dec, true);
            var spp = new List<byte>(); var vspp = new byte[l.M[0, 1]]; Array.Copy(dec[0], 0, vspp, 0, vspp.Length);
            for (var p = 1; p < l.Streams; p++) for (var i = 0; i < l.M[p, 0]; i++) spp.Add(dec[p][i]);
            for (var p = 1; p < l.Streams; p++) for (var i = 0; i < l.M[p, 1]; i++) spp.Add(dec[p][l.M[p, 0] + i]);
            var sa = spp.ToArray(); DrmCoding.Disperse(sa); DrmCoding.Disperse(vspp); return (sa, vspp);
        }

        private static IEnumerable<int> StreamsAt(Layout l, int pos) { if (l.Mix) { yield return 2 * pos; yield return 2 * pos + 1; } else yield return pos; }

        private static void Pass(Complex[] z, double[] w, Layout l, int st, byte[][] cod, byte[][] dec, bool known)
        {
            var len = l.CodedLength; var d = new double[len];
            for (var j = 0; j < len; j++)
            {
                var (c, imag, pos) = Place(l, st, j); var x = imag ? z[c].Imaginary : z[c].Real; var tab = l.Table(imag);
                if (!known)
                {
                    var prefix = 0; for (var q = 0; q < pos; q++) { var (sq, jq) = Source(l, c, imag, q); prefix = prefix << 1 | cod[sq][jq]; }
                    d[j] = w[c] * Metric(x, tab, pos, prefix);
                }
                else
                {
                    var idx = 0; for (var q = 0; q < 3; q++) { var (sq, jq) = Source(l, c, imag, q); idx = idx << 1 | (q == pos ? 0 : cod[sq][jq]); }
                    var a0 = x - tab[idx] * Unit; var a1 = x - tab[idx | 1 << (2 - pos)] * Unit; d[j] = w[c] * (a1 * a1 - a0 * a0);
                }
            }
            dec[st] = DrmCoding.Viterbi(Deinterleave(d, l, l.T0[st]), l.Steps[st], out _);
            cod[st] = Interleave(DrmCoding.Encode(dec[st], l.Steps[st]), l, l.T0[st]);
        }
    }
}
