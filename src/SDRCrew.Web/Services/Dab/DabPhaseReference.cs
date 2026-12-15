using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Dab
{
    // The Phase Reference Symbol (PRS, OFDM symbol l=1) carries a fixed, standard-defined phase
    // pattern per carrier (clause 14.3.2), not data - a receiver that knows this pattern can
    // correlate the received PRS against it as a matched filter, which is far more robust than
    // blind cyclic-prefix (guard-interval) autocorrelation: it uses all 1536 known carriers
    // instead of just the 504-sample self-similarity of the guard interval. (A generic OFDM
    // receiver without spec access would have to fall back to guard-interval correlation for
    // timing, which is exactly what this project's first attempt did - and which turned out too
    // weak to reliably lock on a moderate-SNR real signal.)
    public static class DabPhaseReference
    {
        // Table 23: for each 32-wide range of carrier index k, gives (k', i, n).
        // Row = (kMin, kPrime, i, n).
        private static readonly (int KMin, int KPrime, int I, int N)[] Table23 =
        {
            (-768, -768, 0, 1), (-736, -736, 1, 2), (-704, -704, 2, 0), (-672, -672, 3, 1),
            (-640, -640, 0, 3), (-608, -608, 1, 2), (-576, -576, 2, 2), (-544, -544, 3, 3),
            (-512, -512, 0, 2), (-480, -480, 1, 1), (-448, -448, 2, 2), (-416, -416, 3, 3),
            (-384, -384, 0, 1), (-352, -352, 1, 2), (-320, -320, 2, 3), (-288, -288, 3, 3),
            (-256, -256, 0, 2), (-224, -224, 1, 2), (-192, -192, 2, 2), (-160, -160, 3, 1),
            (-128, -128, 0, 1), (-96, -96, 1, 3), (-64, -64, 2, 1), (-32, -32, 3, 2),
            (1, 1, 0, 3), (33, 33, 3, 1), (65, 65, 2, 1), (97, 97, 1, 1),
            (129, 129, 0, 2), (161, 161, 3, 2), (193, 193, 2, 1), (225, 225, 1, 0),
            (257, 257, 0, 2), (289, 289, 3, 2), (321, 321, 2, 3), (353, 353, 1, 3),
            (385, 385, 0, 0), (417, 417, 3, 2), (449, 449, 2, 1), (481, 481, 1, 3),
            (513, 513, 0, 3), (545, 545, 3, 3), (577, 577, 2, 3), (609, 609, 1, 0),
            (641, 641, 0, 3), (673, 673, 3, 0), (705, 705, 2, 1), (737, 737, 1, 1),
        };

        // Table 24: h_{i,j} for i=0..3, j=0..15 (j=16..31 repeats j=0..15 per the spec table).
        private static readonly int[][] Table24 =
        {
            new[] { 0, 2, 0, 0, 0, 0, 1, 1, 2, 0, 0, 0, 2, 2, 1, 1 },
            new[] { 0, 3, 2, 3, 0, 1, 3, 0, 2, 1, 2, 3, 2, 3, 3, 0 },
            new[] { 0, 0, 0, 2, 0, 2, 1, 3, 2, 2, 0, 2, 2, 0, 1, 3 },
            new[] { 0, 1, 2, 1, 0, 3, 3, 2, 2, 3, 2, 1, 2, 1, 3, 2 },
        };

        // carrier k (-768..768, excluding 0) -> ideal PRS value e^{j*phi_k}.
        public static readonly IReadOnlyDictionary<int, Complex> IdealSymbol = Build();

        // The ideal PRS as a 2048-sample time-domain waveform (IFFT of the frequency-domain
        // pattern above, unused carriers zeroed) - used as a matched-filter reference for fine
        // timing sync (see DabEngine.FineSyncSymbolAsync).
        public static readonly Complex[] TimeDomain = BuildTimeDomain();

        // The same ideal PRS pattern directly in the frequency domain (bin layout matching a raw
        // Fft.Forward output: carrier k at bin k for k>0, bin 2048+k for k<0, zero at unused
        // bins) - for the frequency-domain correlator (DabEngine.FineSyncSymbolFreqDomainAsync),
        // which multiplies a received symbol's own FFT by conj(this) and IFFTs back, matching how
        // Qt-DAB's correlator.cpp actually does PRS timing sync (see README).
        public static readonly Complex[] FrequencyDomain = BuildFrequencyDomain();

        private static Complex[] BuildFrequencyDomain()
        {
            const int n = 2048;
            var freq = new Complex[n];
            foreach (var (carrier, value) in IdealSymbol)
            {
                var bin = carrier > 0 ? carrier : n + carrier;
                freq[bin] = value;
            }
            return freq;
        }

        private static Dictionary<int, Complex> Build()
        {
            var result = new Dictionary<int, Complex>(1536);
            foreach (var (kMin, kPrime, i, n) in Table23)
            {
                for (var k = kMin; k < kMin + 32; k++)
                {
                    if (k == 0) continue;
                    var j = k - kPrime; // 0..31
                    var h = Table24[i][j % 16];
                    var phi = Math.PI / 2 * (h + n);
                    result[k] = Complex.FromPolarCoordinates(1, phi);
                }
            }
            return result;
        }

        private static Complex[] BuildTimeDomain()
        {
            const int n = 2048;
            var freq = new Complex[n];
            foreach (var (carrier, value) in IdealSymbol)
            {
                var bin = carrier > 0 ? carrier : n + carrier;
                freq[bin] = value;
            }

            // IFFT via the conjugate trick: IFFT(X) = conj(FFT(conj(X))) / N.
            var conjIn = new Complex[n];
            for (var i = 0; i < n; i++) conjIn[i] = Complex.Conjugate(freq[i]);
            Fft.Forward(conjIn);
            var time = new Complex[n];
            for (var i = 0; i < n; i++) time[i] = Complex.Conjugate(conjIn[i]) / n;
            return time;
        }
    }
}
