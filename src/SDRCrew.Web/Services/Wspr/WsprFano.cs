using System;
using System.Numerics;

namespace SDRCrew.Web.Services.Wspr
{
    /// <summary>
    /// Sequential (Fano) decoder for the WSPR convolutional code (rate 1/2, constraint length 32: far too many states for Viterbi). Branch metrics are in bits per coded bit, from soft values
    /// (log likelihood ratios, positive = bit is 1) minus the code rate, so a correct path climbs and a wrong one falls.
    /// </summary>
    public static class WsprFano
    {
        /// <summary>Decodes 81 information bits (the last 31 are the zero tail) from 162 deinterleaved LLRs; null if the search gives up after <paramref name="maxCycles"/> steps.</summary>
        public static byte[]? Decode(ReadOnlySpan<float> llr, double delta, int maxCycles, out double pathMetric, out int cycles)
        {
            const int n = WsprCodec.InfoBits, tail = n - 31;
            pathMetric = 0; cycles = 0;
            var path = new byte[n]; var gamma = new double[n + 1]; var state = new uint[n + 1]; var idx = new byte[n + 1];
            var tm = new double[n * 2]; var first = new byte[n];                       // tm[2d + i]: metric of the i-th best child of depth d; first[d] = its bit
            // branch metrics per depth for the four possible coded pairs
            var bm = new double[n * 4];
            for (var d = 0; d < n; d++)
                for (var pair = 0; pair < 4; pair++)
                {
                    bm[4 * d + pair] = BitMetric(llr[2 * d], pair >> 1) + BitMetric(llr[2 * d + 1], pair & 1);
                }

            int depth = 0; double t = 0; gamma[0] = 0; state[0] = 0; SetChildren(0);
            while (true)
            {
                if (++cycles > maxCycles) return null;
                var ng = gamma[depth] + tm[2 * depth + idx[depth]];
                if (ng >= t)
                {
                    if (gamma[depth] < t + delta) { while (ng >= t + delta) t += delta; }          // first visit: tighten the threshold
                    var bit = idx[depth] == 0 ? first[depth] : (byte)(1 - first[depth]);
                    path[depth] = bit; gamma[depth + 1] = ng; state[depth + 1] = (state[depth] << 1) | bit;
                    depth++;
                    if (depth == n) break;
                    SetChildren(depth);
                    continue;
                }
                while (true)
                {
                    if (depth == 0 || gamma[depth - 1] < t) { t -= delta; idx[depth] = 0; break; }
                    depth--;
                    if (idx[depth] == 0 && depth < tail) { idx[depth] = 1; break; }
                }
            }
            pathMetric = gamma[n];
            return path;

            void SetChildren(int d)
            {
                idx[d] = 0;
                var s = state[d];
                double m0 = bm[4 * d + CodedPair((s << 1) | 0)], m1 = bm[4 * d + CodedPair((s << 1) | 1)];
                if (d >= tail) { first[d] = 0; tm[2 * d] = m0; tm[2 * d + 1] = double.NegativeInfinity; return; }     // the tail is zeros: no choice
                if (m0 >= m1) { first[d] = 0; tm[2 * d] = m0; tm[2 * d + 1] = m1; } else { first[d] = 1; tm[2 * d] = m1; tm[2 * d + 1] = m0; }
            }
        }

        private static int CodedPair(uint reg) =>
            ((BitOperations.PopCount(reg & WsprCodec.Poly0) & 1) << 1) | (BitOperations.PopCount(reg & WsprCodec.Poly1) & 1);

        /// <summary>log2( P(received | bit) / P(received) ) minus the code rate 1/2, for an LLR l = ln P(r|1)/P(r|0).</summary>
        public static double Bias = double.Parse(Environment.GetEnvironmentVariable("WSPR_BIAS") ?? "0.32", System.Globalization.CultureInfo.InvariantCulture);

        private static double BitMetric(float l, int bit)
        {
            var x = bit == 1 ? l : -l;                                                       // log-odds in favour of the hypothesis
            double lse = x > 0 ? Math.Log(1 + Math.Exp(-x)) : -x + Math.Log(1 + Math.Exp(x));   // ln(1 + e^-x)
            return (Math.Log(2) - lse) / Math.Log(2) - Bias;
        }
    }
}
