using System;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Yaesu System Fusion (YSF) channel coding, receive side: extended Golay (24,12) of the FICH, the rate 1/2 constraint length 5 convolutional code (the same one NXDN uses),
    /// the CRC-CCITT, the bit interleavers and the whitening sequence of the data channels. Written from the public bit-level description of the air interface
    /// (the structure was cross-checked against open implementations, no code was copied) and verified on a real recording.
    /// </summary>
    public static class YsfFec
    {
        public static readonly byte[] SyncBytes = { 0xD4, 0x71, 0xC9, 0x63, 0x4D };
        public static readonly byte[] Whitening = { 0x93, 0xD7, 0x51, 0x21, 0x9C, 0x2F, 0x6C, 0xD0, 0xEF, 0x0F, 0xF8, 0x3D, 0xF1, 0x73, 0x20, 0x94, 0xED, 0x1E, 0x7C, 0xD8 };

        /// <summary>The two bits of every coded pair are at positions n and n + 1, with n = 2 * row + 40 * column of a table with <paramref name="cols"/> columns and 20 rows (read row by row).</summary>
        public static int[] PairInterleave(int cols) { var t = new int[20 * cols]; var k = 0; for (var r = 0; r < 20; r++) for (var c = 0; c < cols; c++) t[k++] = 2 * r + 40 * c; return t; }
        public static readonly int[] Fich = PairInterleave(5), Dch1 = PairInterleave(9), Dch2 = PairInterleave(5);

        /// <summary>Voice channel of the "voice/data 2" mode: 104 bits interleaved as a table of 26 columns by 4 rows (bits, not dibits).</summary>
        public static int VchInterleave(int i) => i / 26 + 4 * (i % 26);

        // ---- extended Golay (24,12): 12 information bits in front, 11 parity bits, one overall parity bit
        private static int GolayParity(int data12)
        {
            var expected = 0; var mask = 0x400000; var block = data12 << 11;
            for (var i = 0; i < 12; i++) { if ((block & mask) != 0) expected ^= MbeTables.GolayGenerator[i]; mask >>= 1; }
            return expected;
        }
        public static int GolayEncode24(int data12)
        {
            var w23 = (data12 << 11) | (GolayParity(data12) & 0x7FF);
            var p = System.Numerics.BitOperations.PopCount((uint)w23) & 1;
            return (w23 << 1) | p;
        }
        /// <summary>Corrects a 24-bit word (up to three wrong bits) and returns the 12 information bits, or -1 when it is not a valid word.</summary>
        public static int GolayDecode24(int word24)
        {
            var w23 = word24 >> 1;
            var syndrome = GolayParity(w23 >> 11) ^ (w23 & 0x7FF);
            var data = (w23 >> 11) ^ MbeTables.GolayMatrix[syndrome];
            var re = GolayEncode24(data);
            var diff = System.Numerics.BitOperations.PopCount((uint)(re ^ word24));
            return diff <= 3 ? data : -1;
        }

        // ---- CRC-CCITT as used by the control and data channels: polynomial 0x1021, initial value 0, result inverted, stored most significant byte first after the data
        public static int Crc16(byte[] b, int len)
        {
            var reg = 0;
            for (var i = 0; i < len; i++) { reg ^= b[i] << 8; for (var k = 0; k < 8; k++) reg = (reg & 0x8000) != 0 ? ((reg << 1) ^ 0x1021) & 0xFFFF : (reg << 1) & 0xFFFF; }
            return reg ^ 0xFFFF;
        }
        public static bool CrcOk(byte[] b, int total) => Crc16(b, total - 2) == ((b[total - 2] << 8) | b[total - 1]);

        // ---- convolutional code (K = 5): g1 = d + d3 + d4, g2 = d + d1 + d2 + d4 (d1 is the previous bit), 4 zero tail bits
        public static byte[] ConvEncode(byte[] bits)
        {
            int d1 = 0, d2 = 0, d3 = 0, d4 = 0; var o = new byte[bits.Length * 2];
            for (var i = 0; i < bits.Length; i++)
            {
                var d = bits[i]; o[2 * i] = (byte)(d ^ d3 ^ d4); o[2 * i + 1] = (byte)(d ^ d1 ^ d2 ^ d4);
                d4 = d3; d3 = d2; d2 = d1; d1 = d;
            }
            return o;
        }

        /// <summary>Hard decision Viterbi decoder: <paramref name="coded"/> has two bits per step, the encoder starts and ends in state 0. Returns the decoded bits (all steps) and the path cost.</summary>
        public static byte[] ConvDecode(byte[] coded, out int cost)
        {
            var n = coded.Length / 2; const int inf = 1 << 20;
            var pm = new int[16]; for (var s = 1; s < 16; s++) pm[s] = inf;
            var back = new byte[n, 16]; var inb = new byte[n, 16];
            for (var k = 0; k < n; k++)
            {
                var np = new int[16]; Array.Fill(np, inf);
                for (var s = 0; s < 16; s++)
                {
                    if (pm[s] >= inf) continue;
                    int d1 = (s >> 3) & 1, d2 = (s >> 2) & 1, d3 = (s >> 1) & 1, d4 = s & 1;
                    for (var d = 0; d < 2; d++)
                    {
                        var g1 = d ^ d3 ^ d4; var g2 = d ^ d1 ^ d2 ^ d4;
                        var c = pm[s] + (g1 != coded[2 * k] ? 1 : 0) + (g2 != coded[2 * k + 1] ? 1 : 0);
                        var ns = (d << 3) | (s >> 1);
                        if (c < np[ns]) { np[ns] = c; back[k, ns] = (byte)s; inb[k, ns] = (byte)d; }
                    }
                }
                pm = np;
            }
            cost = pm[0]; var o = new byte[n]; var st = 0;
            for (var k = n - 1; k >= 0; k--) { o[k] = inb[k, st]; st = back[k, st]; }
            return o;
        }

        public static byte[] ToBytes(byte[] bits, int at, int len) { var r = new byte[(len + 7) / 8]; for (var i = 0; i < len; i++) r[i >> 3] |= (byte)(bits[at + i] << (7 - (i & 7))); return r; }
        public static byte[] FromBytes(byte[] b, int len) { var r = new byte[len]; for (var i = 0; i < len; i++) r[i] = (byte)((b[i >> 3] >> (7 - (i & 7))) & 1); return r; }
    }

    public sealed partial class AmbePlus2Decoder
    {
        /// <summary>Synthesises one frame from the 49 decoded parameter bits (the form the AMBE+2 stage works on), when the channel coding was removed elsewhere.</summary>
        public short[] DecodeParameterBits(byte[] d49, int errors) { LastErrors = errors; return Process(d49, errors); }
    }
}
