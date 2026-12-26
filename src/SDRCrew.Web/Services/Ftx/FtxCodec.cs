using System;

namespace SDRCrew.Web.Services.Ftx
{
    /// <summary>FT2 is FT4 at twice the speed (24 ms symbols): the same 105 symbol frame, code, Costas blocks, Gray map and scrambling.</summary>
    public enum FtxProtocol { Ft8, Ft4, Ft2, Lq8, Lq4, Lq2, Lq16 }

    /// <summary>
    /// The LQ modes (lq_lib, HB9IPH, MIT) use the FT8 frame (LQ8; LQ16 at half the speed) and the FT4 frame (LQ4; LQ2 at twice the speed) with other synchronisation arrays and other messages.
    /// </summary>
    public static class FtxProtocols
    {
        public static bool IsEight(this FtxProtocol p) => p is FtxProtocol.Ft8 or FtxProtocol.Lq8 or FtxProtocol.Lq16;
        public static bool IsLq(this FtxProtocol p) => p >= FtxProtocol.Lq8;
        public static double SymbolSeconds(this FtxProtocol p) => p switch
        {
            FtxProtocol.Ft8 or FtxProtocol.Lq8 => 0.160, FtxProtocol.Lq16 => 0.320, FtxProtocol.Ft2 or FtxProtocol.Lq2 => 0.024, _ => 0.048,
        };
        public static double SlotSeconds(this FtxProtocol p) => p switch
        {
            FtxProtocol.Ft8 or FtxProtocol.Lq8 => 15, FtxProtocol.Lq16 => 30, FtxProtocol.Ft2 or FtxProtocol.Lq2 => 3.75, _ => 7.5,
        };
        public static byte[] Costas8(this FtxProtocol p) => p.IsLq() ? FtxCodec.LqCostas8 : FtxCodec.Ft8Costas;
        public static byte[][] Costas4(this FtxProtocol p) => p.IsLq() ? FtxCodec.LqCostas4 : FtxCodec.Ft4Costas;
    }

    /// <summary>
    /// The channel code of FT8 and FT4: 77 message bits + 14 bit CRC = 91 bits, a (174,91) LDPC code, then 3 bits per tone (FT8, 8 tones, Gray coded) or 2 bits (FT4, 4 tones) between Costas
    /// synchronisation blocks. Bit arrays are one byte per bit unless stated otherwise. The parameters and the code follow the public description (Franke, Somerville, Taylor, QEX 2020) and the MIT-licensed ft8_lib.
    /// </summary>
    public static class FtxCodec
    {
        public const int N = 174, K = 91, M = 83;
        public static readonly byte[] Ft8Costas = { 3, 1, 4, 0, 6, 5, 2 };
        public static readonly byte[][] Ft4Costas = { new byte[] { 0, 1, 3, 2 }, new byte[] { 1, 0, 2, 3 }, new byte[] { 2, 3, 1, 0 }, new byte[] { 3, 2, 0, 1 } };
        public static readonly byte[] LqCostas8 = { 2, 5, 6, 1, 3, 0, 4 };
        public static readonly byte[][] LqCostas4 = { new byte[] { 1, 3, 2, 0 }, new byte[] { 3, 1, 0, 2 }, new byte[] { 0, 2, 3, 1 }, new byte[] { 2, 0, 1, 3 } };
        public static readonly byte[] Ft8Gray = { 0, 1, 3, 2, 5, 6, 4, 7 };
        public static readonly byte[] Ft4Gray = { 0, 1, 3, 2 };
        /// <summary>FT4 only: the message is XORed with this sequence before the CRC and the parity are computed, so that a CQ is not a long run of zeros.</summary>
        public static readonly byte[] Ft4Xor = { 0x4A, 0x5E, 0x89, 0xB4, 0xB0, 0x8A, 0x79, 0x55, 0xBE, 0x28 };

        /// <summary>CRC-14 (polynomial 0x2757) over <paramref name="numBits"/> bits of <paramref name="msg"/>, most significant bit first.</summary>
        public static ushort Crc14(byte[] msg, int numBits)
        {
            const int Width = 14; const uint Top = 1u << (Width - 1); uint rem = 0; var idx = 0;
            for (var i = 0; i < numBits; i++)
            {
                if (i % 8 == 0) { rem ^= (uint)msg[idx] << (Width - 8); idx++; }
                rem = (rem & Top) != 0 ? (rem << 1) ^ 0x2757u : rem << 1;
            }
            return (ushort)(rem & ((Top << 1) - 1));
        }

        /// <summary>The 14 CRC bits of a 91 bit block (12 bytes).</summary>
        public static ushort ExtractCrc(byte[] a91) => (ushort)(((a91[9] & 0x07) << 11) | (a91[10] << 3) | (a91[11] >> 5));

        /// <summary>77 payload bits (10 bytes) -> 91 bits (12 bytes): the payload, zeros up to 82 bits for the CRC, then the CRC.</summary>
        public static byte[] AddCrc(byte[] payload)
        {
            var a = new byte[12]; Array.Copy(payload, a, 10); a[9] &= 0xF8; a[10] = 0;
            var crc = Crc14(a, 96 - 14);
            a[9] |= (byte)(crc >> 11); a[10] = (byte)(crc >> 3); a[11] = (byte)(crc << 5);
            return a;
        }

