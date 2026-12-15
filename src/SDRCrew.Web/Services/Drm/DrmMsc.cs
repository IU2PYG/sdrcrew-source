using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>Time (cell) deinterleaver of the MSC (ES 201 980 7.6): cell i of a logical frame is delayed by (D - 1 - i mod D) frames and put at position Pi(i); D = 5 for the long interleaver, 1 for the short one.</summary>
    internal sealed class DrmMscDeinterleaver
    {
        private readonly int _n, _d; private readonly int[] _table; private readonly Complex[][] _z; private readonly double[][] _w; private readonly int[] _cur; private int _fed;

        public DrmMscDeinterleaver(int cellsPerFrame, bool longInterleaver)
        {
            _n = cellsPerFrame; _d = longInterleaver ? 5 : 1; _table = DrmCoding.InterleaverTable(_n, 5);
            _z = new Complex[_d][]; _w = new double[_d][]; for (var i = 0; i < _d; i++) { _z[i] = new Complex[_n]; _w[i] = new double[_n]; }
            _cur = new int[_d]; for (var i = 0; i < _d; i++) _cur[i] = i;
        }

        /// <summary>True once all the frames the oldest output cell was spread over have been seen.</summary>
        public bool Complete => _fed >= _d;

        public void Process(Complex[] z, double[] w, out Complex[] outZ, out double[] outW)
        {
            for (var i = 0; i < _n; i++) { var slot = _cur[i % _d]; _z[slot][_table[i]] = z[i]; _w[slot][_table[i]] = w[i]; }
            var read = _cur[_d - 1]; outZ = (Complex[])_z[read].Clone(); outW = (double[])_w[read].Clone();
            for (var j = 0; j < _d; j++) { _cur[j]--; if (_cur[j] < 0) _cur[j] = _d - 1; }
            _fed++;
        }
    }

    /// <summary>
    /// Multilevel decoder of a standard-mapping (SM) 16-QAM (2 levels) or 64-QAM (3 levels) channel: level 0 first, then its decisions are re-encoded and used as known bits for the next level (ES 201 980 7.3).
    /// Used for the MSC and for a 16-QAM SDC.
    /// </summary>
    internal static class DrmMlcSm
    {
        private static readonly double[] Axis16 = { 3, -1, 1, -3 };               // amplitude of the index (b0 b1), unit 1/sqrt(10)
        private static readonly double[] Axis64 = { 7, -1, 3, -5, 5, -3, 1, -7 }; // index (b0 b1 b2), unit 1/sqrt(42)

        private static (int rx, int ry) Rate(int pattern) => (DrmMlcTables.PuncturingPatterns[pattern][0], DrmMlcTables.PuncturingPatterns[pattern][1]);

        /// <summary>The partition of the logical frame: cells of the two protection parts and bits per level and part.</summary>
        public sealed class Layout
        {
            public int Levels, N0, N1; public int[,] M = new int[3, 2];            // M[level, part]
            public int[][] Steps = new int[3][]; public int[] T0 = new int[3];      // bit interleaver constant per level (0 = none)
            public double[] Axis = Axis16; public double Unit = 1 / Math.Sqrt(10);
            public int BitsA { get { var b = 0; for (var p = 0; p < Levels; p++) b += M[p, 0]; return b; } }
            public int BitsB { get { var b = 0; for (var p = 0; p < Levels; p++) b += M[p, 1]; return b; } }
        }

        /// <summary>MSC layout from the number of cells of a logical frame, the total bytes of the streams' part A and the two protection levels of the multiplex description.</summary>
        public static Layout? MakeMscLayout(int levels, int cellsPerFrame, int bytesPartA, int protA, int protB)
        {
            var tab = levels == 2 ? DrmMlcTables.CodRateCombMSC16SM : DrmMlcTables.CodRateCombMSC64SM;
            if (protA < 0 || protA >= tab.Length || protB < 0 || protB >= tab.Length) return null;
            var ca = tab[protA]; var cb = tab[protB]; var ry = ca[levels];
            double sum = 0; for (var p = 0; p < levels; p++) { var (rx, ryp) = Rate(ca[p]); sum += (double)rx / ryp; }
            var n0 = (int)(Math.Ceiling(8.0 * bytesPartA / (2.0 * ry * sum)) * ry);
            if (n0 > cellsPerFrame) n0 = 0;
            var l = new Layout { Levels = levels, N0 = n0, N1 = cellsPerFrame - n0 };
            if (levels == 3) { l.Axis = Axis64; l.Unit = 1 / Math.Sqrt(42); l.T0[0] = 0; l.T0[1] = 13; l.T0[2] = 21; } else { l.T0[0] = 13; l.T0[1] = 21; }
            for (var p = 0; p < levels; p++)
            {
                var (rxa, rya) = Rate(ca[p]); var (rxb, ryb) = Rate(cb[p]);
                l.M[p, 0] = (int)(2 * l.N0 * (double)rxa / rya);
                l.M[p, 1] = rxb * (int)((double)(2 * l.N1 - 12) / ryb);
                l.Steps[p] = DrmCoding.PunctureSteps(l.M[p, 0], l.M[p, 1], ca[p], cb[p], false, l.N0, l.N1, p);
            }
            return l;
        }

        /// <summary>SDC layout for a 16-QAM SDC of <paramref name="cells"/> cells (everything in part B, rates 1/3 and 2/3).</summary>
        public static Layout MakeSdc16Layout(int cells)
        {
            var l = new Layout { Levels = 2, N0 = 0, N1 = cells }; l.T0[0] = 13; l.T0[1] = 21;
            for (var p = 0; p < 2; p++)
            {
                var pat = DrmMlcTables.CodRateCombSDC16SM[p]; var (rx, ry) = Rate(pat);
                l.M[p, 1] = rx * (int)((double)(2 * cells - 12) / ry);
                l.Steps[p] = DrmCoding.PunctureSteps(0, l.M[p, 1], 0, pat, false, 0, cells, p);
            }
            return l;
        }

        private static double[] Deinterleave(double[] x, Layout l, int t0)
        {
            if (t0 == 0) return x;
            var o = new double[x.Length]; var n0 = 2 * l.N0; var n1 = 2 * l.N1;
            if (n0 > 0) { var t = DrmCoding.InterleaverTable(n0, t0); for (var i = 0; i < n0; i++) o[t[i]] = x[i]; }
            var t2 = DrmCoding.InterleaverTable(n1, t0); for (var i = 0; i < n1; i++) o[n0 + t2[i]] = x[n0 + i];
            return o;
        }

        private static byte[] Interleave(byte[] x, Layout l, int t0)
        {
            if (t0 == 0) return x;
            var o = new byte[x.Length]; var n0 = 2 * l.N0; var n1 = 2 * l.N1;
            if (n0 > 0) { var t = DrmCoding.InterleaverTable(n0, t0); for (var i = 0; i < n0; i++) o[i] = x[t[i]]; }
            var t2 = DrmCoding.InterleaverTable(n1, t0); for (var i = 0; i < n1; i++) o[n0 + i] = x[n0 + t2[i]];
            return o;
        }

        /// <summary>Soft value (positive = bit 0) of bit <paramref name="level"/> of an axis sample, the higher bits (<paramref name="prefix"/>, level of them) being known.</summary>
        private static double Metric(double x, Layout l, int level, int prefix)
        {
            double d0 = double.MaxValue, d1 = double.MaxValue; var shift = l.Levels - level;      // index bits below the prefix
            for (var idx = 0; idx < l.Axis.Length; idx++)
            {
                if ((idx >> shift) != prefix) continue;
                var d = x - l.Axis[idx] * l.Unit; d *= d;
                if (((idx >> (shift - 1)) & 1) == 0) { if (d < d0) d0 = d; } else if (d < d1) d1 = d;
            }
            return d1 - d0;
        }

        /// <summary>The transmitter side of <see cref="Decode"/> (for tests and later for a modulator): bits (part A then part B, before energy dispersal) -> cells.</summary>
        public static Complex[] Encode(byte[] data, Layout l)
        {
            var bits = (byte[])data.Clone(); DrmCoding.Disperse(bits); var n = l.N0 + l.N1;
            var lv = new byte[l.Levels][]; var posA = 0; var posB = l.BitsA;
            var infoA = new int[l.Levels]; var infoB = new int[l.Levels]; for (var p = 0; p < l.Levels; p++) { infoA[p] = posA; posA += l.M[p, 0]; infoB[p] = posB; posB += l.M[p, 1]; }
            var coded = new byte[l.Levels][];
            for (var p = 0; p < l.Levels; p++)
            {
                var info = new byte[l.M[p, 0] + l.M[p, 1]]; Array.Copy(bits, infoA[p], info, 0, l.M[p, 0]); Array.Copy(bits, infoB[p], info, l.M[p, 0], l.M[p, 1]);
                coded[p] = Interleave(DrmCoding.Encode(info, l.Steps[p]), l, l.T0[p]);
            }
            var cells = new Complex[n];
            for (var c = 0; c < n; c++)
            {
                var ia = 0; var qa = 0; for (var p = 0; p < l.Levels; p++) { ia = ia << 1 | coded[p][2 * c]; qa = qa << 1 | coded[p][2 * c + 1]; }
                cells[c] = new Complex(l.Axis[ia] * l.Unit, l.Axis[qa] * l.Unit);
            }
            return cells;
        }

        /// <summary>Decodes one logical frame (equalised cells and their |H|^2 weights); returns the bits with the energy dispersal removed: all part A bits (level 0, 1, ...) then all part B bits.</summary>
        public static int Iterations = 2;

        public static byte[] Decode(Complex[] z, double[] w, Layout l)
        {
            var n = z.Length; var dec = new byte[l.Levels][]; var prefix = new int[2 * n]; var cod = new byte[l.Levels][];        // known higher bits of each axis sample
            for (var p = 0; p < l.Levels; p++)
            {
                var d = new double[2 * n];
                for (var c = 0; c < n; c++) { d[2 * c] = w[c] * Metric(z[c].Real, l, p, prefix[2 * c]); d[2 * c + 1] = w[c] * Metric(z[c].Imaginary, l, p, prefix[2 * c + 1]); }
                dec[p] = DrmCoding.Viterbi(Deinterleave(d, l, l.T0[p]), l.Steps[p], out _);
                cod[p] = Interleave(DrmCoding.Encode(dec[p], l.Steps[p]), l, l.T0[p]);
                if (p == l.Levels - 1) break;
                for (var i = 0; i < 2 * n; i++) prefix[i] = prefix[i] << 1 | cod[p][i];
            }
            // further passes: every level is decoded again knowing the bits of all the other levels
            for (var it = 1; it < Iterations; it++)
                for (var p = 0; p < l.Levels; p++)
                {
                    var d = new double[2 * n]; var bit = l.Levels - 1 - p;
                    for (var i = 0; i < 2 * n; i++)
                    {
                        var known = 0; for (var q = 0; q < l.Levels; q++) if (q != p) known |= cod[q][i] << (l.Levels - 1 - q);
                        var x = (i & 1) == 0 ? z[i >> 1].Real : z[i >> 1].Imaginary; var a0 = x - l.Axis[known] * l.Unit; var a1 = x - l.Axis[known | 1 << bit] * l.Unit;
                        d[i] = w[i >> 1] * (a1 * a1 - a0 * a0);
                    }
                    dec[p] = DrmCoding.Viterbi(Deinterleave(d, l, l.T0[p]), l.Steps[p], out _);
                    cod[p] = Interleave(DrmCoding.Encode(dec[p], l.Steps[p]), l, l.T0[p]);
                }
            var res = new List<byte>(l.BitsA + l.BitsB);
            for (var p = 0; p < l.Levels; p++) for (var i = 0; i < l.M[p, 0]; i++) res.Add(dec[p][i]);
            for (var p = 0; p < l.Levels; p++) for (var i = 0; i < l.M[p, 1]; i++) res.Add(dec[p][l.M[p, 0] + i]);
            var bits = res.ToArray(); DrmCoding.Disperse(bits); return bits;
        }
    }
}
