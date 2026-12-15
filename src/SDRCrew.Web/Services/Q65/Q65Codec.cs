using System;

namespace SDRCrew.Web.Services.Q65
{
    /// <summary>
    /// The channel code of Q65: 13 six-bit symbols of message plus two CRC-12 symbols (punctured, never sent) go through the (15,65) repeat-accumulate code over GF(64), giving 63 transmitted symbols.
    /// Decoding is belief propagation over GF(64) (fast Walsh-Hadamard convolutions) on symbol probabilities that come from the received tone energies with a fast-fading metric.
    /// Port of the qracodes library by Nico Palermo, IV3NWV (GPL-3 or later), as used by WSJT-X; the code tables are converted unchanged.
    /// </summary>
    public static class Q65Codec
    {
        public const int K = 15, N = 65, M = 64, Msg = 13, Cw = 63, NMsg = 216, MaxVDeg = 5, MaxCDeg = 3, V = 65, C = 116, NC = 50;
        public const float LlhThreshold = -260f;
        private const float DecoderEsNoMetric = 6f * (13f / 63f) * 1.9054607f;   // bits/symbol * rate * Eb/No(2.8 dB)
        private static readonly float[] Uniform64 = MakeUniform();
        private static float[] MakeUniform() { var u = new float[64]; Array.Fill(u, 1f / 64); return u; }

        // ----------------------------------------------------------------- encoding
        private static void Crc12(int[] x, int sz, out int y0, out int y1)
        {
            int sr = 0;
            for (var k = 0; k < sz; k++)
            {
                var t = x[k];
                for (var j = 0; j < 6; j++) { sr = (((t ^ sr) & 1) != 0) ? (sr >> 1) ^ 0xF01 : sr >> 1; t >>= 1; }
            }
            y0 = sr & 0x3F; y1 = sr >> 6;
        }

        /// <summary>13 message symbols -> 63 channel symbols (values 0..63).</summary>
        public static int[] Encode(int[] msg13)
        {
            var x = new int[K]; Array.Copy(msg13, x, Msg); Crc12(x, Msg, out x[13], out x[14]);
            var y = new int[N]; Array.Copy(x, y, K); var chk = 0;
            for (var k = 0; k < NC; k++)
            {
                var t = x[Q65Tables.AccInputIdx[k]];
                if (t != 0) { t = (Q65Tables.GfLog[t] + Q65Tables.AccInputWlog[k]) % (M - 1); chk ^= Q65Tables.GfExp[t]; }
                y[K + k] = chk;
            }
            var o = new int[Cw]; Array.Copy(y, o, Msg); Array.Copy(y, K, o, Msg, Cw - Msg);
            return o;
        }

        // ----------------------------------------------------------------- metric
        /// <summary>State of the fast-fading metric that the Es/No estimate of a decoded word needs.</summary>
        public sealed class Metric
        {
            public int BinsPerTone, BinsPerSymbol, Weights; public float NoiseVar, EsNoMetric;
        }

        /// <summary>
        /// Symbol probabilities (63 x 64) from the received energies s3 (63 symbols of LL = 64*(2+2^submode) bins each, the tone of value v being centred on bin 64 + v*2^submode). Lorentzian fast-fading
        /// model; <paramref name="b90Ts"/> is the spread bandwidth (90 % of the energy) times the symbol time.
        /// </summary>
        public static float[] IntrinsicsFastFading(float[] s3, int submode, float b90Ts, out Metric metric)
        {
            const float TsQra64 = 0.576f;
            var b90 = b90Ts / TsQra64;
            var hidx = (int)(MathF.Log(b90) / MathF.Log(1.09f) - 0.499f);
            hidx = Math.Clamp(hidx, 0, 63);
            var hptr = Q65FadeTable.Lorentz[hidx]; var hlen = hptr.Length;
            var fTemp = 8.0f * MathF.Log(b90) / MathF.Log(240.0f);
            var esNoMetric = DecoderEsNoMetric * MathF.Pow(10.0f, fTemp / 10.0f);
            var bpt = 1 << submode; var bps = M * (2 + bpt); var total = Cw * bps;
            float noiseVar = 0; for (var k = 0; k < total; k++) noiseVar += s3[k];
            noiseVar /= total; noiseVar /= 1.0f + esNoMetric / bps;
            metric = new Metric { BinsPerTone = bpt, BinsPerSymbol = bps, Weights = hlen, NoiseVar = noiseVar, EsNoMetric = esNoMetric };
            var weight = new float[hlen];
            for (var k = 0; k < hlen; k++) { var t = hptr[k] * esNoMetric; weight[k] = t / (1.0f + t) / noiseVar; }
            var ix = new float[Cw * M]; var hhsz = hlen - 1; var hlast = 2 * hhsz;
            for (var n = 0; n < Cw; n++)
            {
                var curSym = n * bps + M; var binBase = curSym - hlen + 1; float maxlogp = 0;
                for (var k = 0; k < M; k++)
                {
                    var f = 0.0f;
                    for (var j = 0; j < hhsz; j++) f += weight[j] * (s3[binBase + j] + s3[binBase + hlast - j]);
                    f += weight[hhsz] * s3[binBase + hhsz];
                    if (f > maxlogp) maxlogp = f;
                    ix[n * M + k] = f; binBase += bpt;
                }
                float sum = 0;
                for (var k = 0; k < M; k++)
                {
                    var x = ix[n * M + k] - maxlogp; if (x < -85f) x = -85f; if (x > 85f) x = 85f;
                    var e = MathF.Exp(x); ix[n * M + k] = e; sum += e;
                }
                sum = 1.0f / sum; for (var k = 0; k < M; k++) ix[n * M + k] *= sum;
            }
            return ix;
        }

