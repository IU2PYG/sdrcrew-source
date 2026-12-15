using System;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The turbo codes of CCSDS 131.0-B: two 16-state recursive encoders, the second fed through the standard's permutation; rates 1/2, 1/3, 1/4, 1/6 and blocks of
    /// 223, 446, 892 or 1115 bytes. Decoding is max-log-MAP. The symbol order follows the deepspace-turbo library (MIT, G. Marcon) that SatDump uses.
    /// </summary>
    public sealed class CcsdsTurbo
    {
        public int Bits { get; }
        public int CodewordBits { get; }
        private readonly int[][] _upper, _lower; private readonly bool _punctured; private readonly int[] _pi;
        private static readonly int[] G0 = { 1, 0, 0, 1, 1 }, G1 = { 1, 1, 0, 1, 1 }, G2 = { 1, 0, 1, 0, 1 }, G3 = { 1, 1, 1, 1, 1 };

        public CcsdsTurbo(string rate, int baseBytes)
        {
            Bits = baseBytes * 8; _punctured = rate == "1/2";
            (_upper, _lower) = rate switch
            {
                "1/2" or "1/3" => (new[] { G0, G1 }, new[] { G1 }),
                "1/4" => (new[] { G0, G2, G3 }, new[] { G1 }),
                "1/6" => (new[] { G0, G1, G2, G3 }, new[] { G1, G3 }),
                _ => throw new ArgumentException("turbo rate " + rate),
            };
            CodewordBits = (Bits + 4) * (_punctured ? 2 : _upper.Length + _lower.Length);
            var p = new[] { 31, 37, 43, 47, 53, 59, 61, 67 }; const int k1 = 8; var k2 = baseBytes; _pi = new int[Bits];
            for (var s = 1; s <= Bits; s++)
            {
                var m = (s - 1) % 2; var i = (s - 1) / (2 * k2); var j = (s - 1) / 2 - i * k2;
                var t = (19 * i + 1) % (k1 / 2); var q = t % 8 + 1; var c = (p[q - 1] * j + 21 * m) % k2;
                _pi[s - 1] = 2 * (t + c * (k1 / 2) + 1) - m - 1;
            }
        }

        // state bits: r1 (newest) in bit 3 ... r4 in bit 0; the feedback is D^3 + D^4
        private static int Feedback(int state) => ((state >> 1) ^ state) & 1;
        private static int Next(int state, int input) => (state >> 1) | ((input ^ Feedback(state)) << 3);
        private static int Output(int state, int input, int[] g)
        {
            var a = input ^ Feedback(state); var o = a & g[0];
            for (var d = 1; d <= 4; d++) o ^= ((state >> (4 - d)) & 1) & g[d];
            return o;
        }

        /// <summary>The position in the unpunctured stream of each transmitted symbol, or all of it.</summary>
        private bool Sent(int step, int column) => !_punctured || column == 0 || column == (step % 2 == 0 ? 1 : 2);

        public byte[] Encode(byte[] bits)
        {
            var o = new byte[CodewordBits]; var at = 0; int s1 = 0, s2 = 0;
            for (var t = 0; t < Bits + 4; t++)
            {
                var u1 = t < Bits ? bits[t] : Feedback(s1); var u2 = t < Bits ? bits[_pi[t]] : Feedback(s2); var column = 0;
                foreach (var g in _upper) { if (Sent(t, column)) o[at++] = (byte)Output(s1, u1, g); column++; }
                foreach (var g in _lower) { if (Sent(t, column)) o[at++] = (byte)Output(s2, u2, g); column++; }
                s1 = Next(s1, u1); s2 = Next(s2, u2);
            }
            return o;
        }

        /// <summary><paramref name="soft"/>: the codeword, positive = 1. Returns the information bits.</summary>
        public byte[] Decode(ReadOnlySpan<float> soft, int iterations)
        {
            var steps = Bits + 4; int n1 = _upper.Length, n2 = _lower.Length;
            var c1 = new float[steps * n1]; var c2 = new float[steps * n2]; var at = 0;
            double mean = 0; for (var i = 0; i < Math.Min(soft.Length, CodewordBits); i++) mean += Math.Abs(soft[i]); mean = mean / CodewordBits + 1e-9;
            var scale = (float)(1 / mean);
            for (var t = 0; t < steps; t++)
            {
                for (var k = 0; k < n1; k++) if (Sent(t, k) && at < soft.Length) c1[t * n1 + k] = soft[at++] * scale;
                for (var k = 0; k < n2; k++) if (Sent(t, n1 + k) && at < soft.Length) c2[t * n2 + k] = soft[at++] * scale;
            }
            // the first output of the upper encoder is the systematic bit: the second decoder sees it through the permutation
            var sys2 = new float[steps];
            for (var t = 0; t < Bits; t++) sys2[t] = c1[_pi[t] * n1];
            var apriori1 = new float[steps]; var apriori2 = new float[steps]; var ext = new float[steps]; var total = new float[Bits];
            var hard = new byte[Bits]; var stable = 0;
            for (var it = 0; it < iterations; it++)
            {
                Siso(c1, _upper, null, apriori1, ext);
                for (var t = 0; t < Bits; t++) apriori2[t] = 0.75f * ext[_pi[t]];
                var from1 = (float[])ext.Clone();
                Siso(c2, _lower, sys2, apriori2, ext);
                for (var t = 0; t < Bits; t++) apriori1[_pi[t]] = 0.75f * ext[t];
                var same = true;
                for (var t = 0; t < Bits; t++)
                {
                    total[t] = 2 * c1[t * n1] + from1[t] + apriori1[t] / 0.75f;
                    var b = (byte)(total[t] > 0 ? 1 : 0); if (b != hard[t]) same = false; hard[t] = b;
                }
                stable = same ? stable + 1 : 0;
                if (stable >= 2) break;                  // nothing changed for two more iterations
            }
            return hard;
        }

        /// <summary>One max-log-MAP pass; <paramref name="extrinsic"/> is what this code adds to what was already known about each bit (positive = 1).</summary>
        private void Siso(float[] channel, int[][] generators, float[]? systematic, float[] apriori, float[] extrinsic)
        {
            var steps = Bits + 4; var n = generators.Length; const int S = 16; const float Low = -1e30f;
            var next = new int[S * 2]; var masks = new int[S * 2];
            for (var s = 0; s < S; s++)
                for (var u = 0; u < 2; u++)
                {
                    next[s * 2 + u] = Next(s, u); var m = 0;
                    for (var k = 0; k < n; k++) m |= Output(s, u, generators[k]) << k;
                    masks[s * 2 + u] = m;
                }
            var gamma = new float[steps * (1 << n)]; var inputs = new float[steps];
            for (var t = 0; t < steps; t++)
            {
                for (var m = 0; m < 1 << n; m++)
                {
                    float g = 0; for (var k = 0; k < n; k++) g += ((m >> k) & 1) != 0 ? channel[t * n + k] : -channel[t * n + k];
                    gamma[(t << n) + m] = g;
                }
                // the input bit is weighed by what the other decoder said, and by the systematic symbol when it is not among this code's outputs
                inputs[t] = apriori[t] * 0.5f + (systematic?[t] ?? 0);
            }
            var alpha = new float[(steps + 1) * S]; var beta = new float[(steps + 1) * S];
            for (var i = 0; i < alpha.Length; i++) { alpha[i] = Low; beta[i] = Low; }
            alpha[0] = 0; beta[steps * S] = 0;                                   // both ends are the zero state
            for (var t = 0; t < steps; t++)
            {
                var max = Low;
                for (var s = 0; s < S; s++)
                {
                    var a = alpha[t * S + s]; if (a <= Low) continue;
                    for (var u = 0; u < 2; u++)
                    {
                        var v = a + gamma[(t << n) + masks[s * 2 + u]] + (u == 1 ? inputs[t] : -inputs[t]);
                        var to = (t + 1) * S + next[s * 2 + u]; if (v > alpha[to]) alpha[to] = v; if (v > max) max = v;
                    }
                }
                for (var s = 0; s < S; s++) alpha[(t + 1) * S + s] -= max;
            }
            for (var t = steps - 1; t >= 0; t--)
            {
                var max = Low; float one = Low, zero = Low;
                for (var s = 0; s < S; s++)
                {
                    var best = Low; var a = alpha[t * S + s];
                    for (var u = 0; u < 2; u++)
                    {
                        var b = beta[(t + 1) * S + next[s * 2 + u]]; if (b <= Low) continue;
                        var v = b + gamma[(t << n) + masks[s * 2 + u]] + (u == 1 ? inputs[t] : -inputs[t]);
                        if (v > best) best = v;
                        if (a > Low) { var w = a + v; if (u == 1) { if (w > one) one = w; } else if (w > zero) zero = w; }
                    }
                    beta[t * S + s] = best; if (best > max) max = best;
                }
                for (var s = 0; s < S; s++) beta[t * S + s] -= max;
                // what this pass adds: everything except the a-priori value and, where the first output is the systematic bit, that symbol
                extrinsic[t] = one - zero - apriori[t] - (systematic == null ? 2 * channel[t * n] : 2 * systematic[t]);
            }
        }
    }
}
