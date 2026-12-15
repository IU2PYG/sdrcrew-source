using System;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>
    /// The TETRA speech decoder (ACELP, ETSI EN 300 395-2 V1.3.1): 137 speech bits per 30 ms frame in, 240 samples of 8 kHz 16-bit audio out. Fixed-point arithmetic (saturating 16-bit and 32-bit
    /// operators exactly as the standard defines them) so that the output is bit-identical to the standard's reference decoder; the structure follows clause 4.2.3 and the reference source
    /// attached to the standard, whose codebook tables are in <see cref="TetraAcelpTables"/>. Use one instance per call (it keeps the filter memories between frames).
    /// </summary>
    public sealed class TetraSpeechDecoder
    {
        private const int LFrame = 240, LSubfr = 60, P = 10, Pp1 = 11, PitMin = 20, PitMax = 143, LInter = 15;

        // ---- the standard's basic operators (saturating) ----
        private static short Sat(int v) => v > 0x7fff ? (short)0x7fff : v < -0x8000 ? unchecked((short)0x8000) : (short)v;
        private static short Add(int a, int b) => Sat(a + b);
        private static short Sub(int a, int b) => Sat(a - b);
        private static short Mult(int a, int b) { var l = a * b; l = (l & unchecked((int)0xffff8000)) >> 15; if ((l & 0x00010000) != 0) l |= unchecked((int)0xffff0000); return Sat(l); }
        private static int LMult(int a, int b) { var l = a * b; return l != 0x40000000 ? l * 2 : int.MaxValue; }
        private static int LMult0(int a, int b) => a * b;
        private static int LAdd(int a, int b) { var r = unchecked(a + b); if (((a ^ b) & int.MinValue) == 0 && ((r ^ a) & int.MinValue) != 0) r = a < 0 ? int.MinValue : int.MaxValue; return r; }
        private static int LSub(int a, int b) { var r = unchecked(a - b); if (((a ^ b) & int.MinValue) != 0 && ((r ^ a) & int.MinValue) != 0) r = a < 0 ? int.MinValue : int.MaxValue; return r; }
        private static int LMac(int acc, int a, int b) => LAdd(acc, LMult(a, b));
        private static int LMac0(int acc, int a, int b) => LAdd(acc, LMult0(a, b));
        private static int LMsu(int acc, int a, int b) => LSub(acc, LMult(a, b));
        private static int LMsu0(int acc, int a, int b) => LSub(acc, LMult0(a, b));
        private static int LNegate(int a) => a == int.MinValue ? int.MaxValue : -a;
        private static short ExtractH(int l) => (short)(l >> 16);
        private static short ExtractL(int l) => unchecked((short)l);
        private static int LShl(int l, int n)
        {
            if (n <= 0) return LShr(l, -n);
            var o = 0;
            for (; n > 0; n--)
            {
                if (l > 0x3fffffff) { o = int.MaxValue; break; }
                if (l < unchecked((int)0xc0000000)) { o = int.MinValue; break; }
                l = unchecked(l * 2); o = l;
            }
            return o;
        }
        private static int LShr(int l, int n)
        {
            if (n < 0) return LShl(l, -n);
            if (n >= 31) return l < 0 ? -1 : 0;
            return l >> n;
        }
        private static int LShrR(int l, int n)
        {
            if (n > 31) return 0;
            var o = LShr(l, n);
            if (n > 0 && (l & (1 << (n - 1))) != 0) o++;
            return o;
        }
        private static short Shl(int a, int n)
        {
            if (n < 0) return Shr(a, -n);
            var r = a * (1 << n);
            if ((n > 15 && a != 0) || r != (short)r) return a > 0 ? (short)0x7fff : unchecked((short)0x8000);
            return ExtractL(r);
        }
        private static short Shr(int a, int n)
        {
            if (n < 0) return Shl(a, -n);
            if (n >= 15) return (short)(a < 0 ? -1 : 0);
            return (short)(a >> n);
        }
        private static short NormL(int l)
        {
            if (l == 0) return 0;
            if (l == -1) return 31;
            if (l < 0) l = ~l;
            short n = 0; while (l < 0x40000000) { l <<= 1; n++; }
            return n;
        }
        private static short Round(int l) => ExtractH(LAdd(l, 0x8000));

        // the helper operators of fbas_tet.c: values shifted into the 32-bit accumulator
        private static readonly short[] Pow2Neg = { -1, -2, -4, -8, -16, -32, -64, -128, -256, -512, -1024, -2048, -4096, -8192, -16384, -32768 };
        private static int AddSh(int l, int v, int sh) => LMsu0(l, v, Pow2Neg[sh]);
        private static int SubSh(int l, int v, int sh) => LMac0(l, v, Pow2Neg[sh]);
        private static int LoadSh(int v, int sh) => LMsu0(0, v, Pow2Neg[sh]);
        private static int LoadSh16(int v) => LMsu(0, v, -32768);
        private static int SubSh16(int l, int v) => LMac(l, v, -32768);
        private static readonly int[] ShrTab = { 16, 15, 14, 13, 12, 11, 10, 9 };
        private static short StoreHi(int l, int sh) => ExtractL(LShr(l, ShrTab[sh]));

        // extended precision (fexp_tet.c) and maths (fmat_tet.c)
        private static void LExtract(int l32, out short hi, out short lo) { hi = ExtractH(LShl(l32, 1)); lo = ExtractL(SubSh(l32, hi, 15)); }
        private static int MpyMix(int hi1, int lo1, int lo2) { var p1 = ExtractH(LMult0(lo1, lo2)); var l = LMult0(hi1, lo2); return AddSh(l, p1, 1); }
        private static void Log2(int lx, out short exponent, out short fraction)
        {
            if (lx <= 0) { exponent = 0; fraction = 0; return; }
            var exp = NormL(lx); lx = LShl(lx, exp);
            exponent = Sub(30, exp);
            lx = LShr(lx, 9);
            int i = ExtractH(lx);
            lx = LShr(lx, 1);
            var a = ExtractL(lx) & 0x7fff;
            i = Sub(i, 32);
            var ly = (int)TetraAcelpTables.Log2Table[i] << 16;
            var tmp = Sub(TetraAcelpTables.Log2Table[i], TetraAcelpTables.Log2Table[i + 1]);
            ly = LMsu(ly, tmp, (short)a);
            fraction = ExtractH(ly);
        }
        private static int Pow2(int exponent, int fraction)
        {
            var lx = fraction;
            lx = LShl(lx, 6);
            int i = ExtractH(lx);
            lx = LShr(lx, 1);
            var a = ExtractL(lx) & 0x7fff;
            lx = (int)TetraAcelpTables.Pow2Table[i] << 16;
            var tmp = Sub(TetraAcelpTables.Pow2Table[i], TetraAcelpTables.Pow2Table[i + 1]);
            lx = LMsu(lx, tmp, (short)a);
            var exp = Sub(30, exponent);
            return LShrR(lx, exp);
        }

        // ---- decoder state ----
        private readonly short[] _oldExc = new short[LFrame + PitMax + LInter];
        private readonly short[] _fGamma3 = new short[P], _fGamma4 = new short[P];
        private readonly short[] _lspOld = { 30000, 26000, 21000, 15000, 8000, 0, -8000, -15000, -21000, -26000 };
        private readonly short[] _lspNew = new short[P];
        private readonly short[] _memSyn = new short[P];
        private readonly short[] _oldParm = new short[23];
        private short _oldT0 = 60, _lastEnerCod, _lastEnerPit;
        private const int ExcBase = PitMax + LInter;

        public TetraSpeechDecoder()
        {
            FacPond(24576, _fGamma3); FacPond(27853, _fGamma4);       // spectral expansion 0.75 and 0.85 (Q15)
        }

        private static void FacPond(short gamma, short[] fac)
        {
            fac[0] = gamma;
            for (var i = 1; i < P; i++) fac[i] = Round(LMult(fac[i - 1], gamma));
        }

        private static void PondAi(short[] a, int aOff, short[] fac, short[] exp)
        {
            exp[0] = a[aOff];
            for (var i = 1; i <= P; i++) exp[i] = Round(LMult(a[aOff + i], fac[i - 1]));
        }

        /// <summary>Line spectrum pairs to LP coefficients (Lsp_Az): <paramref name="a"/> receives 11 coefficients starting at <paramref name="aOff"/>.</summary>
        private static void LspAz(short[] lsp, short[] a, int aOff)
        {
            var f1 = new int[6]; var f2 = new int[6];
            GetLspPol(lsp, 0, f1); GetLspPol(lsp, 1, f2);
            for (var i = 5; i > 0; i--) { f1[i] = LAdd(f1[i], f1[i - 1]); f2[i] = LSub(f2[i], f2[i - 1]); }
            a[aOff] = 4096;
            for (int i = 1, j = 10; i <= 5; i++, j--)
            {
                var t0 = LAdd(f1[i], f2[i]); a[aOff + i] = ExtractL(LShrR(t0, 13));
                t0 = LSub(f1[i], f2[i]); a[aOff + j] = ExtractL(LShrR(t0, 13));
            }
        }

        private static void GetLspPol(short[] lsp, int li, int[] f)
        {
            var fi = 0;
            f[fi] = LoadSh(4096, 12); fi++;
            f[fi] = 0; f[fi] = SubSh(f[fi], lsp[li], 10); fi++;
            li += 2;
            for (var i = 2; i <= 5; i++)
            {
                f[fi] = f[fi - 2];
                for (var j = 1; j < i; j++, fi--)
                {
                    LExtract(f[fi - 1], out var hi, out var lo);
                    var t0 = MpyMix(hi, lo, lsp[li]);
                    t0 = LShl(t0, 1);
                    f[fi] = LAdd(f[fi], f[fi - 2]);
                    f[fi] = LSub(f[fi], t0);
                }
                f[fi] = SubSh(f[fi], lsp[li], 10);
                fi += i; li += 2;
            }
        }

        private static void IntLpc4(short[] lspOld, short[] lspNew, short[] a)
        {
            short facNew = 8192, facOld = 24576; var lsp = new short[P];
            for (var j = 0; j < 33; j += 11)
            {
                for (var i = 0; i < P; i++) { var t0 = LMult(lspOld[i], facOld); t0 = LMac(t0, lspNew[i], facNew); lsp[i] = ExtractH(t0); }
                LspAz(lsp, a, j);
                facOld = Sub(facOld, 8192); facNew = Add(facNew, 8192);
            }
            LspAz(lspNew, a, 33);
        }

        /// <summary>Synthesis filter 1/A(z): x in, y out (they may be the same array), memory in <paramref name="mem"/> (10 values starting at memOff).</summary>
        private static void SynFilt(short[] a, int aOff, short[] x, int xOff, short[] y, int yOff, int lg, short[] mem, int memOff, bool update)
        {
            var tmp = new short[80]; var yy = 0;
            for (var i = 0; i < P; i++) tmp[yy++] = mem[memOff + i];
            for (var i = 0; i < lg; i++)
            {
                var s = LoadSh(x[xOff + i], 12);
                for (var j = 1; j <= P; j++) s = LMsu0(s, a[aOff + j], tmp[yy - j]);
                s = AddSh(s, 1, 11);
                tmp[yy++] = ExtractH(LShl(s, 4));
            }
            for (var i = 0; i < lg; i++) y[yOff + i] = tmp[i + P];
            if (update) for (var i = 0; i < P; i++) mem[memOff + i] = y[yOff + lg - P + i];
        }

        private static int LpcGain(short[] a, int aOff)
        {
            var h = new short[LSubfr]; h[0] = 1024;
            SynFilt(a, aOff, h, 0, h, 0, LSubfr, h, 1, false);          // the memory is h[1..10] (all zero here)
            var ener = 0;
            for (var i = 0; i < LSubfr; i++) ener = LMac0(ener, h[i], h[i]);
            return ener;
        }

        // fractional pitch interpolation filters (1/3 resolution), 32 taps
        private static readonly short[] CoefM13 =
        {
            -49, 66, -96, 142, -207, 294, -407, 553, -739, 981, -1304, 1758, -2452, 3688, -6669, 27072, 13496, -5287, 3179,
            -2182, 1587, -1185, 893, -672, 500, -366, 263, -183, 125, -84, 59, -47,
        };
        private static readonly short[] Coef13 =
        {
            -47, 59, -84, 125, -183, 263, -366, 500, -672, 893, -1185, 1587, -2182, 3179, -5287, 13496, 27072, -6669, 3688, -2452,
            1758, -1304, 981, -739, 553, -407, 294, -207, 142, -96, 66, -49,
        };
        private static short Inter32(short[] x, int at, short[] coef, int back)
        {
            var s = 0;
            for (var i = 0; i < 32; i++) s = LMac0(s, x[at + i - back], coef[i]);
            s = LAdd(s, s);
            return Round(s);
        }

        private void PredLt(int excAt, int t0, int frac)
        {
            var e = _oldExc;
            if (frac == 0) for (var i = 0; i < LSubfr; i++) e[excAt + i] = e[excAt + i - t0];
            else if (frac == 1) for (var i = 0; i < LSubfr; i++) e[excAt + i] = Inter32(e, excAt + i - t0, Coef13, 16);
            else if (frac == -1) for (var i = 0; i < LSubfr; i++) e[excAt + i] = Inter32(e, excAt + i - t0, CoefM13, 15);
        }

        private void DLsp334(int i0, int i1, int i2)
        {
            var d1 = TetraAcelpTables.Dico1; var d2 = TetraAcelpTables.Dico2; var d3 = TetraAcelpTables.Dico3;
            var lsp = _lspNew;
            for (var k = 0; k < 3; k++) lsp[k] = d1[i0 * 3 + k];
            for (var k = 0; k < 3; k++) lsp[3 + k] = d2[i1 * 3 + k];
            for (var k = 0; k < 4; k++) lsp[6 + k] = d3[i2 * 4 + k];
            short temp = 917; temp = Sub(temp, lsp[2]); temp = Add(temp, lsp[3]);
            if (temp > 0) { temp = Shr(temp, 1); lsp[2] = Add(lsp[2], temp); lsp[3] = Sub(lsp[3], temp); }
            temp = 1245; temp = Sub(temp, lsp[5]); temp = Add(temp, lsp[6]);
            if (temp > 0) { temp = Shr(temp, 1); lsp[5] = Add(lsp[5], temp); lsp[6] = Sub(lsp[6], temp); }
            var bad = false;
            for (var i = 0; i < 9; i++) if (Sub(lsp[i], lsp[i + 1]) <= 0) bad = true;
            if (bad) for (var i = 0; i < 10; i++) lsp[i] = _lspOld[i];
        }

        /// <summary>Algebraic codebook vector (D_D4i60): four pulses placed by the index, filtered by F (a 64-sample zero margin precedes F in <paramref name="f"/>).</summary>
        private static void DD4i60(int index, int sign, int shift, short[] f, int fAt, short[] cod)
        {
            var pos0 = Shl(index & 31, 1);
            var pos1 = Shr(index & 224, 2); pos1 = Add(pos1, 2);
            var pos2 = Shr(index & 1792, 5); pos2 = Add(pos2, 4);
            var pos3 = Shr(index & 14336, 8); pos3 = Add(pos3, 6);
            var b = fAt - shift;
            for (var i = 0; i < LSubfr; i++)
            {
                var l = LMult0(f[b - pos0 + i], 2896);
                l = SubSh(l, f[b - pos1 + i], 11);
                l = AddSh(l, f[b - pos2 + i], 11);
                l = SubSh(l, f[b - pos3 + i], 11);
                if (sign != 0) l = LNegate(l);
                cod[i] = StoreHi(l, 5);
            }
        }

        private void DecEner(int index, int bfi, short[] a, int aOff, int plt, short[] code, out short gainPit, out short gainCod)
        {
            var lTmp = LpcGain(a, aOff);
            var expLpc = NormL(lTmp);
            var enerLpc = ExtractH(LShl(lTmp, expLpc));
            lTmp = 1;
            for (var i = 0; i < LSubfr; i++) lTmp = LMac0(lTmp, _oldExc[plt + i], _oldExc[plt + i]);
            var expPlt = NormL(lTmp);
            var enerPlt = ExtractH(LShl(lTmp, expPlt));
            lTmp = LMult0(enerPlt, enerLpc);
            expPlt = Add(expPlt, expLpc);
            Log2(lTmp, out var exp, out var frac);
            lTmp = LoadSh16(exp);
            lTmp = AddSh(lTmp, frac, 1);
            lTmp = SubSh16(lTmp, expPlt);
            lTmp = AddSh(lTmp, 1710, 8);
            lTmp = LShr(lTmp, 8);
            enerPlt = ExtractL(lTmp);

            lTmp = 0;
            for (var i = 0; i < LSubfr; i++) lTmp = LMac0(lTmp, code[i], code[i]);
            var enerC = ExtractH(lTmp);
            lTmp = LMult0(enerC, enerLpc);
            Log2(lTmp, out exp, out frac);
            lTmp = LoadSh16(exp);
            lTmp = AddSh(lTmp, frac, 1);
            lTmp = SubSh16(lTmp, expLpc);
            lTmp = SubSh(lTmp, 4434, 8);
            lTmp = LShr(lTmp, 8);
            enerC = ExtractL(lTmp);

            if (bfi != 0)
            {
                _lastEnerPit = Sub(_lastEnerPit, 128); if (_lastEnerPit < 0) _lastEnerPit = 0;
                _lastEnerCod = Sub(_lastEnerCod, 128); if (_lastEnerCod < 0) _lastEnerCod = 0;
            }
            else
            {
                lTmp = LoadSh(_lastEnerPit, 8); lTmp = AddSh(lTmp, _lastEnerCod, 7); lTmp = SubSh(lTmp, 768, 9); if (lTmp < 0) lTmp = 0;
                var predPit = StoreHi(lTmp, 7);
                lTmp = LoadSh(_lastEnerCod, 8); lTmp = AddSh(lTmp, _lastEnerPit, 7); lTmp = SubSh(lTmp, 768, 9); if (lTmp < 0) lTmp = 0;
                var predCod = StoreHi(lTmp, 7);
                var j = Shl(index, 1);
                _lastEnerPit = Add(TetraAcelpTables.EnergyTable[j], predPit);
                _lastEnerCod = Add(TetraAcelpTables.EnergyTable[j + 1], predCod);
                if (Sub(_lastEnerPit, 6912) > 0) _lastEnerPit = 6912;
                if (Sub(_lastEnerCod, 6400) > 0) _lastEnerCod = 6400;
            }

            lTmp = LoadSh(_lastEnerPit, 6); lTmp = SubSh(lTmp, enerPlt, 6); lTmp = AddSh(lTmp, 12, 15);
            LExtract(lTmp, out var e2, out var f2);
            lTmp = Pow2(e2, f2);
            if (LSub(lTmp, 4915) > 0) lTmp = 4915;
            gainPit = ExtractL(lTmp);
            lTmp = LoadSh(_lastEnerCod, 6); lTmp = SubSh(lTmp, enerC, 6);
            LExtract(lTmp, out e2, out f2);
            lTmp = Pow2(e2, f2);
            gainCod = ExtractL(lTmp);
        }

        private static readonly int[] BitNo = { 8, 9, 9, 8, 14, 1, 1, 6, 5, 14, 1, 1, 6, 5, 14, 1, 1, 6, 5, 14, 1, 1, 6 };

        /// <summary>
        /// Decodes one speech frame: <paramref name="bits"/> are the 137 speech bits (B1..B137, one per byte); <paramref name="badFrame"/> asks for concealment (the frame failed its check).
        /// Returns 240 samples (8 kHz, 16 bit).
        /// </summary>
        public short[] Decode(ReadOnlySpan<byte> bits, bool badFrame = false)
        {
            var parm = new short[23]; var pos = 0;
            for (var i = 0; i < 23; i++) { short v = 0; for (var k = 0; k < BitNo[i]; k++) { v = Shl(v, 1); if (bits[pos++] == 1) v += 1; } parm[i] = v; }
            return DecodeParams(parm, badFrame ? 1 : 0);
        }

        private short[] DecodeParams(short[] parm, int bfi)
        {
            var synth = new short[LFrame]; var aT = new short[Pp1 * 4]; var ap3 = new short[Pp1]; var ap4 = new short[Pp1];
            var zeroF = new short[LSubfr + 64]; const int F = 64; var code = new short[LSubfr + 4];

            if (bfi == 0)
            {
                DLsp334(parm[0], parm[1], parm[2]);
                for (var i = 0; i < 23; i++) _oldParm[i] = parm[i];
            }
            else
            {
                for (var i = 1; i < P; i++) _lspNew[i] = _lspOld[i];
                for (var i = 0; i < 23; i++) parm[i] = _oldParm[i];
            }
            var pi = 3;
            IntLpc4(_lspOld, _lspNew, aT);
            for (var i = 0; i < P; i++) _lspOld[i] = _lspNew[i];

            int t0 = 0, t0Frac = 0, t0Min = 0, t0Max;
            var aOff = 0;
            for (var iSubfr = 0; iSubfr < LFrame; iSubfr += LSubfr)
            {
                int index = parm[pi++];
                if (iSubfr == 0)
                {
                    if (bfi == 0)
                    {
                        if (index < 197)
                        {
                            var i = Add(index, 2); i = Mult(i, 10923);
                            t0 = Add(i, 19);
                            i = Add(t0, Add(t0, t0)); i = Sub(58, i);
                            t0Frac = Add(index, i);
                        }
                        else { t0 = Sub(index, 112); t0Frac = 0; }
                    }
                    else { t0 = _oldT0; t0Frac = 0; }
                    t0Min = Sub(t0, 5); if (t0Min < PitMin) t0Min = PitMin;
                    t0Max = Add(t0Min, 9);
                    if (t0Max > PitMax) { t0Max = PitMax; t0Min = Sub(t0Max, 9); }
                }
                else if (bfi == 0)
                {
                    int i = Add(index, 2); i = Mult(i, 10923); i = Sub(i, 1);
                    t0 = Add(t0Min, i);
                    i = Add(i, Add(i, i));
                    t0Frac = Sub(index, Add(i, 2));
                }

                PredLt(ExcBase + iSubfr, t0, t0Frac);

                PondAi(aT, aOff, _fGamma3, ap3); PondAi(aT, aOff, _fGamma4, ap4);
                for (var i = 0; i <= P; i++) zeroF[F + i] = ap3[i];
                for (var i = Pp1; i < LSubfr; i++) zeroF[F + i] = 0;
                SynFilt(ap4, 0, zeroF, F, zeroF, F, LSubfr, zeroF, F + Pp1, false);
                for (var i = t0; i < LSubfr; i++) { var temp = Mult(zeroF[F + i - t0], 26216); zeroF[F + i] = Add(zeroF[F + i], temp); }

                index = parm[pi++]; int signCode = parm[pi++], shiftCode = parm[pi++];
                DD4i60(index, signCode, shiftCode, zeroF, F, code);

                index = parm[pi++];
                DecEner(index, bfi, aT, aOff, ExcBase + iSubfr, code, out var gainPit, out var gainCod);

                for (var i = 0; i < LSubfr; i++)
                {
                    var lt = LMult0(_oldExc[ExcBase + iSubfr + i], gainPit);
                    lt = LMac0(lt, code[i], gainCod);
                    _oldExc[ExcBase + iSubfr + i] = ExtractL(LShrR(lt, 12));
                }
                SynFilt(aT, aOff, _oldExc, ExcBase + iSubfr, synth, iSubfr, LSubfr, _memSyn, 0, true);
                aOff += Pp1;
            }
            for (var i = 0; i < PitMax + LInter; i++) _oldExc[i] = _oldExc[i + LFrame];
            _oldT0 = (short)t0;
            for (var i = 0; i < LFrame; i++) synth[i] = Add(synth[i], synth[i]);       // post-processing: gain of two
            return synth;
        }
    }
}
