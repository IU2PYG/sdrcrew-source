// eSBR high-frequency generation (non-harmonic patching with LPC inverse filtering) and envelope adjustment (gain, noise, sinusoids, limiter, smoothing).
// After ISO/IEC 23003-3 7.5.5 - 7.5.6 and Ittiam libxaac (decoder/ixheaacd_sbrdec_lpfuncs.c, ixheaacd_esbr_envcal.c), Apache License 2.0,
// Copyright (c) 2018 Ittiam Systems Pvt. Ltd. See THIRD_PARTY_NOTICES.md.
// The arithmetic deliberately follows the single/double precision mix of the reference so that the output matches it closely.
using System;

namespace SDRCrew.Web.Services.Aac.Usac
{
    internal sealed partial class UsacSbrDecoder
    {
        private const float HfRelaxation = 0.999999f;
        private const float Eps = 1e-12f;
        private const double Guard = 1e-17;
        private const int MaxPatches = 6;

        private static readonly float[][] NewBwTable =
        {
            new[] { 0.00f, 0.60f, 0.90f, 0.98f },
            new[] { 0.60f, 0.75f, 0.90f, 0.98f },
            new[] { 0.00f, 0.75f, 0.90f, 0.98f },
            new[] { 0.00f, 0.75f, 0.90f, 0.98f },
        };

        // ---------------------------------------------------------------------------------------------------------------------------------
        // HF generation

        private struct Corr { public float P01r, P01i, P02r, P02i, P11, P12r, P12i, P22, Det; }

        private static Corr Covariance(float[][] re, float[][] im, int off, int bd, int len)
        {
            // rows are addressed relative to the HF-adjust offset: row j of the C code is array row off + j (j may be -2)
            var c = new Corr();
            for (var j = 0; j < len; j++)
            {
                var j0 = off + j; var j1 = j0 - 1; var j2 = j1 - 1;
                c.P01r += re[j0][bd] * re[j1][bd] + im[j0][bd] * im[j1][bd];
                c.P01i += im[j0][bd] * re[j1][bd] - re[j0][bd] * im[j1][bd];
                c.P02r += re[j0][bd] * re[j2][bd] + im[j0][bd] * im[j2][bd];
                c.P02i += im[j0][bd] * re[j2][bd] - re[j0][bd] * im[j2][bd];
                c.P11 += re[j1][bd] * re[j1][bd] + im[j1][bd] * im[j1][bd];
                c.P12r += re[j1][bd] * re[j2][bd] + im[j1][bd] * im[j2][bd];
                c.P12i += im[j1][bd] * re[j2][bd] - re[j1][bd] * im[j2][bd];
                c.P22 += re[j2][bd] * re[j2][bd] + im[j2][bd] * im[j2][bd];
            }
            c.Det = c.P11 * c.P22 - (c.P12r * c.P12r + c.P12i * c.P12i) * HfRelaxation;
            return c;
        }

        private static int FindClosestEntry(int goalSb, int[] master, int numMf, bool direction)
        {
            if (goalSb <= master[0]) return master[0];
            if (goalSb >= master[numMf]) return master[numMf];
            int index;
            if (direction) { index = 0; while (master[index] < goalSb) index++; }
            else { index = numMf; while (master[index] > goalSb) index--; }
            return master[index];
        }

        private static void GaussSolve(int n, float[,] a, float[] b, float[] y)
        {
            for (var i = 0; i < n; i++)
            {
                var imax = i;
                for (var k = i + 1; k < n; k++) if (Math.Abs(a[k, i]) > Math.Abs(a[imax, i])) imax = k;
                if (imax != i)
                {
                    var v0 = b[imax]; b[imax] = b[i]; b[i] = v0;
                    for (var j = i; j < n; j++) { var v1 = a[imax, j]; a[imax, j] = a[i, j]; a[i, j] = v1; }
                }
                var v = a[i, i];
                b[i] /= v;
                for (var j = i; j < n; j++) a[i, j] /= v;
                for (var k = i + 1; k < n; k++)
                {
                    v = a[k, i];
                    b[k] -= v * b[i];
                    for (var j = i + 1; j < n; j++) a[k, j] -= v * a[i, j];
                }
            }
            for (var i = n - 1; i >= 0; i--)
            {
                y[i] = b[i];
                for (var j = i + 1; j < n; j++) y[i] -= a[i, j] * y[j];
            }
        }

