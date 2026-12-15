namespace SDRCrew.Web.Services.Dab
{
    // Energy dispersal descrambler per ETSI EN 300 401 clause 10: PRBS from a 9-stage Fibonacci
    // LFSR, P(X) = X^9+X^5+1, all stages initialised to 1. output[i] = r5 XOR r9 (pre-shift),
    // then r1 = output[i] and the register shifts r1->r2->...->r9. Verified bit-for-bit against
    // the spec's own Table 12 (first 16 PRBS bits: 0000011110111110).
    public static class DabEnergyDispersal
    {
        // Descrambles bits in place (0/1 per byte for convenience upstream). Re-synced (fresh
        // all-ones state) by the caller at the start of each 768-bit FIC vector, per clause 10.2.
        public static void Descramble(byte[] bits, int offset, int length)
        {
            var r = new byte[10]; // r[1..9], 1-indexed for readability
            for (var i = 1; i <= 9; i++) r[i] = 1;

            for (var i = 0; i < length; i++)
            {
                var output = (byte)(r[5] ^ r[9]);
                bits[offset + i] ^= output;
                for (var k = 9; k >= 2; k--) r[k] = r[k - 1];
                r[1] = output;
            }
        }
    }
}