        /// <summary>91 bits (12 bytes) -> 174 code bits (one byte per bit).</summary>
        public static byte[] Encode174(byte[] a91)
        {
            var cw = new byte[N];
            for (var i = 0; i < K; i++) cw[i] = (byte)((a91[i / 8] >> (7 - i % 8)) & 1);
            var g = FtxTables.Generator;
            for (var r = 0; r < M; r++)
            {
                var sum = 0;
                for (var j = 0; j < 12; j++) sum ^= System.Numerics.BitOperations.PopCount((uint)(a91[j] & g[r * 12 + j])) & 1;
                cw[K + r] = (byte)sum;
            }
            return cw;
        }

        /// <summary>The channel symbols (tone indices) of a 77 bit message: 79 for FT8, 105 for FT4.</summary>
        public static byte[] Tones(byte[] payload, FtxProtocol proto)
        {
            var p = payload;
            if (!proto.IsEight()) { p = new byte[10]; for (var i = 0; i < 10; i++) p[i] = (byte)(payload[i] ^ Ft4Xor[i]); }
            var cw = Encode174(AddCrc(p)); var bit = 0;
            if (proto.IsEight())
            {
                var costas8 = proto.Costas8(); var t = new byte[79];
                for (var i = 0; i < 79; i++)
                {
                    if (i < 7) t[i] = costas8[i]; else if (i >= 36 && i < 43) t[i] = costas8[i - 36]; else if (i >= 72) t[i] = costas8[i - 72];
                    else { var v = cw[bit] * 4 + cw[bit + 1] * 2 + cw[bit + 2]; bit += 3; t[i] = Ft8Gray[v]; }
                }
                return t;
            }
            else
            {
                var costas4 = proto.Costas4(); var t = new byte[105];
                for (var i = 0; i < 105; i++)
                {
                    if (i == 0 || i == 104) t[i] = 0;
                    else if (i >= 1 && i < 5) t[i] = costas4[0][i - 1]; else if (i >= 34 && i < 38) t[i] = costas4[1][i - 34];
                    else if (i >= 67 && i < 71) t[i] = costas4[2][i - 67]; else if (i >= 100 && i < 104) t[i] = costas4[3][i - 100];
                    else { var v = cw[bit] * 2 + cw[bit + 1]; bit += 2; t[i] = Ft4Gray[v]; }
                }
                return t;
            }
        }

        /// <summary>Number of parity checks a 174 bit word fails (0 = a codeword).</summary>
        public static int Check(byte[] bits)
        {
            var errors = 0;
            for (var m = 0; m < M; m++)
            {
                var x = 0; var rows = FtxTables.NumRows[m];
                for (var i = 0; i < rows; i++) x ^= bits[FtxTables.Nm[m * 7 + i] - 1];
                if (x != 0) errors++;
            }
            return errors;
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
        /// Belief propagation (sum-product) on the log-likelihood ratios <paramref name="llr"/> (positive = the bit is 1). Returns the hard decisions in <paramref name="plain"/> and the number of
        /// failed parity checks (0 = a codeword was found).
        /// </summary>
        public static int BpDecode(float[] llr, int maxIter, byte[] plain, float[][]? saved = null)
        {
            var tov = new float[N * 3]; var toc = new float[M * 7]; var minErr = M; float[]? zsum = null;
            for (var iter = 0; iter < maxIter; iter++)
            {
                // the total log-likelihood ratios after the first rounds of message passing: the ordered statistics decoder does better on them than on the raw ones
                // (as WSJT-X: the running sum of the totals of every iteration so far, kept for the first rounds)
                if (saved != null && iter <= saved.Length)
                {
                    zsum ??= new float[N];
                    for (var n = 0; n < N; n++) zsum[n] += llr[n] + tov[n * 3] + tov[n * 3 + 1] + tov[n * 3 + 2];
                    if (iter >= 1) Array.Copy(zsum, saved[iter - 1], N);
                }
                var sum = 0;
                for (var n = 0; n < N; n++) { plain[n] = (byte)(llr[n] + tov[n * 3] + tov[n * 3 + 1] + tov[n * 3 + 2] > 0 ? 1 : 0); sum += plain[n]; }
                if (sum == 0) break;                                         // all zeros is not allowed
                var errors = Check(plain);
                if (errors < minErr) { minErr = errors; if (errors == 0) break; }
                for (var m = 0; m < M; m++)
                    for (var ni = 0; ni < FtxTables.NumRows[m]; ni++)
                    {
                        var n = FtxTables.Nm[m * 7 + ni] - 1; var t = llr[n];
                        for (var mi = 0; mi < 3; mi++) if (FtxTables.Mn[n * 3 + mi] - 1 != m) t += tov[n * 3 + mi];
                        toc[m * 7 + ni] = Tanh(-t / 2);
                    }
                for (var n = 0; n < N; n++)
                    for (var mi = 0; mi < 3; mi++)
                    {
                        var m = FtxTables.Mn[n * 3 + mi] - 1; var t = 1f;
                        for (var ni = 0; ni < FtxTables.NumRows[m]; ni++) if (FtxTables.Nm[m * 7 + ni] - 1 != n) t *= toc[m * 7 + ni];
                        tov[n * 3 + mi] = -2 * Atanh(t);
                    }
            }
            return minErr;
        }
    }
}