        /// <summary>Third order polynomial fit of the low band envelope (bs_sbr_preprocessing, QMF pre-flattening).</summary>
        private static void PolyFit(int n, float[] y, float[] p)
        {
            const int maxDeg = 3;
            var a = new float[maxDeg + 1, maxDeg + 1];
            var b = new float[maxDeg + 1];
            var v = new float[2 * maxDeg + 1];
            for (var k = 0; k < n; k++)
            {
                v[0] = 1.0f;
                for (var i = 1; i <= 2 * maxDeg; i++) v[i] = k * v[i - 1];
                for (var i = 0; i <= maxDeg; i++)
                {
                    b[i] += v[maxDeg - i] * y[k];
                    for (var j = 0; j <= maxDeg; j++) a[i, j] += v[2 * maxDeg - i - j];
                }
            }
            GaussSolve(maxDeg + 1, a, b, p);
        }

        private void PreProcessing(float[] gainVector, int numBands, int startSample, int endSample)
        {
            var lowEnv = new float[64];
            float meanEnrg = 0;
            if (numBands != 0 && endSample != startSample)
            {
                for (var k = 0; k < numBands; k++)
                {
                    float temp = 0;
                    for (var i = startSample; i < endSample; i++)
                        temp += QRe[HfAdjOffset + i][k] * QRe[HfAdjOffset + i][k] + QIm[HfAdjOffset + i][k] * QIm[HfAdjOffset + i][k];
                    temp /= (endSample - startSample);
                    lowEnv[k] = (float)(10 * Math.Log10(temp + 1));
                    meanEnrg = meanEnrg + lowEnv[k];
                }
                meanEnrg /= numBands;
            }
            var poly = new float[4];
            PolyFit(numBands, lowEnv, poly);
            float a0 = poly[0], a1 = poly[1], a2 = poly[2], a3 = poly[3];
            var slope = new float[64];
            for (var k = 0; k < numBands; k++)
            {
                float x = k;
                var s = a3;
                s = s + a2 * x;
                x = x * x;
                s = s + a1 * x;
                x = x * k;
                s = s + a0 * x;
                slope[k] = s;
            }
            for (var i = 0; i < numBands; i++) gainVector[i] = (float)Math.Pow(10, (meanEnrg - slope[i]) / 20.0f);
        }

        internal (float[,], float[,], float[]) DebugAlpha;

