using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The two LDPC families of CCSDS 131.0-B: the (8176,7154) "C2" code of rate 7/8 and the AR4JA codes of rate 1/2, 2/3 and 4/5. The parity-check matrices are
    /// built from the standard's tables (as in daniestevez/ldpc-toolbox, MIT/Apache, through SatDump); decoding is layered normalized min-sum.
    /// </summary>
    public sealed class CcsdsLdpc
    {
        public int Columns { get; }
        /// <summary>Bits of a codeword as transmitted.</summary>
        public int Transmitted { get; }
        /// <summary>Information bits.</summary>
        public int DataBits { get; }
        /// <summary>Columns in front of the transmitted ones that are always zero (not sent).</summary>
        public int Virtual { get; }
        public int[][] Checks { get; }
        /// <summary>Columns that hold the parity bits when a codeword is encoded.</summary>
        public int ParityStart { get; }

        private readonly float[] _msg, _llr; private readonly int[] _first; private readonly int _maxDegree;

        /// <param name="rate">"7/8" (block is ignored) or "1/2", "2/3", "4/5".</param>
        /// <param name="block">1024, 4096 or 16384 information bits.</param>
        public CcsdsLdpc(string rate, int block = 1024)
        {
            if (rate == "7/8")
            {
                const int B = 511; var rows = new List<int[]>();
                for (var y = 0; y < 2; y++)
                    for (var r = 0; r < B; r++)
                    {
                        var v = new int[32];
                        for (var x = 0; x < 16; x++)
                            for (var k = 0; k < 2; k++) v[2 * x + k] = B * x + (Circulants[(y * 16 + x) * 2 + k] + r) % B;
                        rows.Add(v);
                    }
                Checks = rows.ToArray(); Columns = 8176; Virtual = 18; Transmitted = 8160; DataBits = 7136; ParityStart = 7154;
            }
            else
            {
                var extra = rate switch { "1/2" => 0, "2/3" => 2, "4/5" => 6, _ => throw new ArgumentException("LDPC rate " + rate) };
                var m = block / (rate == "1/2" ? 2 : rate == "2/3" ? 4 : 8);
                Checks = Ar4ja(m, extra); Columns = (5 + extra) * m; Transmitted = Columns - m; DataBits = block; ParityStart = block;
            }
            _first = new int[Checks.Length + 1];
            for (var i = 0; i < Checks.Length; i++) { _first[i + 1] = _first[i] + Checks[i].Length; _maxDegree = Math.Max(_maxDegree, Checks[i].Length); }
            _msg = new float[_first[^1]]; _llr = new float[Columns];
        }

        private static int[][] Ar4ja(int m, int extra)
        {
            var log = System.Numerics.BitOperations.Log2((uint)m); var quarter = m / 4;
            int Pi(int k, int i)
            {
                var j = 4 * i / m;
                var a = (Theta[k - 1] + j) & 3;
                var b = (Phi[j * 26 * 7 + (k - 1) * 7 + log - 7] + i) & (quarter - 1);
                return a * quarter + b;
            }
            var rows = new HashSet<int>[3 * m]; for (var i = 0; i < rows.Length; i++) rows[i] = new HashSet<int>();
            void Toggle(int r, int c) { if (!rows[r].Remove(c)) rows[r].Add(c); }
            var s = extra * m;
            for (var i = 0; i < m; i++)
            {
                Toggle(i, s + 2 * m + i); Toggle(i, s + 4 * m + i); Toggle(i, s + 4 * m + Pi(1, i));
                Toggle(m + i, s + i); Toggle(m + i, s + m + i); Toggle(m + i, s + 3 * m + i);
                for (var k = 2; k <= 4; k++) Toggle(m + i, s + 4 * m + Pi(k, i));
                Toggle(2 * m + i, s + i); Toggle(2 * m + i, s + m + Pi(5, i)); Toggle(2 * m + i, s + m + Pi(6, i));
                Toggle(2 * m + i, s + 3 * m + Pi(7, i)); Toggle(2 * m + i, s + 3 * m + Pi(8, i)); Toggle(2 * m + i, s + 4 * m + i);
            }
            if (extra > 0)
            {   // the columns of rate 2/3, at the start of the 2/3 part (after the 4/5 columns, if any)
                var t = extra == 2 ? 0 : 4 * m;
                for (var i = 0; i < m; i++)
                {
                    for (var k = 9; k <= 11; k++) Toggle(m + i, t + Pi(k, i));
                    Toggle(m + i, t + m + i); Toggle(2 * m + i, t + i);
                    for (var k = 12; k <= 14; k++) Toggle(2 * m + i, t + m + Pi(k, i));
                }
            }
            if (extra == 6)
                for (var i = 0; i < m; i++)
                {
                    for (var k = 21; k <= 23; k++) Toggle(m + i, Pi(k, i));
                    Toggle(m + i, m + i);
                    for (var k = 15; k <= 17; k++) Toggle(m + i, 2 * m + Pi(k, i));
                    Toggle(m + i, 3 * m + i); Toggle(2 * m + i, i);
                    for (var k = 24; k <= 26; k++) Toggle(2 * m + i, m + Pi(k, i));
                    Toggle(2 * m + i, 2 * m + i);
                    for (var k = 18; k <= 20; k++) Toggle(2 * m + i, 3 * m + Pi(k, i));
                }
            var o = new int[rows.Length][];
            for (var i = 0; i < rows.Length; i++) { o[i] = new int[rows[i].Count]; rows[i].CopyTo(o[i]); Array.Sort(o[i]); }
            return o;
        }

        /// <summary>
        /// <paramref name="soft"/>: the transmitted bits, positive = 1. Returns the whole codeword as bits (0/1) with the virtual ones left out, so the information is
        /// at the start; <paramref name="ok"/> tells whether every parity check is satisfied.
        /// </summary>
        public byte[] Decode(ReadOnlySpan<float> soft, int iterations, out bool ok)
        {
            // log-likelihoods of "bit is 0": the sign of a positive soft value is turned
            Array.Clear(_llr); Array.Clear(_msg);
            var sent = Virtual > 0 ? Math.Min(soft.Length, Columns - Virtual) : Math.Min(soft.Length, Transmitted);
            double mean = 0; for (var i = 0; i < sent; i++) mean += Math.Abs(soft[i]); mean = mean / Math.Max(1, sent) + 1e-9;
            for (var i = 0; i < sent; i++) _llr[Virtual + i] = (float)(-soft[i] * 4 / mean);
            for (var i = 0; i < Virtual; i++) _llr[i] = 100;
            Span<float> q = stackalloc float[_maxDegree];
            ok = false;
            for (var it = 0; it < iterations && !ok; it++)
            {
                for (var c = 0; c < Checks.Length; c++)
                {
                    var v = Checks[c]; var f = _first[c];
                    float min1 = float.MaxValue, min2 = float.MaxValue; var at = 0; var parity = 0;
                    for (var k = 0; k < v.Length; k++)
                    {
                        var x = _llr[v[k]] - _msg[f + k]; q[k] = x;
                        var a = Math.Abs(x); if (x < 0) parity ^= 1;
                        if (a < min1) { min2 = min1; min1 = a; at = k; } else if (a < min2) min2 = a;
                    }
                    min1 *= 0.8f; min2 *= 0.8f;
                    for (var k = 0; k < v.Length; k++)
                    {
                        var mag = k == at ? min2 : min1; var sign = parity ^ (q[k] < 0 ? 1 : 0);
                        var r = sign != 0 ? -mag : mag;
                        _msg[f + k] = r; _llr[v[k]] = q[k] + r;
                    }
                }
                ok = true;
                foreach (var v in Checks)
                {
                    var p = 0; foreach (var i in v) if (_llr[i] < 0) p ^= 1;
                    if (p != 0) { ok = false; break; }
                }
            }
            var o = new byte[Columns - Virtual];
            for (var i = 0; i < o.Length; i++) o[i] = (byte)(_llr[Virtual + i] < 0 ? 1 : 0);
            return o;
        }

        private static readonly int[] Theta = { 3, 0, 1, 2, 2, 3, 0, 1, 0, 1, 2, 0, 2, 3, 0, 1, 2, 0, 1, 2, 0, 1, 2, 1, 2, 3 };

        // phi_k(j, M) of tables 7-3 and 7-4: four blocks (j) of 26 rows (k) of 7 sizes (M = 128 ... 8192)
        private static readonly int[] Phi =
        {
            1, 59, 16, 160, 108, 226, 1148, 22, 18, 103, 241, 126, 618, 2032,
            0, 52, 105, 185, 238, 404, 249, 26, 23, 0, 251, 481, 32, 1807,
            0, 11, 50, 209, 96, 912, 485, 10, 7, 29, 103, 28, 950, 1044,
            5, 22, 115, 90, 59, 534, 717, 18, 25, 30, 184, 225, 63, 873,
            3, 27, 92, 248, 323, 971, 364, 22, 30, 78, 12, 28, 304, 1926,
            3, 43, 70, 111, 386, 409, 1241, 8, 14, 66, 66, 305, 708, 1769,
            25, 46, 39, 173, 34, 719, 532, 25, 62, 84, 42, 510, 176, 768,
            2, 44, 79, 157, 147, 743, 1138, 27, 12, 70, 174, 199, 759, 965,
            7, 38, 29, 104, 347, 674, 141, 7, 47, 32, 144, 391, 958, 1527,
            15, 1, 45, 43, 165, 984, 505, 10, 52, 113, 181, 414, 11, 1312,
            4, 61, 86, 250, 97, 413, 1840, 19, 10, 1, 202, 158, 925, 709,
            7, 55, 42, 68, 86, 687, 1427, 9, 7, 118, 177, 168, 752, 989,
            26, 12, 33, 170, 506, 867, 1925, 17, 2, 126, 89, 489, 323, 270,
            0, 0, 0, 0, 0, 0, 0, 27, 32, 53, 182, 375, 767, 1822,
            30, 21, 74, 249, 436, 227, 203, 28, 36, 45, 65, 350, 247, 882,
            7, 30, 47, 70, 260, 284, 1989, 1, 29, 0, 141, 84, 370, 957,
            8, 44, 59, 237, 318, 482, 1705, 20, 29, 102, 77, 382, 273, 1083,
            26, 39, 25, 55, 169, 886, 1072, 24, 14, 3, 12, 213, 634, 354,
            4, 22, 88, 227, 67, 762, 1942, 12, 15, 65, 42, 313, 184, 446,
            23, 48, 62, 52, 242, 696, 1456, 15, 55, 68, 243, 188, 413, 1940,
            15, 39, 91, 179, 1, 854, 1660, 22, 11, 70, 250, 306, 544, 1661,
            31, 1, 115, 247, 397, 864, 587, 3, 50, 31, 164, 80, 82, 708,
            29, 40, 121, 17, 33, 1009, 1466, 21, 62, 45, 31, 7, 437, 433,
            2, 27, 56, 149, 447, 36, 1345, 5, 38, 54, 105, 336, 562, 867,
            11, 40, 108, 183, 424, 816, 1551, 26, 15, 14, 153, 134, 452, 2041,
            9, 11, 30, 177, 152, 290, 1383, 17, 18, 116, 19, 492, 778, 1790,
            0, 0, 0, 0, 0, 0, 0, 12, 46, 8, 35, 219, 254, 318,
            30, 45, 119, 167, 16, 790, 494, 18, 27, 89, 214, 263, 642, 1467,
            10, 48, 31, 84, 415, 248, 757, 16, 37, 122, 206, 403, 899, 1085,
            13, 41, 1, 122, 184, 328, 1630, 9, 13, 69, 67, 279, 518, 64,
            7, 9, 92, 147, 198, 477, 689, 15, 49, 47, 54, 307, 404, 1300,
            16, 36, 11, 23, 432, 698, 148, 18, 10, 31, 93, 240, 160, 777,
            4, 11, 19, 20, 454, 497, 1431, 23, 18, 66, 197, 294, 100, 659,
            5, 54, 49, 46, 479, 518, 352, 3, 40, 81, 162, 289, 92, 1177,
            29, 27, 96, 101, 373, 464, 836, 11, 35, 38, 76, 104, 592, 1572,
            4, 25, 83, 78, 141, 198, 348, 8, 46, 42, 253, 270, 856, 1040,
            2, 24, 58, 124, 439, 235, 779, 11, 33, 24, 143, 333, 134, 476,
            11, 18, 25, 63, 399, 542, 191, 3, 37, 92, 41, 14, 545, 1393,
            15, 35, 38, 214, 277, 777, 1752, 13, 21, 120, 70, 412, 483, 1627,
            0, 0, 0, 0, 0, 0, 0, 13, 44, 35, 162, 312, 285, 1189,
            19, 51, 97, 7, 503, 554, 458, 14, 12, 112, 31, 388, 809, 460,
            15, 15, 64, 164, 48, 185, 1039, 20, 12, 93, 11, 7, 49, 1000,
            17, 4, 99, 237, 185, 101, 1265, 4, 7, 94, 125, 328, 82, 1223,
            4, 2, 103, 133, 254, 898, 874, 11, 30, 91, 99, 202, 627, 1292,
            17, 53, 3, 105, 285, 154, 1491, 20, 23, 6, 17, 11, 65, 631,
            8, 29, 39, 97, 168, 81, 464, 22, 37, 113, 91, 127, 823, 461,
            19, 42, 92, 211, 8, 50, 844, 15, 48, 119, 128, 437, 413, 392,
            5, 4, 74, 82, 475, 462, 922, 21, 10, 73, 115, 85, 175, 256,
            17, 18, 116, 248, 419, 715, 1986, 9, 56, 31, 62, 459, 537, 19,
            20, 9, 127, 26, 468, 722, 266, 18, 11, 98, 140, 209, 37, 471,
            31, 23, 23, 121, 311, 488, 1166, 13, 8, 38, 12, 211, 179, 1300,
            2, 7, 18, 41, 510, 430, 1033, 18, 24, 62, 249, 320, 264, 1606,
        };

        // the circulants of the C2 code: two rows of 16 blocks of 511, two ones in each
        private static readonly int[] Circulants =
        {
            0, 176, 12, 239, 0, 352, 24, 431, 0, 392, 151, 409, 0, 351, 9, 359,
            0, 307, 53, 329, 0, 207, 18, 281, 0, 399, 202, 457, 0, 247, 36, 261,
            99, 471, 130, 473, 198, 435, 260, 478, 215, 420, 282, 481, 48, 396, 193, 445,
            273, 430, 302, 451, 96, 379, 191, 386, 244, 467, 364, 470, 51, 382, 192, 414,
        };
    }
}
