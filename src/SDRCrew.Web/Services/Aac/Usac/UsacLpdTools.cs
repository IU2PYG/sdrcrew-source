using System;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>A float array with a start offset, so that the code that follows libxaac (pointers with negative indices) can be written the same way.</summary>
    internal readonly struct Fp
    {
        public readonly float[] A; public readonly int O;
        public Fp(float[] a, int o = 0) { A = a; O = o; }
        public float this[int i] { get => A[O + i]; set => A[O + i] = value; }
        public Fp Add(int n) => new Fp(A, O + n);
        public static Fp operator +(Fp p, int n) => new Fp(p.A, p.O + n);
    }

    /// <summary>Small signal processing tools of the LPD core (ACELP/TCX): pre/de-emphasis, LPC synthesis and residual filters. Port of ixheaacd_acelp_tools.c (Apache-2.0).</summary>
    internal static class UsacLpdTools
    {
        public const int LenSubfr = 64, Order = 16, FacLength = 128, InterLpFilOrder = 16, FilterDelay = 12;
        public const float PreemphFilt = 0.68f;
        // MAX_PITCH for a core rate of 24 kHz at most: TMAX + 6 * (((24000 * TMIN + 6400) / 12800) - TMIN)
        public const int Tmin = 34, Tmax = 27 + 6 * 34, MaxPitch = Tmax + 6 * (((24000 * Tmin + 6400) / 12800) - Tmin);
        public const int SynthDelayLmax = 7 * LenSubfr, Tfr1 = 160, Tfr2 = 162 - Tmin;

        public static readonly float[] GammaTable = {
            1.0f, 0.92f, 0.8464f, 0.778688f, 0.716393f, 0.659082f, 0.606355f, 0.557847f, 0.513219f, 0.472161f, 0.434389f, 0.399637f, 0.367666f, 0.338253f, 0.311193f, 0.286298f, 0.263394f };

        public static void Preemphasis(Fp s, float mu, int len, float mem)
        {
            for (var i = len - 1; i > 0; i--) s[i] = s[i] - mu * s[i - 1];
            s[0] -= mu * mem;
        }

        public static void Deemphasis(Fp s, int len, float mem)
        {
            s[0] = s[0] + PreemphFilt * mem;
            for (var i = 1; i < len; i++) s[i] = s[i] + PreemphFilt * s[i - 1];
        }

        public static void LpcWtSynthesis(Fp a, Fp x, int l)
        {
            for (var i = 0; i < l; i++)
            {
                var s = x[i];
                for (var j = 1; j <= Order; j++) s -= (a[j] * GammaTable[j]) * x[i - j];
                x[i] = s;
            }
        }

        /// <summary>Synthesis filter 1/A(z) from x to y with the filter memory in mem[0..16) (x and y may be the same array).</summary>
        public static void Synthesis(Fp a, Fp x, Fp y, int l, Fp mem)
        {
            var buf = new float[Order + l];
            for (var i = 0; i < Order; i++) buf[i] = mem[i];
            for (var i = 0; i < l; i++)
            {
                var s = x[i];
                for (var j = 1; j <= Order; j++) s -= a[j] * buf[Order + i - j];
                buf[Order + i] = s; y[i] = s;
            }
        }

        /// <summary>In place synthesis filter, the memory is x[-16 .. -1].</summary>
        public static void Synthesis1(Fp a, Fp x, int l)
        {
            for (var i = 0; i < l; i++)
            {
                var s = x[i];
                for (var j = 1; j <= Order; j++) s -= a[j] * x[i - j];
                x[i] = s;
            }
        }

        /// <summary>LPC residual; the filter set advances by 17 with every block of l samples (loop times).</summary>
        public static void Residual(Fp a, Fp x, Fp y, int l, int loops)
        {
            for (var j = 0; j < loops; j++)
            {
                for (var i = 0; i < l; i++)
                {
                    var s = x[i];
                    for (var k = 1; k <= Order; k++) s += a[k] * x[i - k];
                    y[i] = s;
                }
                a = a + (Order + 1); x = x + l; y = y + l;
            }
        }

        /// <summary>LPC residual with one fixed filter set.</summary>
        public static void Residual1(Fp a, Fp x, Fp y, int l, int loops)
        {
            for (var j = 0; j < loops; j++)
            {
                for (var i = 0; i < l; i++)
                {
                    var s = x[i];
                    for (var k = 1; k <= Order; k++) s += a[k] * x[i - k];
                    y[i] = s;
                }
                x = x + l; y = y + l;
            }
        }

        public static void WeightLpc(Fp a, Fp ap)
        {
            ap[0] = a[0]; var f = 0.92f;
            for (var i = 1; i <= 16; i++) { ap[i] = f * a[i]; f *= 0.92f; }
        }

        // --------------------------------------------------------------------------------------------------------------------------------------
        // LSP -> LPC (ixheaacd_tcx_fwd_mdct.c)

        private static void PolyCoeffs(float[] lsp, float[] f1, int o1, float[] f2, int o2)
        {
            var p = 0;
            f1[o1] = f2[o2] = 1.0f;
            for (var i = 1; i <= Order / 2; i++)
            {
                var b1 = -2.0f * lsp[p++]; var b2 = -2.0f * lsp[p++];
                f1[o1 + i] = b1 * f1[o1 + i - 1] + 2.0f * f1[o1 + i - 2];
                f2[o2 + i] = b2 * f2[o2 + i - 1] + 2.0f * f2[o2 + i - 2];
                for (var j = i - 1; j > 0; j--)
                {
                    f1[o1 + j] += b1 * f1[o1 + j - 1] + f1[o1 + j - 2];
                    f2[o2 + j] += b2 * f2[o2 + j - 1] + f2[o2 + j - 2];
                }
            }
        }

        // note: f[-1] of the C code is poly[0] = 0 (the arrays are offset by one)
        public static void LspToLp(float[] lsp, Fp lp)
        {
            var poly1 = new float[Order / 2 + 2]; var poly2 = new float[Order / 2 + 2];
            PolyCoeffs(lsp, poly1, 1, poly2, 1);
            var p1 = Order / 2 + 1; var p2 = Order / 2 + 1;
            for (var i = 0; i < Order / 2; i++)
            {
                poly1[p1] += poly1[p1 - 1]; poly2[p2] -= poly2[p2 - 1];
                p1--; p2--;
            }
            var bott = 0; lp[bott++] = 1.0f; var top = Order;
            p1 = 2; p2 = 2;
            for (var i = 0; i < Order / 2; i++)
            {
                lp[bott++] = 0.5f * (poly1[p1] + poly2[p2]);
                lp[top--] = 0.5f * (poly1[p1++] - poly2[p2++]);
            }
        }

        /// <summary>nb_subfr interpolated sets (17 coefficients each) from lspOld to lspNew followed by the set of lspNew.</summary>
        public static void InterpolateLsp(float[] lspOld, float[] lspNew, Fp lp, int nbSubfr)
        {
            var lsp = new float[Order]; var factor = 1.0f / nbSubfr; var xPlusY = 0.5f * factor;
            for (var k = 0; k < nbSubfr; k++)
            {
                var xMinusY = 1.0f - xPlusY;
                for (var i = 0; i < Order; i++) lsp[i] = lspOld[i] * xMinusY + lspNew[i] * xPlusY;
                xPlusY += factor;
                LspToLp(lsp, lp); lp = lp + (Order + 1);
            }
            LspToLp(lspNew, lp);
        }

        /// <summary>Three sets: the interpolated one, lspOld and lspNew (used by TCX).</summary>
        public static void LpcCoefGen(float[] lspOld, float[] lspNew, Fp a, int nbSubfr)
        {
            var lsf = new float[Order]; var inc = 1.0f / nbSubfr; var fnew = 0.5f - 0.5f * inc; var fold = 1.0f - fnew;
            for (var i = 0; i < Order; i++) lsf[i] = lspOld[i] * fold + lspNew[i] * fnew;
            LspToLp(lsf, a); a = a + (Order + 1);
            LspToLp(lspOld, a); a = a + (Order + 1);
            LspToLp(lspNew, a);
        }
    }

    /// <summary>Algebraic vector quantiser of USAC (rotated Gosset lattice RE8, multi-rate): decoder side. Port of ixheaacd_avq_dec.c (Apache-2.0).</summary>
    internal static class UsacAvq
    {
        private static void NearestNeighbor2d(int[] x, int[] y, int count, int[] rem)
        {
            var remTemp = (int[])rem.Clone(); var sum = 0;
            for (var i = 0; i < 8; i++)
            {
                if (x[i] < 0) y[i] = -((1 - x[i]) >> 1 << 1); else y[i] = (1 + x[i]) >> 1 << 1;
                sum += y[i];
                if (x[i] % 2 != 0)
                {
                    if (x[i] < 0) remTemp[i] = -(remTemp[i] - (1 << count)); else remTemp[i] = remTemp[i] - (1 << count);
                }
            }
            if (sum % 4 != 0)
            {
                var em = 0; var j = 0;
                var e = (int[])remTemp.Clone();
                for (var i = 0; i < 8; i++)
                {
                    var s = e[i] < 0 ? -e[i] : e[i];
                    if (em < s) { em = s; j = i; }
                }
                if (e[j] < 0) { y[j] -= 2; remTemp[j] += 2 << count; }
                else { y[j] += 2; remTemp[j] -= 2 << count; }
            }
            Array.Copy(remTemp, rem, 8);
        }

        private static void VoronoiSearch(int[] x, int[] y, int count, int[] rem1, int[] rem2)
        {
            var y0 = new int[8]; var y1 = new int[8]; var x1 = new int[8];
            NearestNeighbor2d(x, y0, count, rem1);
            for (var i = 0; i < 8; i++)
            {
                if (x[i] == 0)
                {
                    if (rem2[i] == 0) x1[i] = x[i] - 1;
                    else { x1[i] = 0; rem2[i] -= 1 << count; }
                }
                else x1[i] = x[i] - 1;
            }
            NearestNeighbor2d(x1, y1, count, rem2);
            for (var i = 0; i < 8; i++) y1[i] += 1;
            long e0 = 0, e1 = 0;
            for (var i = 0; i < 8; i++) { e0 += (long)rem1[i] * rem1[i]; e1 += (long)rem2[i] * rem2[i]; }
            if (e0 > int.MaxValue) e0 = int.MaxValue; if (e1 > int.MaxValue) e1 = int.MaxValue;     // saturating sum as in the reference
            if (e0 < e1) Array.Copy(y0, y, 8); else Array.Copy(y1, y, 8);
        }

        private static void VoronoiIdxDec(int[] kv, int kvOff, int m, int[] y, int count)
        {
            var z = new int[8]; var rem1 = new int[8]; var rem2 = new int[8]; var v = new int[8];
            for (var i = 0; i < 8; i++) y[i] = kv[kvOff + 7];
            z[7] = y[7] >> count; rem1[7] = y[7] & (m - 1);
            var sum = 0;
            for (var i = 6; i >= 1; i--)
            {
                var tmp = kv[kvOff + i] << 1; sum += tmp; y[i] += tmp;
                z[i] = y[i] >> count; rem1[i] = y[i] & (m - 1);
            }
            y[0] += 4 * kv[kvOff] + sum;
            z[0] = (y[0] - 2) >> count;
            rem1[0] = m != 0 ? (y[0] - 2) % m : y[0] - 2;
            Array.Copy(rem1, rem2, 8);
            VoronoiSearch(z, v, count, rem1, rem2);
            for (var i = 0; i < 8; i++) y[i] -= m * v[i];
        }

        private static void GossetRankOfPermutation(int rank, int[] xs)
        {
            var a = new int[8]; var w = new int[8];
            var j = 0; w[0] = 1; a[0] = xs[0]; var bas = 1;
            for (var i = 1; i < 8; i++)
            {
                if (xs[i] != xs[i - 1]) { j++; w[j] = 1; a[j] = xs[i]; }
                else { w[j]++; bas *= w[j]; }
            }
            if (w[0] == 8) { for (var i = 0; i < 8; i++) xs[i] = a[0]; }
            else
            {
                var target = rank * bas; var facB = 1;
                for (var i = 0; i < 8; i++)
                {
                    var fac = facB * UsacLpdTables.Factorial7[i];
                    j = -1;
                    do { target -= w[++j] * fac; } while (target >= 0);
                    xs[i] = a[j];
                    target += w[j] * fac; facB *= w[j]; w[j]--;
                }
            }
        }

        private static int GetAbsLeaderTbl(uint[] table, int off, uint codeBookInd, int size)
        {
            int i;
            for (i = 4; i < size; i += 4) if (codeBookInd < table[off + i]) break;
            if (i > size) i = size;
            if (codeBookInd < table[off + i - 2]) i -= 2;
            if (codeBookInd < table[off + i - 1]) i--;
            i--;
            return i;
        }

        private static void GossetDecodeBaseIndex(int n, uint codeBookInd, int[] ya)
        {
            if (n < 2) { for (var i = 0; i < 8; i++) ya[i] = 0; return; }
            int idx = 0, k;
            switch (n)
            {
                case 2: case 3: k = GetAbsLeaderTbl(UsacLpdTables.CardinalityOffsetI3, 0, codeBookInd, 9); idx = UsacLpdTables.PosAbsLeadersA3[k]; break;
                default: k = GetAbsLeaderTbl(UsacLpdTables.CardinalityOffsetI4, 0, codeBookInd, 28); idx = UsacLpdTables.PosAbsLeadersA4[k]; break;
            }
            for (var i = 0; i < 8; i++) ya[i] = UsacLpdTables.AbsoluteLeader[idx * 8 + i];
            var t = UsacLpdTables.IsoCodeIndex[idx]; var im = UsacLpdTables.IsoCodeNum[idx];
            var ks = GetAbsLeaderTbl(UsacLpdTables.SignedLeaderIs, t, codeBookInd, im);
            var signCode = 2 * UsacLpdTables.IsoCodeData[t + ks];
            for (var i = 7; i >= 0; i--) { ya[i] *= 1 - (signCode & 2); signCode >>= 1; }
            var rank = (int)(codeBookInd - UsacLpdTables.SignedLeaderIs[t + ks]);
            GossetRankOfPermutation(rank, ya);
        }

        /// <summary>Decodes one 8-dimensional vector of the codebook number qn (0 .. ) with index and the Voronoi extension bits kv[kvOff .. +8] into b[bOff .. +8].</summary>
        public static void RotatedGossetMtxDec(int qn, int codeBookIdx, int[] kv, int kvOff, int[] b, int bOff)
        {
            var tmp = new int[8];
            if (qn <= 4) { GossetDecodeBaseIndex(qn, (uint)codeBookIdx, tmp); Array.Copy(tmp, 0, b, bOff, 8); return; }
            var count = 0;
            while (qn > 4) { count++; qn -= 2; }
            var m = count >= 31 ? int.MaxValue : 1 << count;
            GossetDecodeBaseIndex(qn, (uint)codeBookIdx, tmp);
            var c = new int[8];
            VoronoiIdxDec(kv, kvOff, m, c, count);
            for (var i = 0; i < 8; i++) b[bOff + i] = m * tmp[i] + c[i];
        }
    }
}