        private void GenerateHf()
        {
            var f = _fr; var fb = _fb;
            var master = fb.Master; var numMf = fb.NumMf;
            var lsb = master[0]; var usb = master[numMf];
            var xoverOffset = fb.SubBandStart - master[0];
            var firstSlotOffset = f.Border[0];
            var endSlotOffs = f.Border[f.NumEnv] - TimeSlots;
            var startSample = firstSlotOffset * _rate;
            var endSample = _slots + endSlotOffs * _rate;
            var coVarLen = _slots + _opDelay;
            var numIf = fb.NumNf;
            var gainVector = new float[64];

            if (_hdr.PreProc != 0) PreProcessing(gainVector, master[0], startSample, endSample);

            // chirp factors
            var bwArray = new float[MaxPatches];
            for (var i = 0; i < numIf; i++)
            {
                bwArray[i] = NewBwTable[f.InvfModePrev[i]][f.InvfMode[i]];
                if (bwArray[i] < f.BwArrayPrev[i]) bwArray[i] = 0.75000f * bwArray[i] + 0.25000f * f.BwArrayPrev[i];
                else bwArray[i] = 0.90625f * bwArray[i] + 0.09375f * f.BwArrayPrev[i];
                if (bwArray[i] < 0.015625) bwArray[i] = 0;
            }

            for (var i = startSample; i < endSample; i++)
            {
                Array.Clear(ORe[HfAdjOffset + i], usb, 64 - usb);
                Array.Clear(OIm[HfAdjOffset + i], usb, 64 - usb);
            }

            var alphaRe = new float[64, 2]; var alphaIm = new float[64, 2];
            var covCount = master[0];
            for (var k = 1; k < covCount; k++)
            {
                var c = Covariance(QRe, QIm, HfAdjOffset, k, coVarLen);
                float fac;
                if (c.Det == 0.0f) { alphaRe[k, 1] = alphaIm[k, 1] = 0; }
                else
                {
                    fac = 1.0f / c.Det;
                    alphaRe[k, 1] = (c.P01r * c.P12r - c.P01i * c.P12i - c.P02r * c.P11) * fac;
                    alphaIm[k, 1] = (c.P01i * c.P12r + c.P01r * c.P12i - c.P02i * c.P11) * fac;
                }
                if (c.P11 == 0) { alphaRe[k, 0] = alphaIm[k, 0] = 0; }
                else
                {
                    fac = 1.0f / c.P11;
                    alphaRe[k, 0] = -(c.P01r + alphaRe[k, 1] * c.P12r + alphaIm[k, 1] * c.P12i) * fac;
                    alphaIm[k, 0] = -(c.P01i + alphaIm[k, 1] * c.P12r - alphaRe[k, 1] * c.P12i) * fac;
                }
                if (alphaRe[k, 0] * alphaRe[k, 0] + alphaIm[k, 0] * alphaIm[k, 0] >= 16.0f ||
                    alphaRe[k, 1] * alphaRe[k, 1] + alphaIm[k, 1] * alphaIm[k, 1] >= 16.0f)
                {
                    alphaRe[k, 0] = 0; alphaIm[k, 0] = 0; alphaRe[k, 1] = 0; alphaIm[k, 1] = 0;
                }
            }

            DebugAlpha = (alphaRe, alphaIm, bwArray);
            var goalSb = (int)(2.048e6f / _outRate + 0.5f);
            if (goalSb < master[numMf])
            {
                int index;
                for (index = 0; master[index] < goalSb; index++) { }
                goalSb = master[index];
            }
            else goalSb = master[numMf];

            var sourceStartBand = xoverOffset + 1;
            var sb = lsb + xoverOffset;
            var patch = 0;
            var flagBreak = false;
            var noiseTbl = fb.Noise;       // ptr_invf_band_tbl = &noise[1]
            while (sb < usb)
            {
                if (MaxPatches <= patch) { LastError = "too many SBR patches"; break; }
                f.PatchStart[patch] = sb;
                var numBandsInPatch = goalSb - sb;
                int patchStride;
                if (numBandsInPatch >= lsb - sourceStartBand)
                {
                    patchStride = sb - sourceStartBand;
                    patchStride &= ~1;
                    numBandsInPatch = lsb - (sb - patchStride);
                    numBandsInPatch = FindClosestEntry(sb + numBandsInPatch, master, numMf, false) - sb;
                }
                patchStride = numBandsInPatch + sb - lsb;
                patchStride = (patchStride + 1) & ~1;
                sourceStartBand = 1;
                if (goalSb - (sb + numBandsInPatch) < 3) goalSb = usb;

                if (numBandsInPatch < 3 && patch > 0 && sb + numBandsInPatch == usb)
                {
                    for (var i = startSample; i < endSample; i++)
                        for (var k2 = sb; k2 < sb + numBandsInPatch; k2++) { ORe[HfAdjOffset + i][k2] = 0; OIm[HfAdjOffset + i][k2] = 0; }
                    break;
                }
                if (numBandsInPatch < 0 && flagBreak) break;
                if (numBandsInPatch < 0) { flagBreak = true; continue; }
                flagBreak = false;

                for (var k2 = sb; k2 < sb + numBandsInPatch; k2++)
                {
                    var k = k2 - patchStride;
                    var bwIndex = 0;
                    while (k2 >= noiseTbl[bwIndex + 1])
                    {
                        bwIndex++;
                        if (bwIndex >= UsacSbrFreqBands.MaxNoiseCoeffs) { bwIndex = UsacSbrFreqBands.MaxNoiseCoeffs - 1; break; }
                    }
                    if (bwIndex >= MaxPatches) bwIndex = MaxPatches - 1;
                    var bw = bwArray[bwIndex];
                    var a0r = bw * alphaRe[k, 0];
                    var a0i = bw * alphaIm[k, 0];
                    bw *= bw;
                    var a1r = bw * alphaRe[k, 1];
                    var a1i = bw * alphaIm[k, 1];
                    var gain = _hdr.PreProc != 0 ? gainVector[k] : 1.0f;
                    for (var i = startSample; i < endSample; i++)
                    {
                        var r0 = HfAdjOffset + i;
                        ORe[r0][k2] = QRe[r0][k] * gain;
                        OIm[r0][k2] = QIm[r0][k] * gain;
                        if (bw > 0.0f)
                        {
                            ORe[r0][k2] += (a0r * QRe[r0 - 1][k] - a0i * QIm[r0 - 1][k] + a1r * QRe[r0 - 2][k] - a1i * QIm[r0 - 2][k]) * gain;
                            OIm[r0][k2] += (a0i * QRe[r0 - 1][k] + a0r * QIm[r0 - 1][k] + a1i * QRe[r0 - 2][k] + a1r * QIm[r0 - 2][k]) * gain;
                        }
                    }
                }
                sb += numBandsInPatch;
                patch++;
            }
            f.NumPatches = Math.Min(patch, MaxPatches);
            for (var i = 0; i < numIf; i++) f.BwArrayPrev[i] = bwArray[i];
        }

