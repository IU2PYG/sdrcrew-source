using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Js8
{
    /// <summary>
    /// The JS8 frame: 12 characters of a 64 symbol alphabet (72 bits) + a 3 bit frame type + a 12 bit CRC = 87 bits, protected by a (174,87) LDPC code, sent as 79 eight-tone symbols
    /// (three 7 symbol Costas arrays at positions 0, 36 and 72, 29 parity symbols, 29 message symbols). Written from the public description of the format (JS8Call, GPL-3; facts only).
    /// </summary>
    public static class Js8Codec
    {
        public const int N = 174, K = 87, M = 87, Symbols = 79;
        public const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-+";

        /// <summary>Costas arrays of the normal submode (the same array three times) and of all the others.</summary>
        public static readonly int[][] CostasOriginal = { new[] { 4, 2, 5, 6, 1, 3, 0 }, new[] { 4, 2, 5, 6, 1, 3, 0 }, new[] { 4, 2, 5, 6, 1, 3, 0 } };
        public static readonly int[][] CostasModified = { new[] { 0, 6, 2, 3, 5, 4, 1 }, new[] { 1, 5, 0, 2, 3, 6, 4 }, new[] { 2, 5, 0, 6, 4, 1, 3 } };

        private static readonly bool[][] Generator = BuildGenerator();
        /// <summary>For every codeword bit the checks it takes part in, and for every check the bits it sums.</summary>
        internal static readonly int[][] CheckBits = Js8Tables.Checks;
        internal static readonly int[][] BitChecks = BuildBitChecks();

        private static bool[][] BuildGenerator()
        {
            var g = new bool[M][];
            for (var i = 0; i < M; i++)
            {
                g[i] = new bool[K]; var row = Js8Tables.GeneratorRows[i];
                for (var c = 0; c < K; c++) g[i][c] = ((Convert.ToInt32(row[c / 4].ToString(), 16) >> (3 - c % 4)) & 1) != 0;
            }
            return g;
        }

        private static int[][] BuildBitChecks()
        {
            var lists = new List<int>[N]; for (var i = 0; i < N; i++) lists[i] = new List<int>();
            for (var c = 0; c < CheckBits.Length; c++) foreach (var b in CheckBits[c]) lists[b].Add(c);
            var r = new int[N][]; for (var i = 0; i < N; i++) r[i] = lists[i].ToArray();
            return r;
        }

        /// <summary>Value of a frame character (0..63), or -1.</summary>
        public static int CharValue(char c) => Alphabet.IndexOf(c);

        /// <summary>CRC-12 (polynomial 0xC06, shifted through all the bytes including the zeroed CRC field, result xor 42) of 11 bytes whose CRC bits are zero.</summary>
        public static int Crc12(byte[] bytes)
        {
            var rem = 0;
            foreach (var b in bytes)
                for (var i = 7; i >= 0; i--)
                {
                    var high = (rem & 0x800) != 0;
                    rem = ((rem << 1) | ((b >> i) & 1)) & 0xFFF;
                    if (high) rem ^= 0xC06;
                }
            return rem ^ 42;
        }

        /// <summary>The 87 message bits of a frame (12 characters) with its type (0..7) and CRC; null if a character is not in the alphabet.</summary>
        public static byte[]? MessageBits(string frame, int type)
        {
            if (frame.Length != 12) return null;
            var bytes = new byte[11];
            for (int i = 0, j = 0; i < 12; i += 4, j += 3)
            {
                int a = CharValue(frame[i]), b = CharValue(frame[i + 1]), c = CharValue(frame[i + 2]), d = CharValue(frame[i + 3]);
                if (a < 0 || b < 0 || c < 0 || d < 0) return null;
                var words = (a << 18) | (b << 12) | (c << 6) | d;
                bytes[j] = (byte)(words >> 16); bytes[j + 1] = (byte)(words >> 8); bytes[j + 2] = (byte)words;
            }
            bytes[9] = (byte)((type & 7) << 5);
            var crc = Crc12(bytes);
            bytes[9] |= (byte)((crc >> 7) & 0x1F); bytes[10] = (byte)((crc & 0x7F) << 1);
            var bits = new byte[K];
            for (var i = 0; i < K; i++) bits[i] = (byte)((bytes[i / 8] >> (7 - i % 8)) & 1);
            return bits;
        }

        /// <summary>The 174 codeword bits: 87 parity bits, then the 87 message bits.</summary>
        public static byte[] Encode(byte[] message)
        {
            var cw = new byte[N];
            for (var i = 0; i < M; i++)
            {
                var p = 0; for (var j = 0; j < K; j++) if (Generator[i][j] && message[j] != 0) p ^= 1;
                cw[i] = (byte)p;
            }
            Array.Copy(message, 0, cw, M, K);
            return cw;
        }

        /// <summary>The 79 tone numbers (0..7) of a frame; the Costas arrays are chosen by <paramref name="costas"/>.</summary>
        public static int[]? Tones(string frame, int type, int[][] costas)
        {
            var msg = MessageBits(frame, type); if (msg == null) return null;
            var cw = Encode(msg); var t = new int[Symbols];
            for (var a = 0; a < 3; a++) for (var m = 0; m < 7; m++) t[36 * a + m] = costas[a][m];
            for (var s = 0; s < 29; s++)
            {
                t[7 + s] = (cw[3 * s] << 2) | (cw[3 * s + 1] << 1) | cw[3 * s + 2];                    // parity symbols
                t[43 + s] = (cw[M + 3 * s] << 2) | (cw[M + 3 * s + 1] << 1) | cw[M + 3 * s + 2];     // message symbols
            }
            return t;
        }

        /// <summary>Number of parity checks a 174 bit word fails (0 = a codeword).</summary>
        public static int Check(byte[] cw)
        {
            var bad = 0;
            foreach (var row in CheckBits) { var x = 0; foreach (var b in row) x ^= cw[b]; bad += x; }
            return bad;
        }

        /// <summary>Reads the frame (12 characters) and type out of a decoded 174 bit codeword; null if the CRC does not match.</summary>
        public static (string Frame, int Type)? Extract(byte[] cw)
        {
            var bits = new byte[K]; Array.Copy(cw, M, bits, 0, K);
            var bytes = new byte[11];
            for (var i = 0; i < K; i++) if (bits[i] != 0) bytes[i / 8] |= (byte)(1 << (7 - i % 8));
            var crc = ((bytes[9] & 0x1F) << 7) | (bytes[10] >> 1);
            bytes[9] &= 0xE0; bytes[10] = 0;
            if (crc != Crc12(bytes)) return null;
            var sb = new StringBuilder(12);
            for (var i = 0; i < 12; i++)
            {
                var w = 0; for (var k = 0; k < 6; k++) w = (w << 1) | bits[6 * i + k];
                sb.Append(Alphabet[w]);
            }
            var type = (bits[72] << 2) | (bits[73] << 1) | bits[74];
            return (sb.ToString(), type);
        }

        private static float Tanh(float x)
        {
            if (x < -4.97f) return -1f; if (x > 4.97f) return 1f;
            var x2 = x * x; var a = x * (945f + x2 * (105f + x2)); var b = 945f + x2 * (420f + x2 * 15f); return a / b;
        }
        private static float Atanh(float x)
        {
            var x2 = x * x; var a = x * (945f + x2 * (-735f + x2 * 64f)); var b = 945f + x2 * (-1050f + x2 * 225f); return a / b;
        }

        /// <summary>
        /// Belief propagation (sum-product) on the log-likelihood ratios (positive = the bit is 1). Returns the hard decisions in <paramref name="plain"/> and the fewest parity checks
        /// that failed in any iteration (0 = a codeword).
        /// </summary>
        public static int BpDecode(float[] llr, int maxIter, byte[] plain, float[]? totals = null)
        {
            // message from check c to bit position e of its list, and from bit b to its checks: indexed by (check, position) and (bit, position)
            var toBit = new float[N][]; for (var b = 0; b < N; b++) toBit[b] = new float[BitChecks[b].Length];
            var toChk = new float[M][]; for (var c = 0; c < M; c++) toChk[c] = new float[CheckBits[c].Length];
            var minErr = M;
            for (var iter = 0; iter < maxIter; iter++)
            {
                var sum = 0;
                for (var b = 0; b < N; b++)
                {
                    var t = llr[b]; foreach (var v in toBit[b]) t += v;
                    if (totals != null) totals[b] = t;
                    plain[b] = (byte)(t > 0 ? 1 : 0); sum += plain[b];
                }
                if (sum == 0) break;
                var errors = Check(plain);
                if (errors < minErr) { minErr = errors; if (errors == 0) break; }
                for (var c = 0; c < M; c++)
                {
                    var bits = CheckBits[c];
                    for (var e = 0; e < bits.Length; e++)
                    {
                        var b = bits[e]; var t = llr[b]; var bc = BitChecks[b];
                        for (var k = 0; k < bc.Length; k++) if (bc[k] != c) t += toBit[b][k];
                        toChk[c][e] = Tanh(-t / 2);
                    }
                }
                for (var b = 0; b < N; b++)
                {
                    var bc = BitChecks[b];
                    for (var k = 0; k < bc.Length; k++)
                    {
                        var c = bc[k]; var t = 1f; var bits = CheckBits[c];
                        for (var e = 0; e < bits.Length; e++) if (bits[e] != b) t *= toChk[c][e];
                        toBit[b][k] = -2 * Atanh(t);
                    }
                }
            }
            return minErr;
        }
    }
}
