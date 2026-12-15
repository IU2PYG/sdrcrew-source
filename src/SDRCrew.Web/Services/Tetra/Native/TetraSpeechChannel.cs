using System;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>
    /// Channel coding of the full-slot speech traffic channel (TCH/S), written from ETSI EN 300 395-2 clause 5.5 (and EN 300 392-2 clause 8.3.1.3.6): the two 137-bit speech frames of a slot
    /// are re-ordered by sensitivity class (table 5), protected by a CRC on the most sensitive class and by a 16-state convolutional code on the two most sensitive classes, matrix-interleaved
    /// and scrambled. This class only deals with bits; the speech decoder (ACELP) that turns the 137 bits into sound is a separate step.
    /// </summary>
    public static class TetraSpeechChannel
    {
        // Table 5: for type-2 bit number 1..274, speech bit number B (1..137) * 2 + (0 for frame A, 1 for frame B)
        private static readonly int[] Order =
        {
            70,71,72,73,74,75,76,77,78,79,80,81,82,83,84,85,86,87,94,95,
            96,97,112,113,122,123,124,125,126,127,128,129,130,131,132,133,134,135,136,137,
            138,139,140,141,148,149,150,151,166,167,176,177,178,179,180,181,182,183,184,185,
            186,187,188,189,190,191,192,193,194,195,202,203,204,205,220,221,230,231,232,233,
            234,235,236,237,238,239,240,241,242,243,244,245,246,247,248,249,256,257,258,259,
            274,275,116,117,170,171,224,225,108,109,162,163,216,217,270,271,100,101,154,155,
            208,209,262,263,90,91,144,145,198,199,252,253,110,111,164,165,218,219,272,273,
            10,11,26,27,68,69,16,17,32,33,34,35,44,45,46,47,48,49,50,51,
            52,53,12,13,28,29,14,15,30,31,120,121,174,175,228,229,92,93,146,147,
            200,201,254,255,88,89,142,143,196,197,250,251,66,67,98,99,152,153,206,207,
            260,261,118,119,172,173,226,227,114,115,168,169,222,223,36,37,38,39,40,41,
            42,43,62,63,64,65,106,107,160,161,214,215,268,269,2,3,4,5,6,7,
            8,9,18,19,20,21,22,23,24,25,54,55,56,57,58,59,60,61,104,105,
            158,159,212,213,266,267,102,103,156,157,210,211,264,265,
        };

        private const int Class0 = 102, Class1End = 214, Class2End = 282, Type2Bits = 286;

        // mother code of rate 1/3 (5.4.3.1): G1 = 1+D+D^2+D^3+D^4, G2 = 1+D+D^3+D^4, G3 = 1+D^2+D^4 (bit j of the mask = delay j)
        private static readonly int[] Gen = { 0b11111, 0b11011, 0b10101 };
        private static int Parity(int x) { x ^= x >> 4; x ^= x >> 2; x ^= x >> 1; return x & 1; }
        private static int Mother(int u, int state) { var reg = (state << 1) | u; var o = 0; for (var i = 0; i < 3; i++) o |= Parity(reg & Gen[i]) << i; return o; }

        private static readonly int[] Punct1 = { 1, 2, 4 };                         // class 1: rate 8/12, Period 6
        private static readonly int[] Punct2 = { 1, 2, 3, 4, 5, 7, 8, 10, 11 };     // class 2 (with parity and tail): rate 8/18, Period 12

        /// <summary>Index (into the 3*184 mother-code bits, 0-based) of every transmitted coded bit, in transmission order: class 1 then class 2.</summary>
        private static readonly int[] Kept = BuildKept();
        private static int[] BuildKept()
        {
            var list = new System.Collections.Generic.List<int>();
            for (var g = 0; g < 56; g++) foreach (var p in Punct1) list.Add(6 * g + p - 1);                    // class 1: 112 inputs = 56 groups of 2 inputs (6 mother bits)
            for (var g = 0; g < 18; g++) foreach (var p in Punct2) list.Add(3 * 112 + 12 * g + p - 1);          // class 2: 72 inputs = 18 groups of 4 inputs (12 mother bits)
            return list.ToArray();
        }

        private static byte[] Crc(ReadOnlySpan<byte> c2)
        {
            // G(X) = 1 + X^3 + X^7; F(X) = X^7 I(X) mod G(X) with I(X) = C1(1) + C1(2) X + ...; b8 = overall parity of the 60 bits and the 7 CRC bits
            var reg = new int[7];                                // remainder coefficients f(0..6)
            for (var i = c2.Length - 1; i >= 0; i--)             // highest power first: C1(K1) is the coefficient of X^(K1-1)
            {
                var fb = c2[i] ^ reg[6];
                for (var k = 6; k > 0; k--) reg[k] = reg[k - 1];
                reg[0] = 0;
                if (fb != 0) { reg[0] ^= 1; reg[3] ^= 1; }       // X^7 = 1 + X^3 (mod G)
            }
            var o = new byte[8]; var sum = 0;
            for (var k = 0; k < 7; k++) { o[k] = (byte)reg[k]; sum ^= reg[k]; }
            foreach (var b in c2) sum ^= b;
            o[7] = (byte)sum;
            return o;
        }

        /// <summary>The 432 transmitted (scrambled) bits of a slot from two speech frames of 137 bits each (index 0 = bit B1).</summary>
        public static byte[] Encode(ReadOnlySpan<byte> frameA, ReadOnlySpan<byte> frameB, ReadOnlySpan<byte> e)
        {
            var t2 = new byte[Type2Bits];
            for (var p = 0; p < 274; p++) { var v = Order[p]; t2[p] = (v & 1) == 0 ? frameA[(v >> 1) - 1] : frameB[(v >> 1) - 1]; }
            var par = Crc(t2.AsSpan(Class1End, 60)); par.CopyTo(t2, 274);          // parity bits follow the 60 class-2 bits; 4 tail bits stay zero
            var mother = new byte[3 * 184]; var state = 0;
            for (var k = 0; k < 184; k++) { var u = t2[Class0 + k]; var o = Mother(u, state); for (var i = 0; i < 3; i++) mother[3 * k + i] = (byte)((o >> i) & 1); state = ((state << 1) | u) & 0xF; }
            var t3 = new byte[432]; Array.Copy(t2, 0, t3, 0, Class0);
            for (var j = 0; j < Kept.Length; j++) t3[Class0 + j] = mother[Kept[j]];
            var t4 = new byte[432];
            for (var i = 1; i <= 18; i++) for (var j = 1; j <= 24; j++) t4[(i - 1) * 24 + j - 1] = t3[(j - 1) * 18 + i - 1];
            return TetraChannelCoding.Scramble(t4, e);
        }

        /// <summary>Decodes the 432 received bits of a slot (block 1 then block 2). Returns the two speech frames (137 bits each) and whether the CRC of the most sensitive class agrees.</summary>
        public static (byte[] a, byte[] b, bool crcOk, int errors) Decode(ReadOnlySpan<byte> rx432, ReadOnlySpan<byte> e)
        {
            var t4 = TetraChannelCoding.Scramble(rx432, e); var t3 = new byte[432];
            for (var i = 1; i <= 18; i++) for (var j = 1; j <= 24; j++) t3[(j - 1) * 18 + i - 1] = t4[(i - 1) * 24 + j - 1];
            var rx = new sbyte[3 * 184]; for (var i = 0; i < rx.Length; i++) rx[i] = -1;
            for (var j = 0; j < Kept.Length; j++) rx[Kept[j]] = (sbyte)t3[Class0 + j];

            const int S = 16; var inf = int.MaxValue / 4; var metric = new int[S]; var next = new int[S];
            for (var s = 1; s < S; s++) metric[s] = inf;
            var from = new byte[184, S]; var bit = new byte[184, S];
            for (var k = 0; k < 184; k++)
            {
                for (var s = 0; s < S; s++) next[s] = inf;
                for (var s = 0; s < S; s++)
                {
                    if (metric[s] >= inf) continue;
                    for (var u = 0; u < 2; u++)
                    {
                        var o = Mother(u, s); var d = 0;
                        for (var i = 0; i < 3; i++) { var r = rx[3 * k + i]; if (r >= 0 && r != ((o >> i) & 1)) d++; }
                        var ns = ((s << 1) | u) & 0xF; var m = metric[s] + d;
                        if (m < next[ns]) { next[ns] = m; from[k, ns] = (byte)s; bit[k, ns] = (byte)u; }
                    }
                }
                (metric, next) = (next, metric);
            }
            var errors = metric[0]; var t2 = new byte[Type2Bits]; Array.Copy(t3, 0, t2, 0, Class0);
            var st = 0; for (var k = 183; k >= 0; k--) { t2[Class0 + k] = bit[k, st]; st = from[k, st]; }
            var crc = Crc(t2.AsSpan(Class1End, 60)); var ok = true;
            for (var i = 0; i < 8; i++) if (crc[i] != t2[274 + i]) ok = false;
            var a = new byte[137]; var b = new byte[137];
            for (var p = 0; p < 274; p++) { var v = Order[p]; if ((v & 1) == 0) a[(v >> 1) - 1] = t2[p]; else b[(v >> 1) - 1] = t2[p]; }
            return (a, b, ok, errors);
        }
    }
}