        // ---------------------------------------------------------------------------------------------------------------------------------
        // limiter bands

        private void CreateLimiterBands()
        {
            var f = _fr; var fb = _fb;
            var numBands = fb.NumLo;
            var tbl = fb.Lo;
            var subStart = tbl[0]; var subEnd = tbl[numBands];
            var limbndPerOct = new[] { 0, 1.2, 2.0, 3.0 };
            var numPatches = f.NumPatches;
            var patchBorders = new int[MaxPatches + 2];
            for (var i = 0; i < numPatches; i++) patchBorders[i] = f.PatchStart[i] - subStart;
            patchBorders[numPatches] = subEnd - subStart;

            f.LimTable[0][0] = tbl[0] - subStart;
            f.LimTable[0][1] = tbl[numBands] - subStart;
            f.GateMode[0] = 1;
            var temp = new int[32 + MaxPatches + 2];
            for (var i = 1; i < 4; i++)
            {
                for (var k = 0; k <= numBands; k++) temp[k] = tbl[k] - subStart;
                for (var k = 1; k < numPatches; k++) temp[numBands + k] = patchBorders[k];
                f.GateMode[i] = numBands + numPatches - 1;
                Array.Sort(temp, 0, f.GateMode[i] + 1);
                for (var j = 1; j <= f.GateMode[i]; j++)
                {
                    var numOctave = Math.Log((double)(temp[j] + subStart) / (temp[j - 1] + subStart)) / Math.Log(2.0);
                    if (numOctave * limbndPerOct[i] < 0.49)
                    {
                        if (temp[j] == temp[j - 1])
                        {
                            temp[j] = subEnd;
                            Array.Sort(temp, 0, f.GateMode[i] + 1);
                            f.GateMode[i]--; j--;
                            continue;
                        }
                        bool pb0 = false, pb1 = false;
                        for (var k = 0; k <= numPatches; k++) if (temp[j - 1] == patchBorders[k]) { pb0 = true; break; }
                        for (var k = 0; k <= numPatches; k++) if (temp[j] == patchBorders[k]) { pb1 = true; break; }
                        if (!pb1)
                        {
                            temp[j] = subEnd;
                            Array.Sort(temp, 0, f.GateMode[i] + 1);
                            f.GateMode[i]--; j--;
                        }
                        else if (!pb0)
                        {
                            temp[j - 1] = subEnd;
                            Array.Sort(temp, 0, f.GateMode[i] + 1);
                            f.GateMode[i]--; j--;
                        }
                    }
                }
                if (f.GateMode[i] > 12) f.GateMode[i] = 12;
                for (var k = 0; k <= f.GateMode[i]; k++) f.LimTable[i][k] = temp[k];
            }
        }

        // ---------------------------------------------------------------------------------------------------------------------------------
        // envelope adjustment

