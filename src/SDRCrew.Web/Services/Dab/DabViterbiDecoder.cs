using System;

namespace SDRCrew.Web.Services.Dab
{
    // Decoder for the rate-1/4, constraint-length-7 mother convolutional code defined in ETSI
    // EN 300 401 clause 11.1.1 (generator polynomials 133/171/145/133 octal - verified bit-for-
    // bit against the spec's own formulas for x0..x3). State = 6-bit history (a[i-1]..a[i-6]),
    // 64 states, zero-tail terminated (the encoder's "tail bits" are just 6 more real steps with
    // forced-zero input, not a separate mechanism - so decoding always ends by requiring state 0).
    public static class DabViterbiDecoder
    {
        private const int States = 64;

        // outputs[state, inputBit] packed as (x0<<3)|(x1<<2)|(x2<<1)|x3; nextState[state, inputBit].
        private static readonly byte[,] Outputs = new byte[States, 2];
        private static readonly byte[,] NextState = new byte[States, 2];

        static DabViterbiDecoder()
        {
            for (var state = 0; state < States; state++)
            {
                var aPrev1 = (state >> 5) & 1;
                var aPrev2 = (state >> 4) & 1;
                var aPrev3 = (state >> 3) & 1;
                var aPrev4 = (state >> 2) & 1;
                var aPrev5 = (state >> 1) & 1;
                var aPrev6 = state & 1;

                for (var a = 0; a <= 1; a++)
                {
                    var x0 = a ^ aPrev2 ^ aPrev3 ^ aPrev5 ^ aPrev6;
                    var x1 = a ^ aPrev1 ^ aPrev2 ^ aPrev3 ^ aPrev6;
                    var x2 = a ^ aPrev1 ^ aPrev4 ^ aPrev6;
                    var x3 = x0;
                    Outputs[state, a] = (byte)((x0 << 3) | (x1 << 2) | (x2 << 1) | x3);
                    // New state = (a, aPrev1, aPrev2, aPrev3, aPrev4, aPrev5): 'a' becomes the
                    // new aPrev1 (MSB) and the oldest bit (aPrev6, was the LSB) drops off - a
                    // right-shift with the new bit entering at the top, not a left-shift (which
                    // silently builds a differently-ordered, wrong trellis - found via a fully
                    // offline encode/decode round-trip self-test failing at the same ~19%
                    // "noise floor" as live radio data, which is what exposed this).
                    NextState[state, a] = (byte)((state >> 1) | (a << 5));
                }
            }
        }

        // Soft-decision branch metric constants. "received" values represent confidence, not a
        // hard bit: SoftZero = maximum confidence the coded bit is 0, SoftOne = maximum confidence
        // it's 1, values in between express partial confidence, Erased marks a punctured position
        // (contributes nothing, same role the old hard-decision code gave to -1). Switched from
        // hard-decision (hamming distance on a plain 0/1) to this soft metric in round 15, after
        // getting PRS sync/frequency genuinely locked (README "Aggiornamento 15") wasn't by itself
        // enough to pass any FIC CRC - hard-slicing a marginal-SNR signal into bare 0/1 before
        // Viterbi throws away exactly the confidence information a convolutional code needs to
        // correct errors at low SNR; soft-decision decoding is the standard ~2dB fix for that.
        public const sbyte SoftZero = 100;
        public const sbyte SoftOne = -100;
        public const sbyte Erased = sbyte.MinValue;

        // received: 4 soft values per step (see constants above), length = 4 * stepCount. Returns
        // the decoded info bits, length = stepCount - 6 (the 6-bit tail is decoded too, as part of
        // forcing the trellis back to the all-zero state, then dropped).
        public static byte[] Decode(sbyte[] received, int stepCount) => Decode(received, stepCount, out _);

        public static byte[] Decode(sbyte[] received, int stepCount, out int finalMetric)
        {
            const int unreachable = int.MaxValue / 2;
            var metric = new int[States];
            var nextMetric = new int[States];
            Array.Fill(metric, unreachable);
            metric[0] = 0;

            var predState = new byte[stepCount, States];
            var predBit = new byte[stepCount, States];

            for (var i = 0; i < stepCount; i++)
            {
                Array.Fill(nextMetric, unreachable);
                var r0 = received[i * 4];
                var r1 = received[i * 4 + 1];
                var r2 = received[i * 4 + 2];
                var r3 = received[i * 4 + 3];

                for (var state = 0; state < States; state++)
                {
                    var m = metric[state];
                    if (m >= unreachable) continue;

                    for (var a = 0; a <= 1; a++)
                    {
                        var packed = Outputs[state, a];
                        var x0 = (packed >> 3) & 1;
                        var x1 = (packed >> 2) & 1;
                        var x2 = (packed >> 1) & 1;
                        var x3 = packed & 1;

                        var cost = m
                            + SoftCost(r0, x0)
                            + SoftCost(r1, x1)
                            + SoftCost(r2, x2)
                            + SoftCost(r3, x3);

                        var ns = NextState[state, a];
                        if (cost < nextMetric[ns])
                        {
                            nextMetric[ns] = cost;
                            predState[i, ns] = (byte)state;
                            predBit[i, ns] = (byte)a;
                        }
                    }
                }

                (metric, nextMetric) = (nextMetric, metric);
            }

            // Encoder always terminates in the all-zero state (the tail forces a_i = 0 for the
            // last 6 steps) - trace back from state 0 rather than picking the globally best metric.
            finalMetric = metric[0];
            var bits = new byte[stepCount];
            var cur = 0;
            for (var i = stepCount - 1; i >= 0; i--)
            {
                bits[i] = predBit[i, cur];
                cur = predState[i, cur];
            }

            var infoLength = stepCount - 6;
            var info = new byte[infoLength];
            Array.Copy(bits, info, infoLength);
            return info;
        }

        // Absolute-distance ("soft Hamming") branch metric: how far the received soft value is
        // from the ideal confident value for the expected coded bit x. Erased (punctured)
        // positions contribute nothing, same as the old hard-decision code's "-1 means don't
        // care" - everything else is now a matter of degree rather than a binary match/mismatch.
        private static int SoftCost(sbyte received, int x)
        {
            if (received == Erased) return 0;
            var expected = x == 0 ? SoftZero : SoftOne;
            return Math.Abs(received - expected);
        }
    }
}
