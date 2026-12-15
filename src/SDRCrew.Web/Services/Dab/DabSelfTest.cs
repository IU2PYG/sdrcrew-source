using System;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Dab
{
    // Offline round-trip check of the whole FIC bit-processing chain (convolutional encode ->
    // puncture -> Viterbi decode -> energy dispersal -> CRC), entirely independent of any radio
    // input. Used to isolate whether a live-signal decode failure is in this chain or in the
    // OFDM/RF layer feeding it.
    public static class DabSelfTest
    {
        private static readonly bool[] Pi16 = ParseVector(string.Concat(Enumerable.Repeat("1110", 8)));
        private static readonly bool[] Pi15 = ParseVector(string.Concat(Enumerable.Repeat("1110", 7)) + "1100");
        private static readonly bool[] Vt = ParseVector(string.Concat(Enumerable.Repeat("1100", 6)), 24);

        private static bool[] ParseVector(string s, int length = 32)
        {
            var v = new bool[length];
            for (var i = 0; i < length; i++) v[i] = s[i] == '1';
            return v;
        }

        // Encodes 768 info bits with the rate-1/4 K=7 mother code (same generator taps as
        // DabViterbiDecoder), zero-tail terminated, producing the 3096-bit (774-step) codeword.
        private static byte[] EncodeMotherCode(byte[] info)
        {
            var output = new byte[774 * 4];
            var history = new byte[6]; // history[0]=a[i-1] ... history[5]=a[i-6]

            for (var i = 0; i < 774; i++)
            {
                var a = i < info.Length ? info[i] : (byte)0;
                var x0 = (byte)(a ^ history[1] ^ history[2] ^ history[4] ^ history[5]);
                var x1 = (byte)(a ^ history[0] ^ history[1] ^ history[2] ^ history[5]);
                var x2 = (byte)(a ^ history[0] ^ history[3] ^ history[5]);
                var x3 = x0;
                output[i * 4] = x0;
                output[i * 4 + 1] = x1;
                output[i * 4 + 2] = x2;
                output[i * 4 + 3] = x3;

                for (var k = 5; k >= 1; k--) history[k] = history[k - 1];
                history[0] = a;
            }
            return output;
        }

        private static byte[] Puncture(byte[] mother)
        {
            var outBits = new byte[2304];
            var pos = 0;
            for (var block = 0; block < 24; block++)
            {
                var vector = block < 21 ? Pi16 : Pi15;
                for (var sub = 0; sub < 4; sub++)
                {
                    var baseIndex = block * 128 + sub * 32;
                    for (var i = 0; i < 32; i++)
                        if (vector[i]) outBits[pos++] = mother[baseIndex + i];
                }
            }
            for (var i = 0; i < 24; i++)
                if (Vt[i]) outBits[pos++] = mother[3072 + i];
            return outBits;
        }

        // Verifies Fft.Forward preserves the phase relationship differential DAB decoding
        // depends on: for x2[n] = x[n]*e^{j*theta}, Fft(x2)[k0] should equal Fft(x)[k0]*e^{j*theta}.
        // The waterfall display only ever exercises |Fft(x)|, which is blind to a phase-domain
        // bug like a wrong butterfly sign or twiddle-factor direction.
        public static string RunFftPhaseTest()
        {
            const int n = 2048;
            const int k0 = 37;
            var theta = 1.234; // arbitrary nonzero test angle

            var x = new Complex[n];
            var x2 = new Complex[n];
            var rot = Complex.FromPolarCoordinates(1, theta);
            var rnd = new Random(99);
            for (var i = 0; i < n; i++)
            {
                // A pure tone at k0 plus a little broadband noise, closer to a real captured
                // symbol than an idealized single tone - still lets us check the k0 bin exactly.
                var tone = Complex.FromPolarCoordinates(1, 2 * Math.PI * k0 * i / n);
                var noise = new Complex((rnd.NextDouble() - 0.5) * 0.01, (rnd.NextDouble() - 0.5) * 0.01);
                x[i] = tone + noise;
                x2[i] = tone * rot + noise;
            }

            Fft.Forward(x);
            Fft.Forward(x2);

            var measuredTheta = (x2[k0] * Complex.Conjugate(x[k0])).Phase;
            var error = Math.Abs(NormalizeAngle(measuredTheta - theta));
            var pass = error < 0.05;
            return $"expected theta={theta:F3}rad, measured={measuredTheta:F3}rad, error={error:F3}rad -> {(pass ? "PASS" : "FAIL")}";
        }

        // Sanity-checks the Phase Reference Symbol table: exactly 1536 carriers, and its
        // precomputed time-domain waveform actually FFTs back to the same frequency pattern
        // (catches a wrong IFFT sign/scale before it ever meets live data).
        public static string RunPhaseReferenceTest()
        {
            var count = DabPhaseReference.IdealSymbol.Count;
            var buf = (Complex[])DabPhaseReference.TimeDomain.Clone();
            Fft.Forward(buf);

            var maxErr = 0.0;
            foreach (var (carrier, ideal) in DabPhaseReference.IdealSymbol)
            {
                var bin = carrier > 0 ? carrier : 2048 + carrier;
                maxErr = Math.Max(maxErr, (buf[bin] - ideal).Magnitude);
            }
            var pass = count == 1536 && maxErr < 1e-6;
            return $"carriers={count} (expect 1536), maxRoundTripError={maxErr:G3} -> {(pass ? "PASS" : "FAIL")}";
        }

        // Verifies the coarse (integer-carrier) frequency-offset search added after suspecting
        // it was the missing piece explaining "sync locks, bits are still noise": injects a known
        // integer bin shift into a synthetic PRS symbol and checks DabEngine's search recovers it
        // exactly, including sign convention, before trusting it against live data.
        public static string RunCoarseFrequencyTest()
        {
            const int n = 2048;
            const int injectedShift = 7; // arbitrary nonzero, well inside the +-100 search range
            var time = (Complex[])DabPhaseReference.TimeDomain.Clone();
            for (var i = 0; i < n; i++)
                time[i] *= Complex.FromPolarCoordinates(1, 2 * Math.PI * injectedShift * i / n);

            Fft.Forward(time);
            var detected = DabEngine.FindCoarseFrequencyOffsetBins(time);
            var pass = detected == injectedShift;
            return $"injectedShift={injectedShift}, detectedShift={detected} -> {(pass ? "PASS" : "FAIL")}";
        }

        private static double NormalizeAngle(double a)
        {
            while (a > Math.PI) a -= 2 * Math.PI;
            while (a < -Math.PI) a += 2 * Math.PI;
            return a;
        }

        // TEMP diagnostic: verifies DabFrequencyInterleaver.CarrierToIndex and
        // DabPhaseReference.IdealSymbol use the EXACT same set of 1536 active carriers - if these
        // two independently-built tables disagree even slightly, the differential FIC demod (which
        // iterates carriers from the interleaver table) would be comparing different physical bins
        // than the ones the PRS sync/coherence check (which iterates from the phase reference
        // table) validated as good - a mismatch invisible to either table's own self-test alone.
        public static string RunCarrierSetConsistencyTest()
        {
            var interleaverCarriers = new System.Collections.Generic.HashSet<int>(DabFrequencyInterleaver.CarrierToIndex.Keys);
            var phaseRefCarriers = new System.Collections.Generic.HashSet<int>(DabPhaseReference.IdealSymbol.Keys);
            var onlyInInterleaver = interleaverCarriers.Except(phaseRefCarriers).OrderBy(x => x).ToList();
            var onlyInPhaseRef = phaseRefCarriers.Except(interleaverCarriers).OrderBy(x => x).ToList();
            var pass = onlyInInterleaver.Count == 0 && onlyInPhaseRef.Count == 0;
            return $"interleaver has {interleaverCarriers.Count} carriers, phaseRef has {phaseRefCarriers.Count}, " +
                   $"onlyInInterleaver=[{string.Join(",", onlyInInterleaver.Take(10))}]{(onlyInInterleaver.Count > 10 ? "..." : "")}, " +
                   $"onlyInPhaseRef=[{string.Join(",", onlyInPhaseRef.Take(10))}]{(onlyInPhaseRef.Count > 10 ? "..." : "")} -> {(pass ? "PASS" : "FAIL")}";
        }

        // TEMP diagnostic: Viterbi metric baseline for PURE, uncorrelated random soft input (both
        // fully-confident random hard-equivalent noise, and genuinely random soft magnitudes) -
        // gives a reference point for "what does noise look like on this metric scale" to compare
        // against real captured-signal metrics (round 15, README "Aggiornamento 15").
        public static string RunNoiseMetricBaseline()
        {
            var rnd = new Random(123);
            var confidentNoise = new sbyte[2304];
            var gradedNoise = new sbyte[2304];
            for (var i = 0; i < 2304; i++)
            {
                confidentNoise[i] = ToConfidentSoft((byte)rnd.Next(2));
                gradedNoise[i] = (sbyte)(rnd.Next(201) - 100); // uniform in [-100,100]
            }
            var m1 = DabFicDecoder.QuickMetric(confidentNoise.Concat(new sbyte[3072 - 2304]).ToArray());
            var m2 = DabFicDecoder.QuickMetric(gradedNoise.Concat(new sbyte[3072 - 2304]).ToArray());
            return $"confident-random noise metric={m1}, graded-random noise metric={m2} (2304 soft values, max possible=460800)";
        }

        // Returns a human-readable PASS/FAIL summary.
        public static string Run()
        {
            var rnd = new Random(42);

            // Build a 768-bit info vector = 3 FIBs, each with a valid CRC-16 already baked in
            // (so a correct round trip should end with FibsOk incrementing 3 times).
            var info = new byte[768];
            for (var fib = 0; fib < 3; fib++)
            {
                var dataBits = new byte[240];
                for (var i = 0; i < 240; i++) dataBits[i] = (byte)rnd.Next(2);
                var dataBytes = new byte[30];
                for (var i = 0; i < 240; i++) dataBytes[i / 8] |= (byte)(dataBits[i] << (7 - i % 8));
                var crc = DabCrc16.Compute(dataBytes);

                for (var i = 0; i < 240; i++) info[fib * 256 + i] = dataBits[i];
                for (var i = 0; i < 16; i++) info[fib * 256 + 240 + i] = (byte)((crc >> (15 - i)) & 1);
            }

            var scrambled = (byte[])info.Clone();
            DabEnergyDispersal.Descramble(scrambled, 0, 768); // symmetric: also the scramble op

            var mother = EncodeMotherCode(scrambled);
            var punctured = Puncture(mother);
            var confidentSoft = punctured.Select(ToConfidentSoft).ToArray();

            var metric = DabFicDecoder.QuickMetric(confidentSoft.Concat(new sbyte[3072 - 2304]).ToArray());

            var decoder = new DabFicDecoder();
            decoder.ProcessFrame(BuildFullFrame(confidentSoft));

            return $"metric={metric}/2304 (expect 0), fibsOk={decoder.FibsOk} (expect >=1 of the r=0 codeword's 3), fibsFailed={decoder.FibsFailed}";
        }

        // Maps a noiseless hard 0/1 bit to DabViterbiDecoder's maximum-confidence soft value -
        // this self-test checks the round-trip logic itself, not soft-decision gain, so every bit
        // should look as confident as a real receiver's strongest possible measurement.
        private static sbyte ToConfidentSoft(byte hardBit) => hardBit == 0 ? DabViterbiDecoder.SoftZero : DabViterbiDecoder.SoftOne;

        // Places our one punctured codeword at r=0's slot and fills the other 3 with random
        // (but still maximum-confidence) soft noise - irrelevant, only r=0's 3 FIBs are checked.
        private static sbyte[] BuildFullFrame(sbyte[] codewordR0)
        {
            var frame = new sbyte[9216];
            Array.Copy(codewordR0, 0, frame, 0, 2304);
            var rnd = new Random(7);
            for (var i = 2304; i < 9216; i++) frame[i] = ToConfidentSoft((byte)rnd.Next(2));
            return frame;
        }
    }
}