        private void AdjustEnvelope()
        {
            var f = _fr; var fb = _fb;
            var sbStart = fb.SubBandStart; var sbEnd = fb.SubBandEnd;
            var numSubbands = sbEnd - sbStart;
            var smoothingLength = _hdr.SmoothingMode != 0 ? 0 : 4;
            var intMode = _hdr.InterpolFreq;
            var limiterBand = _hdr.LimiterBands;
            var limiterGains = _hdr.LimiterGains;
            var numEnv = f.NumEnv; var transEnv = f.TransientEnv;
            var numNf = fb.NumNf;
            var rate = _rate;
            var harmonics = new sbyte[64];
            var nrgTone = new float[64]; var noiseLevel = new float[64]; var nrgEst = new float[64]; var nrgRef = new float[64]; var nrgGain = new float[64];
            var temp = new float[64];
            var phaseIndex = f.PhaseIndex; var harmIndex = f.HarmIndex;
            var esbrStartUp = f.EsbrStartUp;
            var next = -1; var kk = 0; var m = 0;
            var sfbNrg = f.EnvFlt; var noiseFloor = f.NoiseFlt;
            var firstRowOff = HfAdjOffset;

            if (f.ResetFlag)
            {
                esbrStartUp = true;
                phaseIndex = StartPhaseIndex;
                CreateLimiterBands();
            }
            if (f.PatchingMode != f.PrevPatchingMode) { CreateLimiterBands(); f.PrevPatchingMode = f.PatchingMode; }

            for (var i = 0; i < fb.NumHi; i++)
            {
                var li = fb.Hi[i]; var ui = fb.Hi[i + 1];
                var tmp = ((ui + li) - (sbStart << 1)) >> 1;
                if (tmp >= 64 || tmp < 0) return;
                harmonics[tmp] = (sbyte)f.AddHarm[i];
            }

            for (var i = 0; i < numEnv; i++)
            {
                if (kk > 2) kk = 2;
                if (f.Border[i] == f.NoiseBorder[kk]) { kk++; next++; }
                var noiseAbsc = (i == transEnv || i == f.EnvShortFlagPrev);
                var smoothLength = noiseAbsc ? 0 : smoothingLength;
                var smoothFilt = SmoothTaps(smoothLength);
                var res = f.FreqRes[i];
                var tableRes = fb.Table(res);
                var bandsInRes = fb.NumBands(res);

                int c = 0, o = 0;
                for (var j = 0; j < bandsInRes; j++)
                {
                    var li = tableRes[j]; var ui = tableRes[j + 1];
                    var ui2 = fb.Noise[o + 1];
                    bool flag = false;
                    float nrg;
                    if (f.Border[i] >= f.Border[i + 1])
                    {
                        for (var k = li; k < ui; k++)
                        {
                            flag = (harmonics[c] != 0 && (i >= transEnv || f.HarmFlagPrev[c + sbStart] != 0)) ? true : flag;
                            nrgEst[c++] = 0;
                        }
                    }
                    else
                    {
                        for (var k = li; k < ui; k++)
                        {
                            nrg = 0;
                            for (var l = rate * f.Border[i]; l < rate * f.Border[i + 1]; l++)
                            {
                                var rr = ORe[firstRowOff + l][k]; var ii = OIm[firstRowOff + l][k];
                                nrg += rr * rr + ii * ii;
                            }
                            flag = (harmonics[c] != 0 && (i >= transEnv || f.HarmFlagPrev[c + sbStart] != 0)) ? true : flag;
                            nrgEst[c++] = nrg / (rate * f.Border[i + 1] - rate * f.Border[i]);
                        }
                    }
                    if (intMode == 0 && ui != li)
                    {
                        nrg = 0;
                        for (var k = c - (ui - li); k < c; k++) nrg += nrgEst[k];
                        nrg /= (ui - li);
                    }
                    else nrg = 0;
                    c -= (ui - li);

                    for (var k = 0; k < ui - li; k++)
                    {
                        o = (k + li >= ui2) ? o + 1 : o;
                        if (o >= UsacSbrFreqBands.MaxNoiseCoeffs) o = UsacSbrFreqBands.MaxNoiseCoeffs - 1;
                        ui2 = fb.Noise[o + 1];
                        nrgRef[c] = sfbNrg[m];
                        nrgEst[c] = intMode == 0 ? nrg : nrgEst[c];
                        nrgTone[c] = 0;
                        var nf = noiseFloor[next * numNf + o];
                        double tmp = nf / (1 + nf + Guard);
                        if (flag)
                        {
                            nrgGain[c] = (float)Math.Sqrt(nrgRef[c] * tmp / (nrgEst[c] + 1));
                            nrgTone[c] = (float)((harmonics[c] != 0 && (i >= transEnv || f.HarmFlagPrev[c + sbStart] != 0))
                                ? Math.Sqrt(nrgRef[c] * tmp / Math.Abs(nf + Guard))
                                : nrgTone[c]);
                        }
                        else
                        {
                            if (noiseAbsc) nrgGain[c] = (float)Math.Sqrt(nrgRef[c] / (nrgEst[c] + 1));
                            else nrgGain[c] = (float)Math.Sqrt(nrgRef[c] * tmp / ((nrgEst[c] + 1) * Math.Abs(nf + Guard)));
                        }
                        noiseLevel[c] = (float)Math.Sqrt(nrgRef[c] * tmp);
                        c++;
                    }
                    m++;
                }

                // limiter
                var gate = f.GateMode[limiterBand]; var lim = f.LimTable[limiterBand];
                for (c = 0; c < gate; c++)
                {
                    float pRef = 0, pEst = 0;
                    for (var k = lim[c]; k < lim[c + 1]; k++) { pRef += nrgRef[k]; pEst += nrgEst[k]; }
                    var avgGain = (float)Math.Sqrt((pRef + Eps) / (pEst + Eps));
                    var gMax = avgGain * UsacSbrRom.LimGains[limiterGains];
                    if (gMax > 1.0e5f) gMax = 1.0e5f;
                    for (var k = lim[c]; k < lim[c + 1]; k++)
                    {
                        if (gMax <= nrgGain[k])
                        {
                            noiseLevel[k] = (float)(noiseLevel[k] * (gMax / (nrgGain[k] + Guard)));
                            nrgGain[k] = gMax;
                        }
                    }
                    float pAdj = 0;
                    for (var k = lim[c]; k < lim[c + 1]; k++)
                    {
                        pAdj += nrgGain[k] * nrgGain[k] * nrgEst[k];
                        if (nrgTone[k] != 0) pAdj += nrgTone[k] * nrgTone[k];
                        else if (!noiseAbsc) pAdj += noiseLevel[k] * noiseLevel[k];
                    }
                    var boostGain = (float)Math.Sqrt((pRef + Eps) / (pAdj + Eps));
                    boostGain = boostGain > 1.584893192f ? 1.584893192f : boostGain;
                    for (var k = lim[c]; k < lim[c + 1]; k++)
                    {
                        nrgGain[k] *= boostGain;
                        noiseLevel[k] *= boostGain;
                        nrgTone[k] *= boostGain;
                    }
                }

                if (esbrStartUp)
                {
                    for (var n = 0; n < 4; n++)
                    {
                        Array.Copy(nrgGain, f.EGain[n], numSubbands);
                        Array.Copy(noiseLevel, f.NoiseBuf[n], numSubbands);
                    }
                    esbrStartUp = false;
                }

                for (var l = rate * f.Border[i]; l < rate * f.Border[i + 1]; l++)
                {
                    var rowRe = ORe[firstRowOff + l]; var rowIm = OIm[firstRowOff + l];
                    for (var k = 0; k < numSubbands; k++)
                    {
                        f.EGain[4][k] = nrgGain[k];
                        f.NoiseBuf[4][k] = noiseLevel[k];
                        var cc = 0; float sbGain = 0, sbNoise = 0;
                        for (var n = 4 - smoothLength; n <= 4; n++)
                        {
                            sbGain += f.EGain[n][k] * smoothFilt[cc];
                            sbNoise += f.NoiseBuf[n][k] * smoothFilt[cc++];
                        }
                        phaseIndex = (phaseIndex + 1) & 511;
                        sbNoise = (nrgTone[k] != 0 || noiseAbsc) ? 0 : sbNoise;
                        rowRe[sbStart + k] = rowRe[sbStart + k] * sbGain + sbNoise * UsacSbrRom.RandomPhase[2 * phaseIndex];
                        rowIm[sbStart + k] = rowIm[sbStart + k] * sbGain + sbNoise * UsacSbrRom.RandomPhase[2 * phaseIndex + 1];
                    }
                    // roll the smoothing buffers
                    Array.Copy(f.EGain[0], temp, 64);
                    for (var n = 0; n < 4; n++) Array.Copy(f.EGain[n + 1], f.EGain[n], 64);
                    Array.Copy(temp, f.EGain[4], 64);
                    Array.Copy(f.NoiseBuf[0], temp, 64);
                    for (var n = 0; n < 4; n++) Array.Copy(f.NoiseBuf[n + 1], f.NoiseBuf[n], 64);
                    Array.Copy(temp, f.NoiseBuf[4], 64);
                }

                if (_cfg.InterTes)
                    ApplyInterTes(rate * f.Border[i], rate * f.Border[i + 1] - rate * f.Border[i], sbStart, numSubbands, f.InterTesMode[i]);

                for (var l = rate * f.Border[i]; l < rate * f.Border[i + 1]; l++)
                {
                    var rowRe = ORe[firstRowOff + l]; var rowIm = OIm[firstRowOff + l];
                    var freqInv = (sbStart & 1) != 0 ? -1 : 1;
                    for (var k = 0; k < numSubbands; k++)
                    {
                        rowRe[sbStart + k] += nrgTone[k] * UsacSbrRom.HPhase[0][harmIndex];
                        rowIm[sbStart + k] += nrgTone[k] * freqInv * UsacSbrRom.HPhase[1][harmIndex];
                        freqInv = -freqInv;
                    }
                    harmIndex = (harmIndex + 1) & 3;
                }
            }

            for (var i = 0; i < 64; i++) { /* harm_flag_varlen is only needed by PVC */ }
            Array.Copy(harmonics, 0, f.HarmFlagPrev, sbStart, 64 - sbStart);
            f.EnvShortFlagPrev = transEnv == numEnv ? 0 : -1;
            f.EndPosition = f.Border[numEnv];
            f.HarmIndex = harmIndex; f.PhaseIndex = phaseIndex; f.EsbrStartUp = esbrStartUp;
        }

