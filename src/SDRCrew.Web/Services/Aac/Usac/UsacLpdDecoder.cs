using System;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>DCT-IV (unnormalised: y[n] = sum x[k] cos(pi/N (k+1/2)(n+1/2))) of any size 2^a 3^b 5^c via an N/2-point complex FFT.</summary>
    internal sealed class UsacDct4
    {
        private readonly int _n; private readonly MixedFft _fft; private readonly float[] _preRe, _preIm, _postRe, _postIm, _re, _im;
        public UsacDct4(int n)
        {
            _n = n; var h = n / 2; _fft = new MixedFft(h);
            _preRe = new float[h]; _preIm = new float[h]; _postRe = new float[h]; _postIm = new float[h]; _re = new float[h]; _im = new float[h];
            for (var i = 0; i < h; i++)
            {
                var a = -Math.PI * (i + 0.25) / n; _preRe[i] = (float)Math.Cos(a); _preIm[i] = (float)Math.Sin(a);
                var b = -Math.PI * i / n; _postRe[i] = (float)Math.Cos(b); _postIm[i] = (float)Math.Sin(b);
            }
        }

        public void Transform(float[] x, float[] u)
        {
            var m = _n; var h = m / 2;
            for (var i = 0; i < h; i++)
            {
                float a = x[2 * i], b = x[m - 1 - 2 * i];
                _re[i] = a * _preRe[i] - b * _preIm[i]; _im[i] = a * _preIm[i] + b * _preRe[i];
            }
            _fft.Transform(_re, _im);
            for (var k = 0; k < h; k++)
            {
                var zr = _re[k] * _postRe[k] - _im[k] * _postIm[k]; var zi = _re[k] * _postIm[k] + _im[k] * _postRe[k];
                u[2 * k] = zr; u[m - 1 - 2 * k] = -zi;
            }
        }
    }

    /// <summary>
    /// Linear prediction domain core of USAC (ACELP and TCX sub frames, LPC quantisation by algebraic VQ, FAC, bass post filter) for one channel.
    /// Port of ixheaacd_lpc.c, ixheaacd_lpc_dec.c, ixheaacd_acelp_decode.c, ixheaacd_tcx_fwd_alcnx.c, ixheaacd_tcx_fwd_mdct.c, ixheaacd_fwd_alias_cnx.c
    /// of Ittiam libxaac (Apache-2.0, see THIRD_PARTY_NOTICES.md), in floating point. Sample values are in 16 bit PCM units (full scale 32768).
    /// </summary>
    internal sealed class UsacLpdDecoder
    {
        private const int Order = UsacLpdTools.Order, LenSubfr = UsacLpdTools.LenSubfr, FacLen = UsacLpdTools.FacLength;
        private const int MaxPitch = UsacLpdTools.MaxPitch, SynthDelayLmax = UsacLpdTools.SynthDelayLmax, InterLp = UsacLpdTools.InterLpFilOrder + 1;
        private const float Preemph = UsacLpdTools.PreemphFilt;

        private readonly int _ccfl, _lenSubfrm, _numSubfr, _numSubfrInSuper, _numSubfrBy2, _synthDelay, _fscale;

        // ---- state of the decoder ("st" of the reference)
        public int ModePrev = -1;
        private readonly float[] _synthPrev = new float[MaxPitch + SynthDelayLmax];
        private readonly float[] _xcitationPrev = new float[MaxPitch + InterLp];
        private readonly int[] _pitchPrev = new int[7];
        private readonly float[] _gainPrev = new float[7];
        private readonly float[] _lpPrev = new float[2 * (Order + 1)];
        private readonly float[] _excPrev = new float[1 + 2 * FacLen];
        private readonly float[] _bpfPrev = new float[UsacLpdTools.FilterDelay + LenSubfr];
        private float _facGain; private readonly float[] _facFdData = new float[FacLen / 4];
        private readonly float[] _lsfPrev = new float[Order], _lspOld = new float[Order];
        private float _gainThreshold; private int _bpfActivePrev;
        private readonly float[] _fdSynthBuf = new float[3 * 256 + 1 + Order];     // fd_synth = _fdSynthBuf[256 ..]

        // ---- work buffers
        private readonly float[] _synthBuf = new float[1883], _excBuf = new float[1453], _lpFlt = new float[290];
        private readonly int[] _pitch = new int[25]; private readonly float[] _pitchGain = new float[25];
        private readonly System.Collections.Generic.Dictionary<int, UsacDct4> _dct = new();

        public UsacLpdDecoder(int ccfl, int coreSampleRate)
        {
            _ccfl = ccfl; _lenSubfrm = ccfl / 4; _numSubfr = 4 * ccfl / 1024; _numSubfrInSuper = 4 * _numSubfr; _numSubfrBy2 = _numSubfrInSuper / 2 - 1; _synthDelay = _numSubfrBy2 * LenSubfr;
            _fscale = coreSampleRate;
            ResetAcelp(null, false);
        }

        /// <summary>Reproduce a quirk of the libxaac reference for core frame length 768 (ACELP frame after TCX): see AcelpFrame. Off by default.</summary>
        public static bool ReferenceCompat;
        public int LenSubfrm => _lenSubfrm; public int NumSubfr => _numSubfr;

        private UsacDct4 Dct(int n) { if (!_dct.TryGetValue(n, out var d)) _dct[n] = d = new UsacDct4(n); return d; }

        /// <summary>
        /// acelp_mdct: unnormalised DCT-IV (y[k] = sum z[n] cos(pi/N (n+1/2)(k+1/2))) of the sequence z that is stored as x = [z0, z2, z4, ... | z(N-1), z(N-3), ...]
        /// (the order produced by noise_shaping and by the FAC data arrangement), natural order output.
        /// </summary>
        private void Dct4(float[] x, float[] y, int n)
        {
            var z = new float[n];
            for (var i = 0; i < n / 2; i++) { z[2 * i] = x[i]; z[n - 1 - 2 * i] = x[n / 2 + i]; }
            Dct(n).Transform(z, y);
        }

        // reset_acelp_data: the decoder enters the LPD part from the start of the stream (no earlier FD frame, overlap empty)
        public void ResetAcelp(float[]? overlap, bool wasLastShort)
        {
            ModePrev = wasLastShort ? -2 : -1;
            for (var i = 0; i < 7; i++) { _pitchPrev[i] = 64; _gainPrev[i] = 0; }
            _bpfActivePrev = 0;
            Array.Clear(_excPrev);
            if (overlap != null)
            {
                var fl = wasLastShort ? _ccfl / 16 : _lenSubfrm / 2;
                var win = SineWindow(2 * fl);
                for (var i = 0; i < 2 * fl; i++) overlap[_ccfl / 2 - fl + i] *= win[2 * fl - 1 - i];
                for (var i = 0; i < _ccfl / 2 - fl; i++) overlap[_ccfl / 2 + fl + i] = 0;
                for (var i = 0; i < 2 * fl + 1; i++) _excPrev[_lenSubfrm / 2 - fl + i] = overlap[i + _ccfl / 2 - fl - 1];
            }
        }

        /// <summary>fix2flt_data: clears the filter memories when the LPD part starts after a frequency domain frame.</summary>
        public void ClearMemories()
        {
            Array.Clear(_lpPrev); Array.Clear(_xcitationPrev); Array.Clear(_synthPrev); Array.Clear(_bpfPrev);
            _gainThreshold = 0;      // exc_prev is kept: ResetAcelp has just set it from the overlap
        }

        private static readonly System.Collections.Generic.Dictionary<int, float[]> Sine = new();
        private static float[] SineWindow(int n)
        {
            lock (Sine)
            {
                if (Sine.TryGetValue(n, out var w)) return w;
                w = new float[n]; for (var i = 0; i < n; i++) w[i] = (float)Math.Sin(Math.PI * (i + 0.5) / (2.0 * n)); Sine[n] = w; return w;
            }
        }

        private static float RandomSign(ref uint seed)
        {
            seed = unchecked(seed * 69069u + 5u);
            return (seed & 0x10000) != 0 ? -1f : 1f;
        }

        // ======================================================================================================================================
        // LSF decoding (ixheaacd_lpc_dec.c)

        private static readonly float[] FactorTable = { 60.0f, 65.0f, 64.0f, 63.0f };
        private const float LsfGap = 50.0f, FreqMax = 6400.0f, FreqDiv = 400.0f;

        private static void LsfWeight2St(float[] lsf, int off, float[] w, int mode)
        {
            var d = new float[Order + 1];
            d[0] = lsf[off]; d[Order] = FreqMax - lsf[off + Order - 1];
            for (var i = 1; i < Order; i++) d[i] = lsf[off + i] - lsf[off + i - 1];
            for (var i = 0; i < Order; i++) w[i] = (float)((FactorTable[mode] * Math.Sqrt(d[i] * d[i + 1])) / FreqDiv);
        }

        private static int DecodingAvqTool(int[] readArr, int off, int[] nvecq)
        {
            var kv0 = new int[8]; var position = 2;
            for (var k = 0; k < 2; k++)
            {
                var qn = readArr[off + k]; int cbIdx; int[] kvArr; int kvOff;
                if (qn > 0) { cbIdx = readArr[off + position++]; kvArr = readArr; kvOff = off + position; position += 8; }
                else { cbIdx = 0; kvArr = kv0; kvOff = 0; }
                UsacAvq.RotatedGossetMtxDec(qn, cbIdx, kvArr, kvOff, nvecq, k * 8);
            }
            return position;
        }

        private static int AvqFirstApproxAbs(float[] lsf, int lo, int[] indx, int io)
        {
            var avq = new int[Order]; var position = 1;
            var wBase = indx[io] * Order;
            for (var i = 0; i < Order; i++) lsf[lo + i] = UsacLpdTables.DicoLsfAbs8b[indx[io] * Order + i];
            position += DecodingAvqTool(indx, io + position, avq);
            var lsfMin = LsfGap;
            for (var i = 0; i < Order; i++)
            {
                lsf[lo + i] += UsacLpdTables.WeightTableAvq[wBase + i] * avq[i];
                if (lsf[lo + i] < lsfMin) lsf[lo + i] = lsfMin;
                lsfMin = lsf[lo + i] + LsfGap;
            }
            lsfMin = FreqMax - LsfGap;
            for (var i = Order - 1; i >= 0; i--)
            {
                if (lsf[lo + i] > lsfMin) lsf[lo + i] = lsfMin;
                lsfMin = lsf[lo + i] - LsfGap;
            }
            return position;
        }

        private static int AvqFirstApproxRel(float[] lsf, int lo, int[] indx, int io, int mode)
        {
            var w = new float[Order]; var avq = new int[Order];
            LsfWeight2St(lsf, lo, w, mode);
            var position = DecodingAvqTool(indx, io, avq);
            var lsfMin = LsfGap;
            for (var i = 0; i < Order; i++)
            {
                lsf[lo + i] += w[i] * avq[i];
                if (lsf[lo + i] < lsfMin) lsf[lo + i] = lsfMin;
                lsfMin = lsf[lo + i] + LsfGap;
            }
            return position;
        }

        private static void AlgVecDequant(UsacLpdFrame f, bool firstLpd, float[] lsf)
        {
            var idx = f.LpcIdx; var p = 0; var mod = f.Mod;
            p += AvqFirstApproxAbs(lsf, 4 * Order, idx, p);
            if (firstLpd)
            {
                var mode = idx[p++];
                int pos = 0;
                if (mode == 0) pos = AvqFirstApproxAbs(lsf, 0, idx, p);
                else if (mode == 1) { for (var i = 0; i < Order; i++) lsf[i] = lsf[4 * Order + i]; pos = AvqFirstApproxRel(lsf, 0, idx, p, 3); }
                p += pos;
            }
            if (mod[0] < 3)
            {
                var mode = idx[p++]; int pos = 0;
                if (mode == 0) pos = AvqFirstApproxAbs(lsf, 2 * Order, idx, p);
                else if (mode == 1) { for (var i = 0; i < Order; i++) lsf[2 * Order + i] = lsf[4 * Order + i]; pos = AvqFirstApproxRel(lsf, 2 * Order, idx, p, 3); }
                p += pos;
            }
            if (mod[0] < 2)
            {
                var mode = idx[p++];
                if (mode == 1) { for (var i = 0; i < Order; i++) lsf[Order + i] = 0.5f * (lsf[i] + lsf[2 * Order + i]); }
                else
                {
                    int pos = 0;
                    if (mode == 0) pos = AvqFirstApproxAbs(lsf, Order, idx, p);
                    else if (mode == 2) { for (var i = 0; i < Order; i++) lsf[Order + i] = lsf[2 * Order + i]; pos = AvqFirstApproxRel(lsf, Order, idx, p, 2); }
                    p += pos;
                }
            }
            if (mod[2] < 2)
            {
                var mode = idx[p++]; int pos = 0;
                if (mode == 0) pos = AvqFirstApproxAbs(lsf, 3 * Order, idx, p);
                else if (mode == 1) { for (var i = 0; i < Order; i++) lsf[3 * Order + i] = 0.5f * (lsf[2 * Order + i] + lsf[4 * Order + i]); pos = AvqFirstApproxRel(lsf, 3 * Order, idx, p, 1); }
                else if (mode == 2) { for (var i = 0; i < Order; i++) lsf[3 * Order + i] = lsf[2 * Order + i]; pos = AvqFirstApproxRel(lsf, 3 * Order, idx, p, 2); }
                else if (mode == 3) { for (var i = 0; i < Order; i++) lsf[3 * Order + i] = lsf[4 * Order + i]; pos = AvqFirstApproxRel(lsf, 3 * Order, idx, p, 2); }
                p += pos;
            }
        }

        private static void Lsf2Lsp(float[] lsf, float[] lsp) { for (var i = 0; i < Order; i++) lsp[i] = (float)Math.Cos((double)lsf[i] * (Math.PI / 6400.0)); }
        private static void Lsp2Lsf(float[] lsp, float[] lsf, int off) { for (var i = 0; i < Order; i++) lsf[off + i] = (float)(Math.Acos(lsp[i]) * (6400.0 / Math.PI)); }

        // ======================================================================================================================================
        // ACELP

        private static void AddPulse1(int idx, int m, int offset, int track, float[] code)
        {
            var mask = (1 << m) - 1; var spPos = (idx & mask) + offset; var sign = (idx >> m) & 1; var mm = (spPos << 2) + track;
            code[mm] += sign == 1 ? -1.0f : 1.0f;
        }

        private static void AddPulse2(int idx, int m, int offset, int track, float[] code)
        {
            var mask = (1 << m) - 1;
            var p0 = ((idx >> m) & mask) + offset; var p1 = (idx & mask) + offset; var sign = (idx >> (2 * m)) & 1;
            var m0 = (p0 << 2) + track; var m1 = (p1 << 2) + track;
            if (p1 - p0 < 0)
            {
                if (sign == 1) { code[m0] -= 1.0f; code[m1] += 1.0f; } else { code[m0] += 1.0f; code[m1] -= 1.0f; }
            }
            else
            {
                if (sign == 1) { code[m0] -= 1.0f; code[m1] -= 1.0f; } else { code[m0] += 1.0f; code[m1] += 1.0f; }
            }
        }

        private static void AddPulse3(int idx, int m, int offset, int track, float[] code)
        {
            var mask = (1 << (2 * m - 1)) - 1; var idx2 = idx & mask; var j = offset;
            if (((idx >> (2 * m - 1)) & 1) == 1) j += 1 << (m - 1);
            AddPulse2(idx2, m - 1, j, track, code);
            mask = (1 << (m + 1)) - 1;
            AddPulse1((idx >> (2 * m)) & mask, m, offset, track, code);
        }

        private static void AddPulse4Section(int index, int offset, int track, float[] code)
        {
            var idx2 = index & 31; var j = offset;
            if (((index >> 5) & 1) == 1) j += 4;
            AddPulse2(idx2, 2, j, track, code);
            idx2 = (index >> 6) & 127;
            AddPulse2(idx2, 3, offset, track, code);
        }

        private static void AddPulse4(int idx4, int track, float[] code)
        {
            switch ((idx4 >> 14) & 3)
            {
                case 0:
                    if (((idx4 >> 13) & 1) == 0) AddPulse4Section(idx4, 0, track, code); else AddPulse4Section(idx4, 8, track, code);
                    break;
                case 1: AddPulse1(idx4 >> 10, 3, 0, track, code); AddPulse3(idx4, 3, 8, track, code); break;
                case 2: AddPulse2(idx4 >> 7, 3, 0, track, code); AddPulse2(idx4, 3, 8, track, code); break;
                default: AddPulse3(idx4 >> 4, 3, 0, track, code); AddPulse1(idx4, 3, 8, track, code); break;
            }
        }

        private static void AddPulseList(int pos, int track, float[] code)
        {
            var i = ((pos & 15) << 2) + track;
            code[i] = (short)(code[i] + ((pos & 16) == 0 ? 1.0f : -1.0f));
        }

        private static void Decode1pN1(int index, int n, int offset, out int pos)
        {
            var mask = (1 << n) - 1; pos = (index & mask) + offset;
            if (((index >> n) & 1) == 1) pos += 16;
        }

        private static void DecodePulsesPerTrack(int[] cb, int bits, float[] code)
        {
            Array.Clear(code, 0, 64);
            int t, index;
            if (bits == 12)
            {
                for (t = 0; t < 4; t += 2)
                {
                    var off = cb[2 * (t / 2)]; index = cb[2 * (t / 2) + 1];
                    Decode1pN1(index, 4, 0, out var pos); AddPulseList(pos, 2 * off + t / 2, code);
                }
            }
            else if (bits == 16)
            {
                var i = 0; var off = cb[i++]; off = off == 0 ? 1 : 3;
                for (t = 0; t < 4; t++)
                    if (t != off) { index = cb[i++]; Decode1pN1(index, 4, 0, out var pos); AddPulseList(pos, t, code); }
            }
            else if (bits == 20) { for (t = 0; t < 4; t++) AddPulse1(cb[t], 4, 0, t, code); }
            else if (bits == 28) { for (t = 0; t < 2; t++) AddPulse2(cb[t], 4, 0, t, code); for (t = 2; t < 4; t++) AddPulse1(cb[t], 4, 0, t, code); }
            else if (bits == 36) { for (t = 0; t < 4; t++) AddPulse2(cb[t], 4, 0, t, code); }
            else if (bits == 44) { for (t = 0; t < 2; t++) AddPulse3(cb[t], 4, 0, t, code); for (t = 2; t < 4; t++) AddPulse2(cb[t], 4, 0, t, code); }
            else if (bits == 52) { for (t = 0; t < 4; t++) AddPulse3(cb[t], 4, 0, t, code); }
            else if (bits == 64) { for (t = 0; t < 4; t++) AddPulse4((cb[t] << 14) + cb[t + 4], t, code); }
        }

        // adaptive codebook: interpolated past excitation (ixheaacd_cb_exc_calc)
        private static void CbExcCalc(Fp x, int pitchLag, int frac)
        {
            var x0 = -pitchLag; frac = -frac;
            if (frac < 0) { frac += 4; x0--; }
            var filt = UsacLpdTables.InterpolFilt;
            for (var j = 0; j < LenSubfr + 1; j++)
            {
                var x1 = x0++; var x2 = x1 + 1;
                var c1 = frac; var c2 = 4 - frac; float s = 0f;
                for (var i = 0; i < UsacLpdTools.InterLpFilOrder; i++, c1 += 4, c2 += 4)
                    s += x[x1--] * filt[c1] + x[x2++] * filt[c2];
                x[j] = s;
            }
        }

        private static readonly short[] CodeBitsTable = { 20, 28, 36, 44, 52, 64, 12, 16 };

        private void AcelpFrame(UsacLpdFrame f, int k, Fp lpFilt, float stabilityFactor)
        {
            var lenSubfr = _lenSubfrm; var facLength = lenSubfr / 2;
            var synthSignal = new Fp(_synthBuf, lenSubfr * k + MaxPitch + _synthDelay);
            var xcit = new Fp(_excBuf, lenSubfr * k + MaxPitch + InterLp);
            var code = new float[LenSubfr]; var synthTemp = new float[128 + 16]; var postExc = new float[LenSubfr];
            var iOffset = (_fscale * UsacLpdTools.Tmin + 6400) / 12800 - UsacLpdTools.Tmin;
            var coreMode = f.AcelpCoreMode;
            var pitchPtr = k * _numSubfr + _numSubfrBy2;

            if (ModePrev > 0)
            {
                var x = new float[FacLen]; var xn2 = new float[2 * FacLen + 16];
                for (var i = 0; i < facLength / 2; i++)
                {
                    x[i] = _facGain * f.Fac[k * FacLen + 2 * i];
                    x[facLength / 2 + i] = _facGain * f.Fac[k * FacLen + facLength - 2 * i - 1];
                }
                for (var i = 0; i < facLength / 8; i++) { x[i] *= _facFdData[2 * i]; x[facLength - i - 1] *= _facFdData[2 * i + 1]; }
                var y = new float[facLength]; Dct4(x, y, facLength);
                var sc = 2.0f / facLength;
                for (var i = 0; i < facLength; i++) xn2[facLength + i] = sc * y[i];
                Array.Clear(xn2, 0, facLength);
                UsacLpdTools.LpcWtSynthesis(new Fp(_lpPrev), new Fp(xn2, facLength), facLength);
                for (var i = 0; i < 2 * facLength; i++) xn2[i] += synthSignal[i - 2 * facLength];
                for (var i = 0; i < facLength; i++) synthSignal[i - facLength] = xn2[facLength + i];
                UsacLpdTools.Preemphasis(new Fp(xn2), Preemph, 2 * facLength, 0f);
                var ttt = facLength % LenSubfr;
                // libxaac reads the LPC sets for this residual from the struct that holds lp_flt_coeff_a_prev, followed by exc_prev (ReferenceCompat); that is only reached for a core frame length of 768
                var lpArr = _lpPrev;
                if (ReferenceCompat) { lpArr = new float[_lpPrev.Length + _excPrev.Length]; Array.Copy(_lpPrev, lpArr, _lpPrev.Length); Array.Copy(_excPrev, 0, lpArr, _lpPrev.Length, _excPrev.Length); }
                var lp = new Fp(lpArr);
                if (ttt != 0) { UsacLpdTools.Residual(lp, new Fp(xn2, facLength), xcit + (facLength - 2 * facLength), ttt, 1); lp = lp + (Order + 1); }
                var loops = ReferenceCompat ? (facLength + ttt) / LenSubfr : (facLength - ttt) / LenSubfr;
                UsacLpdTools.Residual(lp, new Fp(xn2, facLength + ttt), xcit + (ttt - facLength), LenSubfr, loops);
            }

            for (var i = 0; i < Order; i++) synthTemp[i] = synthSignal[i - Order] - Preemph * synthSignal[i - Order - 1];

            var pitchMin = UsacLpdTools.Tmin + iOffset; var pitchFr2 = UsacLpdTools.Tfr2 - iOffset; var pitchFr1 = UsacLpdTools.Tfr1;
            var pitchMax = UsacLpdTools.Tmax + 6 * iOffset;
            var pitchLag = 0; var pitchLagFrac = 0; var pitchLagMin = 0; var subfrNb = 0;
            var lpf = lpFilt;
            for (var subfrIdx = 0; subfrIdx < lenSubfr; subfrIdx += LenSubfr)
            {
                var pitchFlag = subfrIdx;
                if (lenSubfr == 256 && subfrIdx == 2 * LenSubfr) pitchFlag = 0;
                var index = f.AcbIndex[k * 4 + subfrNb];
                if (pitchFlag == 0)
                {
                    if (index < (pitchFr2 - pitchMin) * 4) { pitchLag = pitchMin + index / 4; pitchLagFrac = index - (pitchLag - pitchMin) * 4; }
                    else if (index < (pitchFr2 - pitchMin) * 4 + (pitchFr1 - pitchFr2) * 2)
                    {
                        index -= (pitchFr2 - pitchMin) * 4;
                        pitchLag = pitchFr2 + index / 2; pitchLagFrac = index - (pitchLag - pitchFr2) * 2; pitchLagFrac *= 2;
                    }
                    else { pitchLag = index + pitchFr1 - (pitchFr2 - pitchMin) * 4 - (pitchFr1 - pitchFr2) * 2; pitchLagFrac = 0; }
                    pitchLagMin = pitchLag - 8; if (pitchLagMin < pitchMin) pitchLagMin = pitchMin;
                    var pitchLagMax = pitchLagMin + 15;
                    if (pitchLagMax > pitchMax) { pitchLagMax = pitchMax; pitchLagMin = pitchLagMax - 15; }
                }
                else { pitchLag = pitchLagMin + index / 4; pitchLagFrac = index - (pitchLag - pitchLagMin) * 4; }

                CbExcCalc(xcit + subfrIdx, pitchLag, pitchLagFrac);
                var meanEnerCode = f.MeanEnergy[k] * 12.0f + 18.0f;

                if (f.LtpFilteringFlag[k * 4 + subfrNb] == 0)
                {
                    for (var i = 0; i < LenSubfr; i++)
                        code[i] = (float)(0.18 * xcit[i - 1 + subfrIdx] + 0.64 * xcit[i + subfrIdx] + 0.18 * xcit[i + 1 + subfrIdx]);
                    for (var i = 0; i < LenSubfr; i++) xcit[subfrIdx + i] = code[i];
                }
                DecodePulsesPerTrack(f.IcbIndex[k * 4 + subfrNb], CodeBitsTable[coreMode], code);

                UsacLpdTools.Preemphasis(new Fp(code), 0.3f, LenSubfr, 0f);
                var pi = pitchLag; if (pitchLagFrac > 2) pi++;
                if (pi >= 0) for (var i = pi; i < LenSubfr; i++) code[i] += code[i - pi] * 0.85f;

                index = f.Gains[k * 4 + subfrNb];
                // decode gains
                float innovEnergy = 0.01f;
                for (var i = 0; i < LenSubfr; i++) innovEnergy += code[i] * code[i];
                var avg = (float)(10.0 * Math.Log10(innovEnergy / (float)LenSubfr));
                var estGain = meanEnerCode - avg;
                estGain = (float)Math.Pow(10.0, 0.05 * estGain);
                var pitchGain = UsacLpdTables.IntLeaveGain[index * 2];
                var gainCode = UsacLpdTables.IntLeaveGain[index * 2 + 1] * estGain;

                float pitchEnergy = 0f;
                for (var i = 0; i < LenSubfr; i++) pitchEnergy += xcit[i + subfrIdx] * xcit[i + subfrIdx];
                pitchEnergy *= pitchGain * pitchGain;
                innovEnergy *= gainCode * gainCode;
                var rv = (float)((pitchEnergy - innovEnergy) / (pitchEnergy + innovEnergy));

                for (var i = 0; i < LenSubfr; i++) postExc[i] = pitchGain * xcit[i + subfrIdx];
                for (var i = 0; i < LenSubfr; i++) xcit[i + subfrIdx] = pitchGain * xcit[i + subfrIdx] + gainCode * code[i];

                pi = pitchLag; if (pitchLagFrac > 2) pi++;
                if (pi > pitchMax) pi = pitchMax;
                _pitch[pitchPtr] = pi; _pitchGain[pitchPtr] = pitchGain; pitchPtr++;

                var voicing = (float)(0.5 * (1.0 - rv));
                var gainSmoothFactor = stabilityFactor * voicing;
                var gainCode0 = gainCode;
                if (gainCode0 < _gainThreshold) { gainCode0 = (float)(gainCode0 * 1.19); if (gainCode0 > _gainThreshold) gainCode0 = _gainThreshold; }
                else { gainCode0 = (float)(gainCode0 / 1.19); if (gainCode0 < _gainThreshold) gainCode0 = _gainThreshold; }
                _gainThreshold = gainCode0;
                var gainSmooth = (float)(gainSmoothFactor * gainCode0 + (1.0 - gainSmoothFactor) * gainCode);
                for (var i = 0; i < LenSubfr; i++) code[i] *= gainSmooth;
                var cpe = (float)(0.125 * (1.0 + rv));
                postExc[0] += code[0] - cpe * code[1];
                for (var i = 1; i < LenSubfr - 1; i++) postExc[i] += code[i] - cpe * (code[i - 1] + code[i + 1]);
                postExc[LenSubfr - 1] += code[LenSubfr - 1] - cpe * code[LenSubfr - 2];

                UsacLpdTools.Synthesis(lpf, new Fp(postExc), synthSignal + subfrIdx, LenSubfr, new Fp(synthTemp));
                for (var i = 0; i < Order; i++) synthTemp[i] = synthSignal[subfrIdx + LenSubfr - Order + i];
                lpf = lpf + (Order + 1);
                subfrNb++;
            }

            UsacLpdTools.Deemphasis(synthSignal, lenSubfr, synthSignal[-1]);
            Array.Clear(synthTemp, 16, 128);
            UsacLpdTools.Synthesis1(lpf, new Fp(synthTemp, 16), 128);
            lpf = lpf + (-2 * (Order + 1));
            for (var i = 0; i < 2 * (Order + 1); i++) _lpPrev[i] = lpf[i];
            for (var i = 0; i < 1 + facLength; i++) _excPrev[i] = synthSignal[lenSubfr - (1 + facLength) + i];
            for (var i = 0; i < facLength; i++) _excPrev[1 + facLength + i] = synthTemp[16 + i];
            UsacLpdTools.Deemphasis(new Fp(_excPrev, 1 + facLength), facLength, synthSignal[lenSubfr - 1]);
        }

        // ======================================================================================================================================
        // TCX

        private static void LowFqDeemphasis(float[] x, int lg, float[] gains)
        {
            var k = 8; var iMax = lg / 4; var max = 0.01f;
            for (var i = 0; i < iMax; i += k)
            {
                var rm = 0.01f; for (var j = i; j < i + k; j++) rm += x[j] * x[j];
                if (rm > max) max = rm;
            }
            var factor = 0.1f;
            for (var i = 0; i < iMax; i += k)
            {
                var rm = 0.01f; for (var j = i; j < i + k; j++) rm += x[j] * x[j];
                rm = (float)Math.Sqrt(rm / max);
                if (rm > factor) factor = rm;
                for (var j = i; j < i + k; j++) x[j] *= factor;
                gains[i / k] = factor;
            }
        }

        // gains of 1/A(z) at the odd frequencies (k+1/2) pi / (lg) of a lg-point grid (ixheaacd_lpc_to_td)
        private static void LpcToTd(Fp coeff, float[] gains, int lg)
        {
            var sizeN = 2 * lg;
            for (var k = 0; k < sizeN / 2; k++)
            {
                double re = 0, im = 0;
                for (var n = 0; n <= Order; n++)
                {
                    var ang = Math.PI * n * (2 * k + 1) / sizeN;
                    re += coeff[n] * Math.Cos(ang); im -= coeff[n] * Math.Sin(ang);
                }
                gains[k] = (float)(1.0f / (Math.Sqrt(re * re + im * im) + 1.1920929e-7f));
            }
        }

        private static void NoiseShaping(float[] r, int lg, int m, float[] g1, float[] g2)
        {
            var k = lg / m; var rrPrev = 0f; float a = 0, b = 0; var rr = new float[lg];
            Array.Copy(r, rr, lg);
            for (var i = 0; i < lg; i++)
            {
                if (i % k == 0)
                {
                    a = 2.0f * g1[i / k] * g2[i / k] / (g1[i / k] + g2[i / k]);
                    b = (g2[i / k] - g1[i / k]) / (g1[i / k] + g2[i / k]);
                }
                rr[i] = a * rr[i] + b * rrPrev; rrPrev = rr[i];
            }
            for (var i = 0; i < lg / 2; i++) { r[i] = rr[2 * i]; r[lg / 2 + i] = rr[lg - 2 * i - 1]; }
        }

        // acelp_mdct_main: DCT-IV of l+m values folded into 2l+m values
        private void MdctMain(float[] x, float[] o, int l, int m)
        {
            var y = new float[l + m]; Dct4(x, y, l + m);
            for (var i = 0; i < m / 2; i++) o[l + m / 2 - 1 - i] = -y[m / 2 + l / 2 + i];
            for (var i = 0; i < l / 2; i++) { o[i] = y[m + l / 2 + i]; o[l - 1 - i] = -y[m + l / 2 + i]; }
            for (var i = 0; i < m / 2; i++) o[l + m / 2 + i] = -y[m / 2 + l / 2 - 1 - i];
            for (var i = 0; i < l / 2; i++) { o[l + m + i] = -y[l / 2 - 1 - i]; o[2 * l + m - 1 - i] = -y[l / 2 - 1 - i]; }
        }

        private void TcxFrame(UsacLpdFrame f, int frameIndex, Fp lpA, int lg, ref uint seed)
        {
            var lenSub = _lenSubfrm; var facLength = lenSub / 2;
            var exc = new Fp(_excBuf, lenSub * frameIndex + MaxPitch + InterLp);
            var synth = new Fp(_synthBuf, lenSub * frameIndex + MaxPitch + _synthDelay);
            var facLengthPrev = ModePrev == -2 ? _ccfl / 16 : facLength;
            var sineWindow = SineWindow(2 * facLength); var sineWindowPrev = SineWindow(2 * facLengthPrev);
            var xnBuf = new float[lg + 2 * FacLen + 32]; var xn = new Fp(xnBuf, facLength);

            if (ModePrev != 0)
            {
                if (ModePrev > 0)
                    for (var i = 0; i < 2 * facLengthPrev; i++) _excPrev[i + facLength - facLengthPrev + 1] *= sineWindowPrev[2 * facLengthPrev - 1 - i];
                for (var i = 0; i < facLength - facLengthPrev; i++) _excPrev[i + facLength + facLengthPrev + 1] = 0f;
            }

            var noiseLevel = 0.0625f * (8.0f - f.NoiseFactor[frameIndex]);
            var quantOff = 0; for (var i = 0; i < frameIndex; i++) quantOff += f.TcxLg[i];
            var x = new float[lg];
            for (var i = 0; i < lg; i++) x[i] = f.Quant[quantOff + i];
            for (var i = lg / 6; i < lg; i += 8)
            {
                var maxK = Math.Min(lg, i + 8); var tmp = 0f;
                for (var k = i; k < maxK; k++) tmp += f.Quant[quantOff + k] * f.Quant[quantOff + k];
                if (tmp == 0f) for (var k = i; k < maxK; k++) x[k] = noiseLevel * RandomSign(ref seed);
            }
            var alfd = new float[32];
            LowFqDeemphasis(x, lg, alfd);

            var iAp = new float[Order + 1];
            var gain1 = new float[lenSub / 4 + 1]; var gain2 = new float[lenSub / 4 + 1];
            UsacLpdTools.WeightLpc(lpA + (Order + 1), new Fp(iAp)); LpcToTd(new Fp(iAp), gain1, lenSub / 4);
            UsacLpdTools.WeightLpc(lpA + 2 * (Order + 1), new Fp(iAp)); LpcToTd(new Fp(iAp), gain2, lenSub / 4);

            var energy = 0.01f; for (var i = 0; i < lg; i++) energy += x[i] * x[i];
            var temp = (float)Math.Sqrt(energy) / lg;
            var gainTcx = (float)Math.Pow(10.0f, f.GlobalGain[frameIndex] / 28.0f) / (temp * 2.0f);

            NoiseShaping(x, lg, lenSub / 4, gain1, gain2);
            MdctMain(x, xnBuf, 2 * facLength, lg - 2 * facLength);
            var sc = 2.0f / lg; for (var i = 0; i < lg + 2 * facLength; i++) xnBuf[i] *= sc;

            _facGain = gainTcx * 0.5f * (float)Math.Sqrt((float)facLength / lg);
            for (var i = 0; i < facLength / 4; i++) _facFdData[i] = alfd[i * lg / (8 * facLength)];

            var xn1 = new float[2 * FacLen + 16];
            if (ModePrev == 0)
            {
                var facWindow = new float[2 * FacLen];
                for (var i = 0; i < facLengthPrev; i++)
                {
                    facWindow[i] = sineWindowPrev[i] * sineWindowPrev[2 * facLengthPrev - 1 - i];
                    facWindow[facLengthPrev + i] = 1.0f - sineWindowPrev[facLengthPrev + i] * sineWindowPrev[facLengthPrev + i];
                }
                var xf = new float[facLength];
                for (var i = 0; i < facLength / 2; i++)
                {
                    xf[i] = _facGain * f.Fac[frameIndex * FacLen + 2 * i];
                    xf[facLength / 2 + i] = _facGain * f.Fac[frameIndex * FacLen + facLength - 2 * i - 1];
                }
                for (var i = 0; i < facLength / 8; i++) { xf[i] *= _facFdData[2 * i]; xf[facLength - i - 1] *= _facFdData[2 * i + 1]; }
                var y = new float[facLength]; Dct4(xf, y, facLength);
                var sc2 = 2.0f / facLength;
                for (var i = 0; i < facLength; i++) xn1[i] = sc2 * y[i];
                for (var i = facLength; i < 2 * facLength; i++) xn1[i] = 0f;
                UsacLpdTools.WeightLpc(lpA + (Order + 1), new Fp(iAp));
                UsacLpdTools.Synthesis(new Fp(iAp), new Fp(xn1), new Fp(xn1), 2 * facLength, new Fp(xn1, facLength));
                for (var i = 0; i < facLength; i++)
                {
                    var t = _excPrev[1 + facLength + i] * facWindow[facLength + i] + _excPrev[facLength - i] * facWindow[facLength - 1 - i];
                    xn1[i] += t;
                }
            }

            for (var i = 0; i < lg + 2 * facLength; i++) xnBuf[i] *= gainTcx;
            for (var i = 0; i < 2 * facLengthPrev; i++) xnBuf[i + facLength - facLengthPrev] *= sineWindowPrev[i];
            for (var i = 0; i < facLength - facLengthPrev; i++) xnBuf[i] = 0f;
            if (ModePrev != 0)
                for (var i = facLength - facLengthPrev; i < facLength + facLengthPrev; i++) xnBuf[i] += _excPrev[1 + i];
            else
                for (var i = facLength - facLengthPrev; i < facLength + facLengthPrev; i++) xnBuf[i + facLength] += xn1[i];

            for (var i = 0; i < 1 + 2 * facLength; i++) _excPrev[i] = xnBuf[lg - 1 + i];
            for (var i = 0; i < 2 * facLength; i++) xnBuf[i + lg] *= sineWindow[2 * facLength - 1 - i];

            if (ModePrev != 0)
            {
                for (var i = 0; i < facLengthPrev; i++) synth[-facLengthPrev + i] = xnBuf[facLength - facLengthPrev + i];
                var buf = new float[Order + facLength + 1];
                for (var i = 0; i < Order + facLength; i++) buf[i] = synth[i - Order - facLength] - Preemph * synth[i - Order - facLength - 1];
                var lpp = new Fp(_lpPrev); var ttt = facLength % LenSubfr;
                if (ttt != 0) UsacLpdTools.Residual(lpp, new Fp(buf, Order), exc + (-facLength), ttt, 1);
                var loops = (facLength - ttt) / LenSubfr;
                UsacLpdTools.Residual(lpp, new Fp(buf, Order + ttt), exc + (ttt - facLength), LenSubfr, loops);
            }

            for (var i = 0; i < lg; i++) synth[i] = xn[i];
            for (var i = 0; i < Order + 1; i++) xn[-Order - 1 + i] = synth[-Order - 1 + i];
            var tmp0 = xn[-Order - 1];
            UsacLpdTools.Preemphasis(xn + (-Order), Preemph, Order + lg, tmp0);
            var ptrA = lpA + 2 * (Order + 1);
            UsacLpdTools.Residual(ptrA, xn, exc, lg, 1);
            for (var i = 0; i < Order + 1; i++) { _lpPrev[i] = ptrA[i]; _lpPrev[Order + 1 + i] = ptrA[i]; }
        }

        // ======================================================================================================================================
        // bass post filter

        private int BassPostFilter(Fp synth, int[] pitch, float[] pitchGain, float[] outp, int lenFr, int len2)
        {
            var noiseBuf = new float[UsacLpdTools.FilterDelay + 2 * LenSubfr];
            var fir = UsacLpdTables.FirLpFilt; var fd = UsacLpdTools.FilterDelay;
            for (var i = 0; i < lenFr; i++) outp[i] = synth[i - LenSubfr];
            var sf = 0;
            for (var numSubfr = 0; numSubfr < lenFr; numSubfr += LenSubfr, sf++)
            {
                var pitchLag = pitch[sf]; var gain = pitchGain[sf];
                if (((pitchLag >> 1) + 96 - numSubfr) > MaxPitch) throw new AacException("bass post filter: pitch out of range");
                if (gain > 1.0f) gain = 1.0f; if (gain < 0.0f) gain = 0.0f;
                float xEnergy = 0.01f, xyCorr = 0.01f, yEnergy = 0.01f;
                var xi = numSubfr - 96; var yi = numSubfr - pitchLag / 2 - 96;
                for (var i = 0; i < LenSubfr + 96; i++)
                {
                    var xv = synth[xi + i]; var yv = synth[yi + i];
                    xEnergy += xv * xv; xyCorr += xv * yv; yEnergy += yv * yv;
                }
                var normCorr = xyCorr / (float)Math.Sqrt(xEnergy * yEnergy);
                if (normCorr > 0.95f) pitchLag >>= 1;
                var lg = lenFr + len2 - pitchLag - numSubfr;
                if (lg < 0) lg = 0; if (lg > LenSubfr) lg = LenSubfr;
                if (pitchLag > MaxPitch) throw new AacException("bass post filter: pitch out of range");

                var noiseTmp2 = noiseBuf; var n2 = fd + LenSubfr; // noise_tmp2 = noise_buf + FILTER_DELAY + LEN_SUBFR
                if (gain > 0)
                {
                    if (lg > 0)
                    {
                        var tmp = 0.01f; for (var i = 0; i < lg; i++) tmp += synth[i + numSubfr] * synth[i + numSubfr];
                        var energy = 0.01f; for (var i = 0; i < lg; i++) energy += synth[i + numSubfr + pitchLag] * synth[i + numSubfr + pitchLag];
                        tmp = (float)Math.Sqrt(tmp / energy);
                        if (tmp < gain) gain = tmp;
                    }
                    var alpha = 0.5f * gain;
                    for (var i = 0; i < lg; i++)
                        noiseTmp2[n2 + i] = alpha * (synth[i + numSubfr] - 0.5f * synth[i + numSubfr - pitchLag] - 0.5f * synth[i + numSubfr + pitchLag]);
                    for (var i = lg; i < LenSubfr; i++)
                        noiseTmp2[n2 + i] = alpha * (synth[i + numSubfr] - synth[i + numSubfr - pitchLag]);
                }
                else Array.Clear(noiseTmp2, n2, LenSubfr);

                // noise_buf[0 .. FILTER_DELAY + LEN_SUBFR) = bpf_prev (history; the new noise block at [FILTER_DELAY + LEN_SUBFR ..) stays), then bpf_prev = noise_buf[LEN_SUBFR ..]
                Array.Copy(_bpfPrev, 0, noiseBuf, 0, fd + LenSubfr);
                Array.Copy(noiseBuf, LenSubfr, _bpfPrev, 0, fd + LenSubfr);

                var n1 = fd;     // noise_tmp1 = noise_buf + FILTER_DELAY
                for (var i = 0; i < LenSubfr; i++)
                {
                    var tmp = fir[0] * noiseBuf[n1 + i];
                    for (var j = 1; j <= fd; j++) tmp += fir[j] * (noiseBuf[n1 + i - j] + noiseBuf[n1 + i + j]);
                    outp[i + numSubfr] -= tmp;
                }
            }
            return 0;
        }

        // ======================================================================================================================================
        // frame decoding (lpd_dec)

        /// <summary>
        /// Decodes one LPD frame. <paramref name="overlap"/> is the overlap buffer shared with the frequency domain path (PCM units, ccfl samples).
        /// Returns ccfl samples in 16 bit PCM units.
        /// </summary>
        public float[] Decode(UsacLpdFrame f, ref uint seed, float[] overlap)
        {
            var lenFr = _ccfl; var lenSubfrm = _lenSubfrm;
            var numSubfr = _numSubfr; var nsis = _numSubfrInSuper; var by2 = _numSubfrBy2; var synthDelay = _synthDelay;
            var mod = f.Mod; var firstLpd = f.FirstLpd;
            var synth = new Fp(_synthBuf, MaxPitch + synthDelay);
            var xcitCurr = new Fp(_excBuf, MaxPitch + InterLp);
            Array.Copy(_synthPrev, 0, _synthBuf, 0, MaxPitch + synthDelay);
            Array.Clear(_synthBuf, MaxPitch + synthDelay, SynthDelayLmax + 1024 - synthDelay);
            Array.Copy(_xcitationPrev, 0, _excBuf, 0, MaxPitch + InterLp);
            Array.Clear(_excBuf, MaxPitch + InterLp, 1025);

            for (var i = 0; i < by2; i++) { _pitch[i] = _pitchPrev[i]; _pitchGain[i] = _gainPrev[i]; }
            for (var i = 0; i < nsis; i++) { _pitch[i + by2] = 64; _pitchGain[i + by2] = 0f; }

            var lsfFlt = new float[9 * Order];
            if (!firstLpd) Lsp2Lsf(_lspOld, lsfFlt, 0);
            AlgVecDequant(f, firstLpd, lsfFlt);
            if (firstLpd)
            {
                Array.Copy(lsfFlt, 0, _lsfPrev, 0, Order);
                Lsf2Lsp(_lsfPrev, _lspOld);
            }

            var lpFlt = new Fp(_lpFlt);
            var lspCurr = new float[Order]; var lsfCurr = new float[Order];

            if ((firstLpd && mod[0] == 0) || (firstLpd && mod[1] == 0) || (firstLpd && mod[2] == 0 && lenSubfrm != 256))
                EnterFromFd(f, lsfFlt, synth, xcitCurr, overlap);

            var k = 0; float stability = 0f;
            while (k < 4)
            {
                var mode = mod[k];
                if (ModePrev == 0 && mode > 0 && (k != 0 || _bpfActivePrev == 1))
                {
                    var i = k * numSubfr + by2;
                    _pitch[i + 1] = _pitch[i] = _pitch[i - 1]; _pitchGain[i + 1] = _pitchGain[i] = _pitchGain[i - 1];
                }
                if (mode == 0 || mode == 1) Array.Copy(lsfFlt, (k + 1) * Order, lsfCurr, 0, Order);
                else if (mode == 2) Array.Copy(lsfFlt, (k + 2) * Order, lsfCurr, 0, Order);
                else Array.Copy(lsfFlt, (k + 4) * Order, lsfCurr, 0, Order);
                Lsf2Lsp(lsfCurr, lspCurr);
                var tmpd = 0f;
                for (var i = 0; i < Order; i++) tmpd += (lsfCurr[i] - _lsfPrev[i]) * (lsfCurr[i] - _lsfPrev[i]);
                stability = (float)(1.25f - tmpd / 400000.0f);
                if (stability > 1.0f) stability = 1.0f; if (stability < 0.0f) stability = 0.0f;

                if (mode == 0)
                {
                    UsacLpdTools.InterpolateLsp(_lspOld, lspCurr, lpFlt, numSubfr);
                    AcelpFrame(f, k, lpFlt, stability);
                    if (ModePrev != 0 && f.BpfControlInfo != 0)
                    {
                        var i = k * numSubfr + by2;
                        _pitch[i - 1] = _pitch[i]; _pitchGain[i - 1] = _pitchGain[i];
                        if (ModePrev != -2) { _pitch[i - 2] = _pitch[i]; _pitchGain[i - 2] = _pitchGain[i]; }
                    }
                    k++;
                }
                else
                {
                    int subfrLen, nSub;
                    if (mode == 1) { subfrLen = lenSubfrm; nSub = numSubfr; }
                    else if (mode == 2) { subfrLen = lenSubfrm << 1; nSub = nsis / 2; }
                    else { subfrLen = lenSubfrm << 2; nSub = nsis; }
                    UsacLpdTools.LpcCoefGen(_lspOld, lspCurr, lpFlt, nSub);
                    TcxFrame(f, k, lpFlt, subfrLen, ref seed);
                    k += 1 << (mode - 1);
                }
                ModePrev = mode;
                Array.Copy(lspCurr, _lspOld, Order);
                Array.Copy(lsfCurr, _lsfPrev, Order);
            }

            Array.Copy(_excBuf, lenFr, _xcitationPrev, 0, MaxPitch + InterLp);
            Array.Copy(_synthBuf, lenFr, _synthPrev, 0, MaxPitch + synthDelay);

            if (f.BpfControlInfo == 0)
            {
                if (mod[0] != 0 && _bpfActivePrev != 0) for (var i = 2; i < nsis; i++) _pitchGain[by2 + i] = 0f;
                else for (var i = 0; i < nsis; i++) _pitchGain[by2 + i] = 0f;
            }
            _bpfActivePrev = f.BpfControlInfo;
            for (var i = 0; i < by2; i++) { _pitchPrev[i] = _pitch[nsis + i]; _gainPrev[i] = _pitchGain[nsis + i]; }

            var sy = new Fp(_synthBuf, MaxPitch);
            for (var i = 0; i < nsis; i++)
            {
                var tp = _pitch[i]; var gain = _pitchGain[i];
                if (gain > 0.0f)
                {
                    float corr = 0f, en = 1e-6f;
                    if (i * LenSubfr + LenSubfr > 1024 || i * LenSubfr + LenSubfr - tp > 1024) throw new AacException("pitch out of range");
                    for (var kk = 0; kk < LenSubfr; kk++)
                    {
                        corr += sy[i * LenSubfr + kk] * sy[i * LenSubfr - tp + kk];
                        en += sy[i * LenSubfr - tp + kk] * sy[i * LenSubfr - tp + kk];
                    }
                    _pitchGain[i] = corr / en;
                }
            }
            var fsynth = new float[lenFr + LenSubfr];
            BassPostFilter(sy, _pitch, _pitchGain, fsynth, lenFr, mod[3] == 0 ? synthDelay : synthDelay - lenSubfrm / 2);
            var res = new float[lenFr]; Array.Copy(fsynth, res, lenFr);
            return res;
        }

        // ======================================================================================================================================
        // transitions LPD -> FD (state hand over, FAC of the frequency domain frame, continuation of the bass post filter)

        private readonly float[] _lpcPrevAcelp = new float[Order + 1], _acelpIn = new float[1 + 2 * FacLen];

        /// <summary>lpd_dec_update: the signal of the LPD frame that is not output yet, as overlap for the following frequency domain frame (PCM units).</summary>
        public void LpdUpdate(float[] overlap)
        {
            var lpdDelay = (_numSubfrInSuper / 2) * LenSubfr; var facLength = _lenSubfrm / 2;
            for (var i = 0; i < LenSubfr + _synthDelay; i++) overlap[i] = _synthPrev[MaxPitch - LenSubfr + i];
            var b = LenSubfr + _synthDelay - facLength;
            for (var k = 0; k < 2 * facLength; k++) overlap[b + k] = _excPrev[k + 1];
            for (var i = lpdDelay + facLength; i < _ccfl; i++) overlap[i] = 0f;
            if (ModePrev == 0)
            {
                for (var i = 0; i <= Order; i++) _lpcPrevAcelp[i] = _lpPrev[Order + 1 + i];
                Array.Copy(_excPrev, _acelpIn, _excPrev.Length);
            }
        }

        /// <summary>
        /// FAC signal of a frequency domain frame that follows an ACELP sub frame (cal_fac_data / fr_alias_cnx_fix): 2 * lfac samples.
        /// <paramref name="facData"/>: gain index followed by the decoded FAC values.
        /// </summary>
        public float[] FdFac(int[] facData, int lfac)
        {
            var gain = (float)Math.Pow(10.0, facData[0] / 28.0);
            var izir = new float[257];
            for (var k = 0; k < _ccfl / 4 && k < 256; k++) izir[k] = _acelpIn[k] / gain;
            var xin = new float[lfac];
            for (var k = 0; k < lfac / 2; k++) { xin[k] = facData[2 * k + 1]; xin[lfac / 2 + k] = facData[lfac - 2 * k]; }
            var o = new float[16 + 2 * lfac]; var y = new float[lfac];
            Dct4(xin, y, lfac);
            for (var i = 0; i < lfac; i++) o[16 + i] = y[i];
            var ap = new float[Order + 1]; var f = 1.0f; ap[0] = _lpcPrevAcelp[0];
            for (var i = 1; i <= Order; i++) { f *= 0.92f; ap[i] = f * _lpcPrevAcelp[i]; }
            UsacLpdTools.Synthesis1(new Fp(ap), new Fp(o, 16), 2 * lfac);
            var sine = SineWindow(2 * lfac); var len = _ccfl / 4;
            var res = new float[2 * lfac];
            for (var i = 0; i < lfac; i++)
            {
                var fw1 = 1.0f - sine[lfac + i] * sine[lfac + i];                       // fac_window[lfac + i]
                var fw0 = sine[lfac - 1 - i] * sine[2 * lfac - 1 - (lfac - 1 - i)];     // fac_window[lfac - 1 - i]
                res[i] = o[16 + i] * FacCoef + izir[1 + len / 2 + i] * fw1 + izir[1 + len / 2 - 1 - i] * fw0;
                res[lfac + i] = o[16 + lfac + i] * FacCoef;
            }
            for (var i = 0; i < 2 * lfac; i++) res[i] *= gain;
            return res;
        }

        private const float FacCoef = 1.0f;       // (the 1/2 of the fixed point reference is compensated by its DCT-IV scaling)

        /// <summary>lpd_bpf_fix: the bass post filter goes on over the first samples of the frequency domain frame that follows an LPD frame (PCM units, in place).</summary>
        public void BpfFix(float[] outBuffer, bool isShort)
        {
            var lenFr = _ccfl; var lpdSbfLen = _numSubfrInSuper / 2; var by2 = _numSubfrBy2; var sd = _synthDelay;
            var synthBuf = new float[MaxPitch + SynthDelayLmax + 1024 + 64];
            Array.Copy(_synthPrev, 0, synthBuf, 0, MaxPitch + sd);
            var cnt = Math.Min(outBuffer.Length, sd + lenFr + LenSubfr);
            Array.Copy(outBuffer, 0, synthBuf, MaxPitch - LenSubfr, cnt);
            var pitch = new int[8 + 3]; var pg = new float[8 + 3];
            for (var i = 0; i < by2; i++) { pitch[i] = _pitchPrev[i]; pg[i] = _gainPrev[i]; }
            for (var i = by2; i < lpdSbfLen + 3; i++) { pitch[i] = 64; pg[i] = 0f; }
            if (ModePrev == 0)
            {
                pitch[by2] = pitch[by2 - 1]; pg[by2] = pg[by2 - 1];
                if (!isShort) { pitch[by2 + 1] = pitch[by2]; pg[by2 + 1] = pg[by2]; }
            }
            var synth = new Fp(synthBuf, MaxPitch);
            for (var i = 0; i < by2 + 2; i++)
            {
                var tp = pitch[i];
                if (i * LenSubfr + MaxPitch < tp) throw new AacException("pitch out of range");
                if (pg[i] > 0.0f)
                {
                    float corr = 0f, en = 1e-6f;
                    for (var k = 0; k < LenSubfr; k++)
                    {
                        corr += synth[i * LenSubfr + k] * synth[i * LenSubfr - tp + k];
                        en += synth[i * LenSubfr - tp + k] * synth[i * LenSubfr - tp + k];
                    }
                    pg[i] = corr / en;
                }
            }
            var signalOut = new float[1024 + 64];
            BassPostFilter(synth, pitch, pg, signalOut, (lpdSbfLen + 2) * LenSubfr + LenSubfr, lenFr - (lpdSbfLen + 4) * LenSubfr);
            Array.Copy(signalOut, 0, outBuffer, 0, (lpdSbfLen + 2) * LenSubfr + LenSubfr);
        }

        // first LPD frame after the start / a frequency domain frame (FAC and the filter memories from the overlapped signal)
        private void EnterFromFd(UsacLpdFrame f, float[] lsfFlt, Fp synth, Fp xcitCurr, float[] overlap)
        {
            var mod = f.Mod; var lenSubfrm = _lenSubfrm; var lpA = new float[9 * (Order + 1)];
            UsacLpdTools.InterpolateLsp(_lspOld, _lspOld, new Fp(lpA), 8);
            Array.Copy(lpA, 0, _lpPrev, 0, Order + 1); Array.Copy(lpA, 0, _lpPrev, Order + 1, Order + 1);

            if (mod[0] == 0)
            {
                var facLength = f.ShortFacFlag != 0 ? (lenSubfrm * 4) / 16 : lenSubfrm / 2;
                var gain = FacGain(f.FacData[0]);
                var xin = new float[facLength];
                for (var i = 0; i < facLength / 2; i++) { xin[i] = f.FacData[1 + 2 * i]; xin[facLength / 2 + i] = f.FacData[1 + facLength - 2 * i - 1]; }
                var sig = new float[facLength + 16]; var y = new float[facLength]; Dct4(xin, y, facLength);
                for (var i = 0; i < facLength; i++) sig[16 + i] = y[i];
                var ap = new float[Order + 1]; UsacLpdTools.WeightLpc(new Fp(lpA), new Fp(ap));
                UsacLpdTools.Synthesis1(new Fp(ap), new Fp(sig, 16), facLength);
                var ob = _ccfl / 2 - facLength;
                for (var i = 0; i < facLength; i++) overlap[ob + i] += sig[16 + i] * gain;
                for (var i = 0; i < facLength; i++) overlap[_ccfl / 2 + i] = 0f;
            }

            var fd = new Fp(_fdSynthBuf, 256);
            for (var i = 0; i < 2 * lenSubfrm; i++) fd[Order + i] = overlap[i];
            for (var i = 0; i < 2 * lenSubfrm; i++) synth[-2 * lenSubfrm + i] = fd[Order + i];
            UsacLpdTools.Preemphasis(fd + Order, Preemph, 2 * lenSubfrm, 0f);
            var tmpRes = new float[3 * 256]; var ptrTmp = new Fp(tmpRes, 256);
            for (var i = 0; i < Order; i++) fd[i] = 0f;
            var length = (2 * lenSubfrm) / LenSubfr;
            UsacLpdTools.Residual1(new Fp(lpA), fd + Order, ptrTmp, LenSubfr, length);
            int numSamples;
            if (mod[0] != 0 && (lenSubfrm == 256 || mod[1] != 0)) numSamples = Math.Min(lenSubfrm, MaxPitch + InterLp);
            else numSamples = Math.Min(2 * lenSubfrm, MaxPitch + InterLp);
            for (var i = 0; i < numSamples; i++) xcitCurr[-numSamples + i] = ptrTmp[2 * lenSubfrm - numSamples + i];
        }

        private static float FacGain(int idx) => (float)Math.Pow(10.0, idx / 28.0);      // ixheaacd_pow_10_i_by_128[idx] / 16384
    }
}
