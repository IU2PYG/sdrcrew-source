using System.Collections.Generic;

namespace SDRCrew.Web.Services.Dab
{
    // Frequency interleaving for Transmission Mode I per ETSI EN 300 401 clause 14.6.1.
    // Pi(i) = (13*Pi(i-1) + 511) mod 2048, Pi(0) = 0, generates a permutation of {0..2047}.
    // D is the ordered subset of that permutation whose values fall in [256, 1792] excluding
    // 1024 (1536 elements) - the n-th element of D maps to carrier k = d_n - 1024. Verified
    // against the spec's own worked example (Table 25): i=1 -> Pi=511 -> n=0 -> k=-513, etc.
    public static class DabFrequencyInterleaver
    {
        // carrier k (-768..768, excluding 0) -> QPSK/logical bit index n (0..1535).
        public static readonly IReadOnlyDictionary<int, int> CarrierToIndex = Build();

        private static Dictionary<int, int> Build()
        {
            var pi = new int[2048];
            pi[0] = 0;
            for (var i = 1; i < 2048; i++)
                pi[i] = (13 * pi[i - 1] + 511) % 2048;

            var map = new Dictionary<int, int>(1536);
            var n = 0;
            foreach (var value in pi)
            {
                if (value < 256 || value > 1792 || value == 1024) continue;
                map[value - 1024] = n;
                n++;
            }
            return map;
        }
    }
}