        private static float[] SmoothTaps(int length) => length == 0 ? One : UsacSbrRom.SmoothFilter4;
        private static readonly float[] One = { 1.0f };

        /// <summary>Inter-TES temporal envelope shaping of the high band (bs_temp_shape; untested, no stream with inter-TES was available).</summary>
        private void ApplyInterTes(int row0, int numSample, int sbStart, int numSubband, int gammaIdx)
        {
            var gamma = UsacSbrRom.QGamma[gammaIdx];
            if (!(gamma > 0)) return;
            var sbEnd = sbStart + numSubband;
            var powHigh = new float[numSample]; var powLow = new float[numSample];
            float totalLow = 0, totalHigh = 0, totalHighAfter = 1.0e-6f;
            var gain = new float[numSample];
            for (var i = 0; i < numSample; i++)
            {
                var rr = HfAdjOffset + row0 + i;
                // the low band of the generated signal is replaced by the original low band
                Array.Copy(QRe[rr], ORe[rr], sbStart); Array.Copy(QIm[rr], OIm[rr], sbStart);
                powLow[i] = 0;
                for (var j = 0; j < sbStart; j++) { powLow[i] += ORe[rr][j] * ORe[rr][j]; powLow[i] += OIm[rr][j] * OIm[rr][j]; }
                powHigh[i] = 0;
                for (var j = sbStart; j < sbEnd; j++) { powHigh[i] += ORe[rr][j] * ORe[rr][j]; powHigh[i] += OIm[rr][j] * OIm[rr][j]; }
                totalLow += powLow[i]; totalHigh += powHigh[i];
            }
            for (var i = 0; i < numSample; i++) gain[i] = (float)Math.Sqrt(powLow[i] * numSample / (totalLow + 1.0e-6f));
            for (var i = 0; i < numSample; i++) gain[i] = 1.0f + gamma * (gain[i] - 1.0f);
            for (var i = 0; i < numSample; i++)
            {
                if (gain[i] < 0.2f) gain[i] = 0.2f;
                powHigh[i] *= gain[i] * gain[i];
                totalHighAfter += powHigh[i];
            }
            var gainAdj = (float)Math.Sqrt(totalHigh / totalHighAfter);
            for (var i = 0; i < numSample; i++)
            {
                gain[i] *= gainAdj;
                var rr = HfAdjOffset + row0 + i;
                for (var j = sbStart; j < sbEnd; j++) { ORe[rr][j] *= gain[i]; OIm[rr][j] *= gain[i]; }
            }
        }
    }
}