        /// <summary>Es/No (dB) of a decoded codeword from the energies it occupies (fast-fading estimate).</summary>
        public static float EsNoDb(Metric m, int[] ydec, float[] s3)
        {
            var nTot = 2 * m.Weights - 1; float esw = 0;
            for (var n = 0; n < Cw; n++)
            {
                var bin = n * m.BinsPerSymbol + M + ydec[n] * m.BinsPerTone - m.Weights + 1;
                for (var j = 0; j < nTot; j++) esw += s3[bin + j];
            }
            esw /= Cw;
            var u = esw / (m.NoiseVar * (1 + m.EsNoMetric / m.BinsPerSymbol));
            var minu = nTot + 0.316f; if (u < minu) u = minu;
            u = (u - nTot) / (1.0f - u / m.BinsPerSymbol);
            return 10.0f * MathF.Log10(u);
        }

        // ----------------------------------------------------------------- decoding
        private static void Fwht64(float[] a, int off)
        {
            for (var h = 1; h < 64; h <<= 1)
                for (var i = 0; i < 64; i += h << 1)
                    for (var j = i; j < i + h; j++) { var x = a[off + j]; var y = a[off + j + h]; a[off + j] = x + y; a[off + j + h] = x - y; }
        }

        /// <summary>
        /// Belief propagation (qra_extrinsic). <paramref name="ix"/> holds the 65 x 64 intrinsic probabilities (the two CRC symbols uniform); the result is the 65 x 64 extrinsic information in
        /// <paramref name="ex"/>. Returns the iteration at which the messages converged, or -1.
        /// </summary>
        private static int Extrinsic(float[] ex, float[] ix, int maxiter, float[] v2c, float[] c2v)
        {
            var vdeg = Q65Tables.VDeg; var cdeg = Q65Tables.CDeg; var v2cm = Q65Tables.V2cMidx; var c2vm = Q65Tables.C2vMidx; var pmat = Q65Tables.PMat; var msgw = Q65Tables.MsgW;
            var msgout = new float[M]; var tmp = new float[M];
            Array.Copy(ix, c2v, M * V);
            for (var nv = 0; nv < V; nv++)
                for (var k = 1; k < vdeg[nv]; k++) Array.Copy(ix, nv * M, v2c, v2cm[nv * MaxVDeg + k] * M, M);
            var rc = -1;
            for (var nit = 0; nit < maxiter; nit++)
            {
                for (var nc = V; nc < C; nc++)
                {
                    var ndeg = cdeg[nc]; var mb = nc * MaxCDeg;
                    for (var k = 0; k < ndeg; k++) Fwht64(v2c, c2vm[mb + k] * M);
                    for (var k = 0; k < ndeg; k++)
                    {
                        Array.Copy(Uniform64, msgout, M);
                        for (var kk = 0; kk < ndeg; kk++)
                            if (kk != k) { var o = c2vm[mb + kk] * M; for (var i = 0; i < M; i++) msgout[i] *= v2c[o + i]; }
                        msgout[0] += 1E-7f;
                        Fwht64(msgout, 0);
                        var imsg = c2vm[mb + k]; var w = msgw[imsg];
                        if (w == 0) Array.Copy(msgout, 0, c2v, imsg * M, M);
                        else { var p = w * M; for (var i = 0; i < M; i++) c2v[imsg * M + pmat[p + i]] = msgout[i]; }
                    }
                }
                for (var nv = 0; nv < V; nv++)
                {
                    var ndeg = vdeg[nv]; var mb = nv * MaxVDeg;
                    for (var k = 0; k < ndeg; k++)
                    {
                        Array.Copy(Uniform64, msgout, M);
                        for (var kk = 0; kk < ndeg; kk++)
                            if (kk != k) { var o = v2cm[mb + kk] * M; for (var i = 0; i < M; i++) msgout[i] *= c2v[o + i]; }
                        float t = 0; for (var i = 0; i < M; i++) t += msgout[i];
                        if (t <= 0) Array.Copy(Uniform64, msgout, M); else { t = 1.0f / t; for (var i = 0; i < M; i++) msgout[i] *= t; }
                        var imsg = v2cm[mb + k]; var w = msgw[imsg];
                        if (w == 0) Array.Copy(msgout, 0, v2c, imsg * M, M);
                        else { var p = w * M; for (var i = 0; i < M; i++) v2c[imsg * M + i] = msgout[pmat[p + i]]; }
                    }
                }
                float totex = 0;
                for (var nv = 0; nv < V; nv++) { float mx = 0; for (var i = 0; i < M; i++) if (v2c[nv * M + i] >= mx) mx = v2c[nv * M + i]; totex += mx; }
                if (totex > 1.0 * V - 0.01) { rc = nit; break; }
            }
            Array.Copy(v2c, ex, M * V);
            return rc;
        }

