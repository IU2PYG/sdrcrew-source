using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Hfdl.Native
{
    /// <summary>The fixed sequences and tables of the HFDL physical layer (ARINC Specification 635, section 4).</summary>
    public static class HfdlTables
    {
        public const int SymbolRate = 1800;
        public const int PreambleSymbols = 531;          // A(127) + A(127) + M1(127) + M2(15) + 9 x T(15)
        public const int FrameData = 30, FrameProbe = 15, FrameSymbols = 45;

        // the "A" sequence, 127 bits (the first 127 of 128 bits given as octets)
        private static readonly byte[] AOctets = { 0x5B, 0xBC, 0x74, 0x57, 0x03, 0xD9, 0x89, 0x39, 0xF2, 0x08, 0xD5, 0x36, 0x94, 0x2C, 0x32, 0xFE };
        public static readonly sbyte[] A = BitsToSigns(AOctets, 127);

        // the base sequence of M1 (127 bits); the transmitted M1 is a cyclic shift of it
        private const string M1Groups = "011 1011 0111 1010 0010 1100 1011 1110 0010 0000 0110 0110 1100 0111 0011 1010 1110 0001 0011 0000 0101 0101 1010 0100 1010 0111 1001 0001 1010 1000 0111 1111";
        public static readonly int[] M1Base = ParseBits(M1Groups);
        /// <summary>M1 shifts in the order 300, 600, 1200, 1800 bit/s for the 1.8 s interleaver, then the same four for the 4.2 s one.</summary>
        public static readonly int[] M1Shifts = { 72, 82, 113, 123, 61, 103, 93, 9 };

        // the 15 symbol probe sequence: 000 100 110 101 111
        public static readonly sbyte[] T = { 1, 1, 1, -1, 1, 1, -1, -1, 1, -1, 1, -1, -1, -1, -1 };

        // the scrambling sequence, 120 bits, applied (as a 180 degree turn) to data symbols only
        private static readonly byte[] ScrOctets = { 0x13, 0x1B, 0xC4, 0x25, 0x0F, 0x8C, 0x15, 0xEF, 0xCD, 0x6A, 0xEC, 0x99, 0x6E, 0x23, 0x68 };
        public static readonly byte[] Scrambler = ParseOctetBits(ScrOctets, 120);

        public static readonly int[] BitRates = { 300, 600, 1200, 1800 };

        private static sbyte[] BitsToSigns(byte[] octets, int n) { var r = new sbyte[n]; for (var i = 0; i < n; i++) r[i] = (octets[i / 8] >> (7 - i % 8) & 1) == 0 ? (sbyte)1 : (sbyte)-1; return r; }
        private static byte[] ParseOctetBits(byte[] octets, int n) { var r = new byte[n]; for (var i = 0; i < n; i++) r[i] = (byte)(octets[i / 8] >> (7 - i % 8) & 1); return r; }
        private static int[] ParseBits(string s) { var l = new List<int>(); foreach (var c in s) if (c is '0' or '1') l.Add(c - '0'); return l.ToArray(); }

        /// <summary>The 127 symbols of M1 for a shift (+1 for bit 0, -1 for bit 1); <paramref name="left"/> picks the direction of the cyclic shift.</summary>
        public static sbyte[] M1(int shift, bool left)
        {
            var r = new sbyte[127];
            for (var i = 0; i < 127; i++) r[i] = M1Base[left ? (i + shift) % 127 : ((i - shift) % 127 + 127) % 127] == 0 ? (sbyte)1 : (sbyte)-1;
            return r;
        }
    }

    /// <summary>Rate 1/2, constraint length 7 convolutional code (generators 133 and 171 octal) with a soft decision Viterbi decoder.</summary>
    public static class HfdlViterbi
    {
        // taps with the newest bit in the least significant position (the octal generators written backwards)
        private static int Rev7(int v) { var r = 0; for (var i = 0; i < 7; i++) if ((v >> i & 1) != 0) r |= 1 << (6 - i); return r; }
        private static readonly int PolyA = Rev7(Convert.ToInt32("133", 8)), PolyB = Rev7(Convert.ToInt32("171", 8));

        public static byte[] Encode(byte[] bits, bool invertB = false)
        {
            var reg = 0; var o = new byte[bits.Length * 2];
            for (var i = 0; i < bits.Length; i++)
            {
                reg = ((reg << 1) | bits[i]) & 0x7F;
                o[2 * i] = (byte)(System.Numerics.BitOperations.PopCount((uint)(reg & PolyA)) & 1);
                o[2 * i + 1] = (byte)((System.Numerics.BitOperations.PopCount((uint)(reg & PolyB)) & 1) ^ (invertB ? 1 : 0));
            }
            return o;
        }

        /// <summary>Soft values: positive means a 0 chip, negative a 1 chip. Two values per information bit. Returns the information bits.</summary>
        public static byte[] Decode(float[] soft, bool invertB, out float pathMetric)
        {
            var n = soft.Length / 2; const int S = 64;
            var metric = new float[S]; var next = new float[S];
            for (var s = 1; s < S; s++) metric[s] = -1e9f;
            var back = new byte[n * S];
            var outA = new int[S * 2]; var outB = new int[S * 2];
            for (var s = 0; s < S; s++)
                for (var b = 0; b < 2; b++)
                {
                    var reg = ((s << 1) | b) & 0x7F;
                    outA[s * 2 + b] = System.Numerics.BitOperations.PopCount((uint)(reg & PolyA)) & 1;
                    outB[s * 2 + b] = (System.Numerics.BitOperations.PopCount((uint)(reg & PolyB)) & 1) ^ (invertB ? 1 : 0);
                }
            for (var i = 0; i < n; i++)
            {
                var sa = soft[2 * i]; var sb = soft[2 * i + 1];
                for (var s = 0; s < S; s++) next[s] = -1e30f;
                for (var s = 0; s < S; s++)
                {
                    var m = metric[s]; if (m < -1e8f) continue;
                    for (var b = 0; b < 2; b++)
                    {
                        var idx = s * 2 + b; var ns = ((s << 1) | b) & 63;
                        var cand = m + (outA[idx] == 0 ? sa : -sa) + (outB[idx] == 0 ? sb : -sb);
                        if (cand > next[ns]) { next[ns] = cand; back[i * S + ns] = (byte)((s >> 5) & 1 | (b << 1)); }
                    }
                }
                (metric, next) = (next, metric);
            }
            var best = 0; for (var s = 1; s < S; s++) if (metric[s] > metric[best]) best = s;
            pathMetric = metric[best];
            var bits = new byte[n]; var st = best;
            for (var i = n - 1; i >= 0; i--)
            {
                var bk = back[i * S + st]; bits[i] = (byte)((bk >> 1) & 1);
                st = (st >> 1) | ((bk & 1) << 5);
            }
            return bits;
        }
    }

    /// <summary>CRC-16 of the HFDL link layer: CCITT (X.25) polynomial, initial value 0xFFFF, final complement; sent least significant octet first.</summary>
    public static class HfdlCrc
    {
        public static ushort Compute(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFF;
            foreach (var b in data) { crc ^= b; for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1; }
            return (ushort)(~crc & 0xFFFF);
        }
        public static bool Check(ReadOnlySpan<byte> dataWithFcs) => dataWithFcs.Length > 2 && Compute(dataWithFcs[..^2]) == (dataWithFcs[^2] | dataWithFcs[^1] << 8);
    }
}
