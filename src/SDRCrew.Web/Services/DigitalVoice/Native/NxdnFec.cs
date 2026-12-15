using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// NXDN channel coding (receive side), written from the public bit-level facts of the air interface: frame scrambler, LICH, rate 1/2 K=5 convolutional code with puncturing,
    /// block interleavers and the CRC-6/-12/-15 of SACCH, FACCH1 and UDCH. Frame = 384 bits: sync word 20, LICH 16, SACCH 60, then FACCH1 2x144 / voice 4x72 or UDCH 348.
    /// </summary>
    public static class NxdnFec
    {
        public const int FrameBits = 384, SyncBits = 20;

        /// <summary>Frame scrambler: 9-bit LFSR (seed 0xE4, taps 0 and 4); XOR on the first bit of dibits 10..191 (bit 20 + 2k).</summary>
        private static readonly byte[] Pn = BuildPn();
        private static byte[] BuildPn()
        {
            var pn = new byte[182]; var s = 0xE4;
            for (var k = 0; k < pn.Length; k++) { pn[k] = (byte)(s & 1); var fb = (s ^ (s >> 4)) & 1; s = (s >> 1) | (fb << 8); }
            return pn;
        }

        /// <summary>Removes the scrambling from a 384-bit frame (in place; the sync word and the second bit of each dibit are not scrambled).</summary>
        public static void Descramble(byte[] bits)
        {
            for (var k = 0; k < Pn.Length; k++) bits[20 + 2 * k] ^= Pn[k];
        }

        /// <summary>LICH: bit i (MSB first) is the first bit of dibit 10+i. Returns the 8-bit value and whether the parity bit fits (even parity over the 4 upper bits).</summary>
        public static int Lich(byte[] descrambled, out bool parityOk)
        {
            var v = 0; for (var i = 0; i < 8; i++) v = (v << 1) | descrambled[20 + 2 * i];
            var p = ((v >> 7) ^ (v >> 6) ^ (v >> 5) ^ (v >> 4)) & 1; parityOk = p == (v & 1);
            return v;
        }

        // ---- interleavers (logical index -> on-air offset from the field start) and puncturing (coded index removed)
        private static int[] Interleave(int rows, int cols) { var t = new int[rows * cols]; for (var i = 0; i < t.Length; i++) t[i] = rows * (i % cols) + i / cols; return t; }
        public static readonly int[] SacchInterleave = Interleave(5, 12), Facch1Interleave = Interleave(9, 16), UdchInterleave = Interleave(29, 12);
        private static bool[] Punct(int codedLen, Func<int, bool> removed) { var r = new bool[codedLen]; for (var i = 0; i < codedLen; i++) r[i] = removed(i); return r; }
        public static readonly bool[] SacchPunct = Punct(72, i => i % 6 == 5), Facch1Punct = Punct(192, i => i % 4 == 1);
        public static readonly bool[] UdchPunct = Punct(406, i => { var m = i % 14; return m == 3 || m == 11; });

        /// <summary>Decodes a punctured, interleaved convolutional field. <paramref name="infoLen"/> includes the CRC; 4 tail bits follow. Returns the info bits or null.</summary>
        public static byte[]? DecodeField(byte[] frame, int start, int[] interleave, bool[] punct, int infoLen, out int errors)
        {
            var n = infoLen + 4; var coded = new int[2 * n]; var p = 0; errors = 0;
            for (var i = 0; i < coded.Length; i++) coded[i] = punct[i] ? -1 : frame[start + interleave[p++]];
            return Viterbi(coded, n, infoLen, out errors);
        }

        // rate 1/2, K = 5: g1 = d ^ d3 ^ d4, g2 = d ^ d1 ^ d2 ^ d4 (d1 = previous bit); state bit0 = d1 ... bit3 = d4
        private static byte[]? Viterbi(int[] coded, int n, int infoLen, out int errors)
        {
            const int NS = 16; var cost = new int[NS]; var next = new int[NS]; var from = new byte[n, NS]; var inBit = new byte[n, NS];
            Array.Fill(cost, 1 << 20); cost[0] = 0;
            for (var k = 0; k < n; k++)
            {
                Array.Fill(next, 1 << 20);
                for (var s = 0; s < NS; s++)
                {
                    if (cost[s] >= 1 << 20) continue;
                    for (var d = 0; d < 2; d++)
                    {
                        var d1 = s & 1; var d2 = (s >> 1) & 1; var d3 = (s >> 2) & 1; var d4 = (s >> 3) & 1;
                        var g1 = d ^ d3 ^ d4; var g2 = d ^ d1 ^ d2 ^ d4;
                        var c = cost[s]; if (coded[2 * k] >= 0 && coded[2 * k] != g1) c++; if (coded[2 * k + 1] >= 0 && coded[2 * k + 1] != g2) c++;
                        var ns = ((s << 1) | d) & 15;
                        if (c < next[ns]) { next[ns] = c; from[k, ns] = (byte)s; inBit[k, ns] = (byte)d; }
                    }
                }
                Array.Copy(next, cost, NS);
            }
            errors = cost[0]; if (cost[0] >= 1 << 20) return null;
            var bits = new byte[n]; var st = 0;
            for (var k = n - 1; k >= 0; k--) { bits[k] = inBit[k, st]; st = from[k, st]; }
            return bits.AsSpan(0, infoLen).ToArray();
        }

        // ---- CRCs: MSB first, no reflection, no final XOR; the transmitted CRC is the register after the data bits
        private static int Crc(byte[] b, int len, int width, int poly, int init)
        {
            var reg = init; var top = 1 << (width - 1); var mask = (1 << width) - 1;
            for (var i = 0; i < len; i++) { var fb = (((reg & top) != 0) ? 1 : 0) ^ b[i]; reg = (reg << 1) & mask; if (fb != 0) reg ^= poly; }
            return reg;
        }
        private static int Field(byte[] b, int at, int len) { var v = 0; for (var i = 0; i < len; i++) v = (v << 1) | b[at + i]; return v; }

        public sealed class Sacch { public int Structure, Ran; public int Fragment; public int Errors; }

        /// <summary>SACCH: 26 bits (structure 2, RAN 6, fragment 18) + CRC-6 (poly 0x27, init 0x3F).</summary>
        public static Sacch? DecodeSacch(byte[] frame)
        {
            var b = DecodeField(frame, 36, SacchInterleave, SacchPunct, 32, out var e); if (b == null) return null;
            if (Crc(b, 26, 6, 0x27, 0x3F) != Field(b, 26, 6)) return null;
            return new Sacch { Structure = Field(b, 0, 2), Ran = Field(b, 2, 6), Fragment = Field(b, 8, 18), Errors = e };
        }

        /// <summary>FACCH1 (slot 0 at bit 96, slot 1 at 240): 80 bits + CRC-12 (poly 0x80F, init 0xFFF). Returns the 10 message bytes.</summary>
        public static byte[]? DecodeFacch1(byte[] frame, int slot)
        {
            var b = DecodeField(frame, slot == 0 ? 96 : 240, Facch1Interleave, Facch1Punct, 92, out _); if (b == null) return null;
            if (Crc(b, 80, 12, 0x80F, 0xFFF) != Field(b, 80, 12)) return null;
            return ToBytes(b, 0, 80);
        }

        /// <summary>UDCH / FACCH2 (bit 36): SF 2 + RAN 6 + 176 data bits + CRC-15 (poly 0x4CC5, init 0x7FFF). Returns the 22 data bytes after SF/RAN.</summary>
        public static byte[]? DecodeUdch(byte[] frame, out int ran)
        {
            ran = 0; var b = DecodeField(frame, 36, UdchInterleave, UdchPunct, 199, out _); if (b == null) return null;
            if (Crc(b, 184, 15, 0x4CC5, 0x7FFF) != Field(b, 184, 15)) return null;
            ran = Field(b, 2, 6); return ToBytes(b, 8, 176);
        }

        public static byte[] ToBytes(byte[] bits, int at, int len) { var r = new byte[len / 8]; for (var i = 0; i < len; i++) r[i >> 3] |= (byte)(bits[at + i] << (7 - (i & 7))); return r; }
    }
}
