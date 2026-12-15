using System;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>
    /// Channel pair element of the USAC core (UsacCpeData, ISO/IEC 23003-3 5.3): common window, common max_sfb, M/S per band, complex stereo prediction (real and imaginary part,
    /// the MDST of the downmix is estimated from the current and the previous frame), TNS before or after the stereo processing. Both channels have to be frequency domain
    /// (an LPD channel in a pair is not supported). Follows Ittiam libxaac (ixheaacd_ext_ch_ele.c, Apache-2.0, see THIRD_PARTY_NOTICES.md) in float arithmetic.
    /// </summary>
    internal sealed partial class UsacCoreDecoder
    {
        private sealed class Ics
        {
            public int Seq, Shape, MaxSfb, NumGroups, NWin; public bool IsLong; public readonly int[] GroupLen = new int[8];
            public Ics Copy() { var c = (Ics)MemberwiseClone(); return c; }
        }

        // ---- stereo state kept between access units
        private readonly float[] _saveL = new float[1024], _saveR = new float[1024];      // spectra of the last window of the previous frame (after the stereo processing)
        private readonly int[] _alphaRe0 = new int[64], _alphaIm0 = new int[64];          // prediction coefficients of the previous frame, per band (delta coding in time)
        private readonly float[] _dmxRePrev = new float[1024];

        /// <summary>True if the last pair used complex prediction (diagnostics).</summary>
        public int LastMsMaskPresent { get; private set; }
        public bool LastCommonWindow { get; private set; }
        public bool LastComplexCoef { get; private set; }
        public bool LastUsePrevFrame { get; private set; }

        private Ics ReadIcs(AacBitReader br, int lastSeq)
        {
            var ics = new Ics();
            var winCoded = br.Read(2);
            ics.Seq = SelectWindowSequence(winCoded, lastSeq);
            ics.Shape = br.Read(1);
            ics.IsLong = ics.Seq != UsacFilterbank.EightShort;
            if (ics.IsLong) { ics.MaxSfb = br.Read(6); ics.NumGroups = 1; ics.GroupLen[0] = 1; ics.NWin = 1; }
            else
            {
                ics.MaxSfb = br.Read(4); ics.NWin = 8;
                var grouping = br.Read(7); var run = 1; var g = 0;
                for (var i = 1; i < 8; i++)
                {
                    if (((grouping >> (7 - i)) & 1) != 0) run++;
                    else { ics.GroupLen[g++] = run; run = 1; }
                }
                ics.GroupLen[g++] = run; ics.NumGroups = g;
            }
            return ics;
        }

        private static void CopyTns(TnsWindow[] from, TnsWindow[] to)
        {
            for (var w = 0; w < from.Length; w++)
            {
                to[w].NFilt = from[w].NFilt; to[w].CoefRes = from[w].CoefRes;
                for (var j = 0; j < 3; j++)
                {
                    var a = from[w].F[j]; var b = to[w].F[j];
                    b.Start = a.Start; b.Stop = a.Stop; b.Order = a.Order; b.Direction = a.Direction; Array.Copy(a.Coef, b.Coef, 16);
                }
            }
        }

        /// <summary>Decodes the core of a channel pair element; returns the two channels (core sampling rate, full scale 1.0). See <see cref="DecodeAccessUnit"/>.</summary>
        public float[][] DecodeAccessUnitPair(byte[] au, out int sbrStartBit)
        {
            try { return DecodePair(au, out sbrStartBit); }
            catch (Exception e) when (e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException || e is DivideByZeroException || e is InvalidOperationException)
            {
                Reset(); throw new AacException("damaged USAC access unit (" + e.GetType().Name + " in " + e.TargetSite?.Name + ")");
            }
        }

        private float[][] DecodePair(byte[] au, out int sbrStartBit)
        {
            if (!_stereo) throw new InvalidOperationException("not a stereo configuration");
            var br = new AacBitReader(au, 0, au.Length);
            var indep = br.ReadBool(); LastIndependencyFlag = indep;
            for (var e = 0; e < _extBefore; e++) SkipExtElement(br, null);

            var coreMode0 = br.Read(1); var coreMode1 = br.Read(1);
            if (coreMode0 != 0 || coreMode1 != 0) throw new NotSupportedException("channel pair with an LPD channel");
            var tnsActive = br.ReadBool(); var common = br.ReadBool();
            Ics? ics0 = null, ics1 = null; var msMask = 0; var msUsed = new bool[8, 64]; var maxSfbSte = 0;
            // complex prediction data
            var cplxUsed = new bool[8, 64]; var alphaRe = new int[8, 64]; var alphaIm = new int[8, 64]; var predDir = 0; var complexCoef = false; var usePrevFrame = false;
            if (common)
            {
                ics0 = ReadIcs(br, _ch[0].LastSequence);
                var numSfb = (ics0.IsLong ? _swbLong : _swbShort).Length;
                if (ics0.MaxSfb > numSfb) throw new AacException("max_sfb too large");
                var commonMax = br.ReadBool();
                ics1 = ics0.Copy();
                if (!commonMax) { ics1.MaxSfb = br.Read(ics0.IsLong ? 6 : 4); if (ics1.MaxSfb > numSfb) ics1.MaxSfb = numSfb; }
                maxSfbSte = Math.Max(ics0.MaxSfb, ics1.MaxSfb);
                msMask = br.Read(2);
                switch (msMask)
                {
                    case 1:
                        for (var g = 0; g < ics0.NumGroups; g++)
                            for (var sfb = 0; sfb < maxSfbSte; sfb++) msUsed[g, sfb] = br.ReadBool();
                        break;
                    case 2:
                        for (var g = 0; g < ics0.NumGroups; g++) for (var sfb = 0; sfb < numSfb; sfb++) msUsed[g, sfb] = true;
                        break;
                    case 3:
                        ReadComplexPredictionData(br, indep, ics0.NumGroups, maxSfbSte, cplxUsed, alphaRe, alphaIm, out predDir, out complexCoef, out usePrevFrame);
                        break;
                }
                if (msMask != 3) { Array.Clear(_alphaRe0); Array.Clear(_alphaIm0); }
            }
            else { Array.Clear(_alphaRe0); Array.Clear(_alphaIm0); }
            LastMsMaskPresent = msMask; LastCommonWindow = common; LastComplexCoef = complexCoef; LastUsePrevFrame = usePrevFrame;

            var tnsPresent = new int[2]; var tnsOnLr = false;
            if (tnsActive)
            {
                var commonTns = common && br.ReadBool();
                tnsOnLr = br.ReadBool();
                if (commonTns)
                {
                    ReadTns(br, ics0!.IsLong, ics0.NWin, (ics0.IsLong ? _swbLong : _swbShort).Length, _tns);
                    CopyTns(_tns, _tns1); tnsPresent[0] = tnsPresent[1] = 2;
                }
                else if (br.ReadBool()) tnsPresent[0] = tnsPresent[1] = 1;
                else { tnsPresent[1] = br.Read(1); tnsPresent[0] = 1 - tnsPresent[1]; }
            }

            var icsOut = new Ics[2];
            for (var c = 0; c < 2; c++)
                icsOut[c] = ParseFdChannelOfPair(br, au, _ch[c], c == 0 ? _tns : _tns1, c == 0 ? ics0 : ics1, tnsPresent[c], indep);

            var s0 = _ch[0].Spec; var s1 = _ch[1].Spec;
            var i0 = icsOut[0]; var i1 = icsOut[1];
            var swb = i0.IsLong ? _swbLong : _swbShort; var bins = i0.IsLong ? _ccfl : _binsShort;
            // the previous downmix (for the MDST estimate), taken with the prediction direction of this frame
            if (common)
            {
                var factor = predDir != 0 ? -1f : 1f; var offs = _ccfl - bins;
                for (var i = 0; i < bins; i++) _dmxRePrev[i] = (_saveL[i + offs] + factor * _saveR[i + offs]) * 0.5f;
            }

            var swb1 = i1.IsLong ? _swbLong : _swbShort; var bins1 = i1.IsLong ? _ccfl : _binsShort;
            void TnsBoth()
            {
                if (tnsPresent[0] != 0) ApplyTns(s0, swb, bins, i0.IsLong, i0.NWin, i0.MaxSfb, _tns);
                if (tnsPresent[1] != 0) ApplyTns(s1, swb1, bins1, i1.IsLong, i1.NWin, i1.MaxSfb, _tns1);
            }
            if (!tnsOnLr) TnsBoth();
            if (common)
            {
                if (msMask == 3) ComplexPredictionUpmix(s0, s1, i0, swb, bins, cplxUsed, alphaRe, alphaIm, predDir, complexCoef, usePrevFrame, _ch[0].Bank.PrevShape);
                else if (msMask > 0) MidSideStereo(s0, s1, i0, swb, bins, msUsed, Math.Max(i0.MaxSfb, i1.MaxSfb));
            }
            if (tnsOnLr) TnsBoth();
            // remember the last window of the stereo output for the next frame's prediction
            { var offs = _ccfl - bins; Array.Copy(s0, offs, _saveL, offs, bins); Array.Copy(s1, offs, _saveR, offs, bins); }

            var pcm = new float[2][];
            for (var c = 0; c < 2; c++)
            {
                var ch = _ch[c]; var ic = icsOut[c]; pcm[c] = new float[_ccfl];
                ch.Bank.Process(ic.Seq, ic.Shape, ch.Spec, pcm[c]);
                for (var i = 0; i < pcm[c].Length; i++) pcm[c][i] *= OutputScale;
                ch.LastSequence = ic.Seq;
            }
            _started = true; LastWindowSequence = i0.Seq; LastWindowShape = i0.Shape; LastMaxSfb = i0.MaxSfb; LastIsLpd = false;
            sbrStartBit = br.Pos;
            return pcm;
        }

        private Ics ParseFdChannelOfPair(AacBitReader br, byte[] au, Channel ch, TnsWindow[] tns, Ics? common, int tnsPresent, bool indep)
        {
            var globalGain = br.Read(8);
            int noiseLevel = 0, noiseOffset = 0;
            if (_noiseFilling) { noiseLevel = br.Read(3); noiseOffset = br.Read(5); }
            var ics = common ?? ReadIcs(br, ch.LastSequence);
            var swb = ics.IsLong ? _swbLong : _swbShort; var numSfb = swb.Length; var bins = ics.IsLong ? _ccfl : _binsShort;
            if (ics.MaxSfb > numSfb) throw new AacException("max_sfb too large");
            var maxSfb = ics.MaxSfb;
            var sf = new int[ics.NumGroups * 64]; var factor = globalGain;
            for (var g = 0; g < ics.NumGroups; g++)
                for (var b = 0; b < maxSfb; b++)
                {
                    if (g != 0 || b != 0) factor += AacHuffman.DecodeScaleFactor(br) - 60;
                    sf[g * 64 + b] = factor;
                }
            if (tnsPresent == 1) ReadTns(br, ics.IsLong, ics.NWin, numSfb, tns);
            else if (tnsPresent == 0) for (var w = 0; w < ics.NWin; w++) tns[w].NFilt = 0;

            var reset = indep || br.ReadBool();
            var maxSpec = maxSfb > 0 ? swb[maxSfb - 1] : 0;
            var arith = ch.Arith; arith.MapContext(bins, reset);
            Array.Clear(ch.Quant);
            if (maxSpec > 0)
            {
                var pos = br.Pos;
                for (var w = 0; w < ics.NWin; w++) pos = arith.DecodeBlock(au, pos, au.Length * 8, maxSpec, bins, ch.Quant, w * bins);
                br.Pos = pos;
            }
            else arith.EmptyBlock(bins);
            Dequantize(ch, swb, bins, ics.IsLong, ics.NumGroups, ics.GroupLen, maxSfb, sf, noiseLevel, noiseOffset);

            if (br.ReadBool())       // FAC data of a frequency domain frame that follows an LPD frame: not used in a pair, but keep the bit position right
            {
                var dummy = new int[129]; dummy[0] = br.Read(7);
                UsacLpdFrame.FacDecoding(ics.IsLong ? _ccfl / 8 : _ccfl / 16, dummy, 1, br);
            }
            return ics;
        }

        private void ReadComplexPredictionData(AacBitReader br, bool indep, int numGroups, int maxSfbSte, bool[,] used, int[,] alphaRe, int[,] alphaIm,
                                               out int predDir, out bool complexCoef, out bool usePrev)
        {
            var all = br.ReadBool();
            if (!all)
            {
                for (var g = 0; g < numGroups; g++)
                    for (var sfb = 0; sfb < maxSfbSte; sfb += 2)
                    {
                        used[g, sfb] = br.ReadBool();
                        if (sfb + 1 < maxSfbSte) used[g, sfb + 1] = used[g, sfb];
                    }
            }
            else for (var g = 0; g < numGroups; g++) for (var sfb = 0; sfb < maxSfbSte; sfb++) used[g, sfb] = true;
            predDir = br.Read(1); complexCoef = br.ReadBool(); usePrev = false;
            if (complexCoef) usePrev = !indep && br.ReadBool();
            var deltaTime = !indep && br.ReadBool();
            for (var g = 0; g < numGroups; g++)
            {
                for (var sfb = 0; sfb < maxSfbSte; sfb += 2)
                {
                    int lastRe, lastIm;
                    if (deltaTime) { lastRe = _alphaRe0[sfb]; lastIm = _alphaIm0[sfb]; }
                    else if (sfb > 0) { lastRe = alphaRe[g, sfb - 1]; lastIm = alphaIm[g, sfb - 1]; }
                    else lastRe = lastIm = 0;
                    if (used[g, sfb])
                    {
                        alphaRe[g, sfb] = -(AacHuffman.DecodeScaleFactor(br) - 60) + lastRe;
                        alphaIm[g, sfb] = complexCoef ? -(AacHuffman.DecodeScaleFactor(br) - 60) + lastIm : 0;
                    }
                    else { alphaRe[g, sfb] = 0; alphaIm[g, sfb] = 0; }
                    if (sfb + 1 < maxSfbSte) { alphaRe[g, sfb + 1] = alphaRe[g, sfb]; alphaIm[g, sfb + 1] = alphaIm[g, sfb]; }
                    _alphaRe0[sfb] = alphaRe[g, sfb]; _alphaIm0[sfb] = alphaIm[g, sfb];
                }
                for (var sfb = maxSfbSte; sfb < 64; sfb++) { alphaRe[g, sfb] = 0; alphaIm[g, sfb] = 0; _alphaRe0[sfb] = 0; _alphaIm0[sfb] = 0; }
            }
        }

        private static void MidSideStereo(float[] l, float[] r, Ics ics, short[] swb, int bins, bool[,] used, int nBand)
        {
            var win = 0;
            for (var g = 0; g < ics.NumGroups; g++)
            {
                for (var gw = 0; gw < ics.GroupLen[g]; gw++, win++)
                    for (var b = 0; b < nBand && b < swb.Length; b++)
                    {
                        if (!used[g, b]) continue;
                        var start = b == 0 ? 0 : swb[b - 1]; var end = swb[b]; var o = win * bins;
                        for (var k = start; k < end; k++) { var m = l[o + k]; var s = r[o + k]; l[o + k] = m + s; r[o + k] = m - s; }
                    }
            }
        }

        // ---- complex prediction

        // MDST estimation filters of libxaac, coefficients in Q15
        private static readonly short[] LongSin = { 0, 0, -16384, 0, 16384, 0, 0 }, LongKbd = { -2998, 0, -19052, 0, 19052, 0, 2998 }, LongSinKbd = { -1499, -1876, -17718, 0, 17718, 1876, 1499 }, LongKbdSin = { -1499, 1876, -17718, 0, 17718, -1876, 1499 };
        private static readonly short[] StartSin = { -3364, -3401, -18584, 0, 18584, 3401, 3364 }, StartKbd = { -4932, -1572, -19942, 0, 19942, 1572, 4932 }, StartSinKbd = { -3433, -3447, -18608, 0, 18608, 3447, 3433 }, StartKbdSin = { -4863, -1525, -19918, 0, 19918, 1525, 4863 };
        private static readonly short[] StopSin = { -3364, 3401, -18584, 0, 18584, -3401, 3364 }, StopKbd = { -4932, 1572, -19942, 0, 19942, -1572, 4932 }, StopSinKbd = { -4863, 1525, -19918, 0, 19918, -1525, 4863 }, StopKbdSin = { -3433, 3447, -18608, 0, 18608, -3447, 3433 };
        private static readonly short[] StopStartSin = { -6728, 0, -20785, 0, 20785, 0, 6728 }, StopStartKbd = { -6866, 0, -20831, 0, 20831, 0, 6866 }, StopStartSinKbd = { -6797, -46, -20808, 0, 20808, 46, 6797 }, StopStartKbdSin = { -6797, 46, -20808, 0, 20808, 46, 6797 };
        private static readonly short[] LsStartLeftSin = { 0, 3477, 8192, 10430, 8192, 3477, 0 }, LsStartLeftKbd = { 1950, 4054, 6114, 6982, 6114, 4054, 1950 };
        private static readonly short[] StopStopStartLeftSin = { 1262, 1285, 1299, 1304, 1299, 1285, 1262 }, StopStopStartLeftKbd = { 857, 866, 871, 873, 871, 866, 857 };

        private static short[] PickFilters(int seq, int shape, int prevShape, out short[] prevFilter)
        {
            switch (seq)
            {
                case UsacFilterbank.OnlyLong:
                case UsacFilterbank.EightShort:
                    prevFilter = prevShape == 0 ? LsStartLeftSin : LsStartLeftKbd;
                    return prevShape == 0 ? (shape == 0 ? LongSin : LongSinKbd) : (shape == 0 ? LongKbdSin : LongKbd);
                case UsacFilterbank.LongStart:
                    prevFilter = prevShape == 0 ? LsStartLeftSin : LsStartLeftKbd;
                    return prevShape == 0 ? (shape == 0 ? StartSin : StartSinKbd) : (shape == 0 ? StartKbdSin : StartKbd);
                case UsacFilterbank.LongStop:
                    prevFilter = prevShape == 0 ? StopStopStartLeftSin : StopStopStartLeftKbd;
                    return prevShape == 0 ? (shape == 0 ? StopSin : StopSinKbd) : (shape == 0 ? StopKbdSin : StopKbd);
                default:
                    prevFilter = prevShape == 0 ? StopStopStartLeftSin : StopStopStartLeftKbd;
                    return prevShape == 0 ? (shape == 0 ? StopStartSin : StopStartSinKbd) : (shape == 0 ? StopStartKbdSin : StopStartKbd);
            }
        }

        /// <summary>out[n] += parity factor * sum_t f[t] in[n + t - 3] / 32768, with the input mirrored at both ends (libxaac ixheaacd_filter_and_add).</summary>
        private static void FilterAndAdd(float[] input, int inOff, int length, short[] f, float[] output, int outOff, float factorEven, float factorOdd)
        {
            for (var n = 0; n < length; n++)
            {
                double sum = 0;
                for (var t = 0; t < 7; t++)
                {
                    var idx = n + t - 3;
                    if (idx < 0) idx = -1 - idx; else if (idx >= length) idx = 2 * length - 1 - idx;
                    sum += f[t] * (double)input[inOff + idx];
                }
                output[outOff + n] += (float)(sum / 32768.0 * ((n & 1) == 0 ? factorEven : factorOdd));
            }
        }

        private void ComplexPredictionUpmix(float[] l, float[] r, Ics ics, short[] swb, int bins, bool[,] used, int[,] alphaRe, int[,] alphaIm, int predDir, bool complexCoef, bool usePrev, int prevShape)
        {
            var factor = predDir != 0 ? -1f : 1f;
            var total = ics.NWin * bins;
            var dmxRe = new float[total]; var dmxIm = new float[total];
            var win = 0;
            for (var g = 0; g < ics.NumGroups; g++)
                for (var gw = 0; gw < ics.GroupLen[g]; gw++, win++)
                    for (var b = 0; b < swb.Length; b++)
                    {
                        var start = b == 0 ? 0 : swb[b - 1]; var end = swb[b]; var o = win * bins;
                        for (var k = start; k < end; k++)
                            dmxRe[o + k] = used[g, b] ? l[o + k] : (l[o + k] + factor * r[o + k]) * 0.5f;
                    }
            if (complexCoef)
            {
                var cur = PickFilters(ics.Seq, ics.Shape, prevShape, out var prevF);
                for (var w = 0; w < ics.NWin; w++)
                {
                    FilterAndAdd(dmxRe, w * bins, bins, cur, dmxIm, w * bins, 1, 1);
                    if (w > 0) FilterAndAdd(dmxRe, (w - 1) * bins, bins, prevF, dmxIm, w * bins, -1, 1);
                    else if (usePrev) FilterAndAdd(_dmxRePrev, 0, bins, prevF, dmxIm, 0, -1, 1);
                }
            }
            win = 0;
            for (var g = 0; g < ics.NumGroups; g++)
                for (var gw = 0; gw < ics.GroupLen[g]; gw++, win++)
                    for (var b = 0; b < swb.Length; b++)
                    {
                        if (!used[g, b]) continue;
                        var ar = alphaRe[g, b] * 0.1f; var ai = alphaIm[g, b] * 0.1f;
                        var start = b == 0 ? 0 : swb[b - 1]; var end = swb[b]; var o = win * bins;
                        for (var k = start; k < end; k++)
                        {
                            var i = o + k;
                            var midSide = r[i] - ar * l[i] - (complexCoef ? ai * dmxIm[i] : 0f);
                            r[i] = factor * (l[i] - midSide);
                            l[i] = l[i] + midSide;
                        }
                    }
        }
    }
}
