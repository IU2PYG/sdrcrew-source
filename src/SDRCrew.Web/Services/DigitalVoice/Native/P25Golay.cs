using System;
using System.Numerics;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// The extended Golay (24,12,8) code of P25 and its shortened form (18,6,8) that protects each hex word of the header word (HDU): 6 data bits and 12 parity bits.
    /// The generator is the polynomial 0xAE3 of the reference implementation used by DSD-neo (after Hank Wallace); the decoder tries the 64 possible hex words and keeps the nearest one,
    /// which corrects up to 3 bit errors (the minimum distance is 8, so the answer is unique).
    /// </summary>
    public static class P25Golay
    {
        private const int Poly = 0xAE3;

        /// <summary>The 24 bit codeword of 12 data bits: 12 data bits in the low half, 11 check bits above them, an overall parity bit on top (even parity).</summary>
        public static uint Encode24(uint data12)
        {
            var cw = data12 & 0xFFF; var c = cw;
            for (var i = 0; i < 12; i++) { if ((cw & 1) != 0) cw ^= Poly; cw >>= 1; }
            var word = (cw << 12) | c;
            if ((BitOperations.PopCount(word) & 1) != 0) word ^= 0x800000;
            return word;
        }

        /// <summary>
        /// Corrects one hex word of the header: <paramref name="bits"/> are the 6 data bits then the 12 parity bits as received (18 values 0/1), data bit j of the number is element j,
        /// parity bit j is element 6 + j. Returns the corrected 6 bit value, or -1 when more than 3 bits are wrong. <paramref name="errors"/> is the number of bits corrected.
        /// </summary>
        public static int DecodeHex6(ReadOnlySpan<byte> bits, out int errors)
        {
            uint rx = 0; for (var j = 0; j < 6; j++) rx |= (uint)(bits[j] & 1) << (6 + j); for (var j = 0; j < 12; j++) rx |= (uint)(bits[6 + j] & 1) << (12 + j);
            var best = -1; var bestD = 99;
            for (var d = 0; d < 64; d++)
            {
                var dist = BitOperations.PopCount((Encode24((uint)d << 6) ^ rx) & ~0x3Fu);
                if (dist < bestD) { bestD = dist; best = d; }
            }
            errors = bestD; return bestD <= 3 ? best : -1;
        }
    }
}