        public const int DecodeFailed = -2, CrcMismatch = -3, LlhLow = -4;

        /// <summary>
        /// Decodes 63 x 64 symbol probabilities. Returns the number of iterations used (&gt;= 0) or a negative code (-2 no convergence, -3 CRC mismatch, -4 likelihood too low);
        /// <paramref name="msg13"/> and <paramref name="ydec"/> (the 63 channel symbols) are set on success.
        /// </summary>
        public static int Decode(float[] intrinsics, int maxiters, out int[] msg13, out int[] ydec, int[]? apMask = null, int[]? apSymbols = null)
        {
            msg13 = new int[Msg]; ydec = new int[Cw];
            var ix = new float[N * M]; var ex = new float[N * M];
            Array.Copy(intrinsics, 0, ix, 0, Msg * M);
            Array.Copy(Uniform64, 0, ix, Msg * M, M); Array.Copy(Uniform64, 0, ix, (Msg + 1) * M, M);
            Array.Copy(intrinsics, Msg * M, ix, (Msg + 2) * M, (Cw - Msg) * M);
            // a-priori knowledge: the values of a message symbol that disagree with the known bits get probability zero
            if (apMask != null && apSymbols != null)
                for (var k = 0; k < Msg; k++)
                {
                    var sm = apMask[k]; if (sm == 0) continue; float t = 0;
                    for (var kk = 0; kk < M; kk++) { if (((kk ^ apSymbols[k]) & sm) != 0) ix[k * M + kk] = 0f; t += ix[k * M + kk]; }
                    if (t <= 0) Array.Copy(Uniform64, 0, ix, k * M, M); else { t = 1.0f / t; for (var kk = 0; kk < M; kk++) ix[k * M + kk] *= t; }
                }
            var v2c = new float[NMsg * M]; var c2v = new float[NMsg * M];
            var rc = Extrinsic(ex, ix, maxiters, v2c, c2v);
            if (rc < 0) return DecodeFailed;
            var px = new int[K];
            for (var k = 0; k < K; k++)
            {
                float best = 0; var bi = -1;
                for (var i = M - 1; i >= 0; i--) { var p = ex[k * M + i] * ix[k * M + i]; if (p >= best) { best = p; bi = i; } }
                px[k] = bi;
            }
            Crc12(px, Msg, out var c0, out var c1);
            if (c0 != px[13] || c1 != px[14]) return CrcMismatch;
            Array.Copy(px, msg13, Msg);
            ydec = Encode(msg13);
            float llh = 0;
            for (var k = 0; k < Cw; k++) { var x = intrinsics[k * M + ydec[k]]; if (x < 1.0e-36f) x = 1.0e-36f; llh += MathF.Log(x); }
            if (llh < LlhThreshold) return LlhLow;
            return rc;
        }
    }
}
