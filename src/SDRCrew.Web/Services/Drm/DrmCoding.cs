using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>
    /// Channel decoding blocks of DRM (ES 201 980 clause 7): the rate 1/4 convolutional mother code with its puncturing, the bit interleaver, energy dispersal and the CRCs.
    /// Written from the structure of Dream's MLC modules (GPL-2.0-or-later) and the standard; the constants come from <see cref="DrmMlcTables"/>.
    /// </summary>
    internal static class DrmCoding
    {
        // puncturing pattern types: which of the four generator outputs are sent in one step
        private static readonly int[][] TypeGens = { Array.Empty<int>(), new[] { 0, 1, 2, 3 }, new[] { 0, 1, 2 }, new[] { 0, 1 }, new[] { 0 }, new[] { 0, 2 } };   // index = PP_TYPE_xxxx (0 unused)

        /// <summary>Bit interleaver permutation of the standard (7.3.3 and 7.6): t0 = 13 or 21.</summary>
        public static int[] InterleaverTable(int size, int t0)
        {
            var tab = new int[size]; var s = 1; while (s < size) s <<= 1;
            var q = s / 4 - 1; tab[0] = 0;
            for (var i = 1; i < size; i++)
            {
                tab[i] = (t0 * tab[i - 1] + q) % s;
                while (tab[i] >= size) tab[i] = (t0 * tab[i] + q) % s;
            }
            return tab;
        }

        /// <summary>The puncturing pattern type of every input step (including the 6 tail steps): ChannelCode::GenPuncPatTable of Dream.</summary>
        public static int[] PunctureSteps(int numBitsA, int numBitsB, int patA, int patB, bool fac, int n1, int n2, int level, int scheme = 0)
        {
            var numOut = numBitsA + numBitsB; var total = numOut + 6; var res = new int[total];
            int l0, l1;
            switch (scheme) { case 1: l0 = n1 + n2; l1 = n2; break; case 2: l0 = 2 * (n1 + n2); l1 = 2 * n2; break; default: l0 = 2 * n2; l1 = 2 * n2; break; }
            var plen = DrmMlcTables.PuncturingPatterns[patB][1];
            var tailPat = level == 0 ? l0 - 12 - plen * ((l0 - 12) / plen) : l1 - 12 - plen * ((l1 - 12) / plen);
            var lenA = DrmMlcTables.PuncturingPatterns[patA][0]; var lenB = DrmMlcTables.PuncturingPatterns[patB][0];
            var counter = 0;
            for (var i = 0; i < total; i++)
            {
                if (i < numBitsA) { res[i] = DrmMlcTables.PuncturingPatterns[patA][2 + counter]; counter++; if (counter == lenA) counter = 0; }
                else if (i < numOut || fac)
                {
                    if (i == numBitsA) counter = 0;
                    res[i] = DrmMlcTables.PuncturingPatterns[patB][2 + counter]; counter++; if (counter == lenB) counter = 0;
                }
                else
                {
                    if (i == numOut) counter = 0;
                    res[i] = DrmMlcTables.PunctPatTailbits[tailPat][counter]; counter++;
                }
            }
            return res;
        }

        private static readonly int[] Gen = DrmMlcTables.byGeneratorMatrix;
        private static readonly byte[] Parity = BuildParity();
        private static byte[] BuildParity() { var p = new byte[128]; for (var i = 0; i < 128; i++) { var b = 0; for (var k = 0; k < 7; k++) b ^= (i >> k) & 1; p[i] = (byte)b; } return p; }

        /// <summary>Convolutional encoder with puncturing (for tests and for re-encoding): bits in, coded bits out (numInBits + 6 tail steps).</summary>
        public static byte[] Encode(byte[] bits, int[] steps)
        {
            var o = new List<byte>(); var sr = 0;
            for (var i = 0; i < steps.Length; i++)
            {
                sr = ((sr << 1) | (i < bits.Length ? bits[i] & 1 : 0)) & 0x7F;
                foreach (var g in TypeGens[steps[i]]) o.Add(Parity[sr & Gen[g]]);
            }
            return o.ToArray();
        }

        /// <summary>
        /// Soft Viterbi decoder of the mother code with the given puncturing. <paramref name="llr"/>: one value per transmitted bit, positive = more likely 0. Returns the numSteps - 6 information bits
        /// (the encoder starts and ends in state zero) and the metric of the best path (higher = better).
        /// </summary>
        public static byte[] Viterbi(double[] llr, int[] steps, out double metric)
        {
            const int NS = 64; var n = steps.Length; var pm = new double[NS]; var np = new double[NS]; var dec = new byte[n][];
            Array.Fill(pm, double.NegativeInfinity); pm[0] = 0; var pos = 0;
            // expected output of every (previous state, input) as 4-bit word, computed once
            var outWord = new byte[NS * 2];
            for (var s = 0; s < NS; s++) for (var u = 0; u < 2; u++) { var sr = ((s << 1) | u) & 0x7F; outWord[s * 2 + u] = (byte)(Parity[sr & Gen[0]] | Parity[sr & Gen[1]] << 1 | Parity[sr & Gen[2]] << 2 | Parity[sr & Gen[3]] << 3); }
            for (var t = 0; t < n; t++)
            {
                var gens = TypeGens[steps[t]]; var v = new double[gens.Length]; for (var g = 0; g < gens.Length; g++) v[g] = pos + g < llr.Length ? llr[pos + g] : 0; pos += gens.Length;
                dec[t] = new byte[NS]; Array.Fill(np, double.NegativeInfinity);
                var lastTail = t >= n - 6;
                for (var s = 0; s < NS; s++)
                {
                    if (double.IsNegativeInfinity(pm[s])) continue;
                    for (var u = 0; u < 2; u++)
                    {
                        if (lastTail && u == 1) continue;       // the tail bits are zeros
                        var w = outWord[s * 2 + u]; double sc = pm[s];
                        for (var g = 0; g < gens.Length; g++) sc += ((w >> gens[g]) & 1) == 0 ? v[g] : -v[g];
                        var ns = ((s << 1) | u) & 0x3F;
                        if (sc > np[ns]) { np[ns] = sc; dec[t][ns] = (byte)(s >> 5); }       // which of the two predecessors (top bit of the old state)
                    }
                }
                Array.Copy(np, pm, NS);
            }
            metric = pm[0]; var bits = new byte[n]; var st = 0;
            for (var t = n - 1; t >= 0; t--) { bits[t] = (byte)(st & 1); st = (st >> 1) | (dec[t][st] << 5); }
            var res = new byte[n - 6]; Array.Copy(bits, res, n - 6); return res;
        }

        /// <summary>Energy dispersal (7.2.2): the data is XORed with a PRBS x^9 + x^5 + 1; the second part (VSPP, <paramref name="vsppBits"/> long) restarts it.</summary>
        public static void Disperse(byte[] bits, int vsppBits = 0)
        {
            uint a = ~0u, b = ~0u;
            for (var i = 0; i < bits.Length; i++)
            {
                uint bit;
                if (i < vsppBits) { bit = ((b >> 4) & 1) ^ ((b >> 8) & 1); b = (b << 1) | (bit & 1); }
                else { bit = ((a >> 4) & 1) ^ ((a >> 8) & 1); a = (a << 1) | (bit & 1); }
                bits[i] ^= (byte)bit;
            }
        }

        /// <summary>CRC of the standard (6.3.4 / 6.4.3): generator polynomial of degree 8 or 16, register preset to ones, result inverted. Returns the CRC of the first <paramref name="nBits"/> bits.</summary>
        public static uint Crc(byte[] bits, int nBits, int degree)
        {
            // G8 = x^8 + x^4 + x^3 + x^2 + 1, G16 = x^16 + x^12 + x^5 + 1: the register is fed back through bit 0 (carry-out), the mask holds the other terms
            var mask = degree == 8 ? (1u << 4) | (1u << 3) | (1u << 2) : (1u << 12) | (1u << 5); var outMask = 1u << degree; var reg = ~0u;
            for (var i = 0; i < nBits; i++)
            {
                reg <<= 1;
                if ((reg & outMask) != 0) reg |= 1;
                if (bits[i] != 0) reg ^= 1;
                if ((reg & 1) != 0) reg ^= mask;
            }
            return ~reg & (outMask - 1);
        }
    }
}
