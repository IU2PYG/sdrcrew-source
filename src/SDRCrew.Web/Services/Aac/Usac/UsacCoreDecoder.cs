using System;
using System.Collections.Generic;
using SDRCrew.Web.Services.Drm;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>What was found in one USAC extension element of an access unit.</summary>
    internal readonly struct UsacExtElementInfo
    {
        public readonly bool Present; public readonly int PayloadBytes; public readonly bool IsFill;
        public UsacExtElementInfo(bool present, int payloadBytes, bool isFill) { Present = present; PayloadBytes = payloadBytes; IsFill = isFill; }
        public override string ToString() => Present ? $"ext element: {PayloadBytes} byte{(IsFill ? " (fill)" : "")}" : "ext element: absent";
    }

    /// <summary>
    /// Core decoder of USAC / xHE-AAC (ISO/IEC 23003-3): access unit bits to core PCM (before eSBR), mono single channel element.
    /// Supported: frequency domain core (long, start, 8 short, stop windows, sine and KBD shapes, scale factors, noise filling, TNS, context based arithmetic
    /// spectral coding with arith reset on the independency flag), linear prediction domain core (ACELP with all 8 core modes, TCX 256/512/1024 with the same
    /// arithmetic coder and noise filling, LPC quantised by algebraic VQ, FAC, bass post filter), and the transitions between the two (FAC, overlap hand over,
    /// window slopes of 2*lfac). Core frame length 1024 and 768.
    /// Not supported yet (NotSupportedException): channel pair elements (common window, M/S, complex prediction), time warped MDCT, LFE, an EIGHT_SHORT window
    /// that follows an LPD frame is implemented but was not verified against a reference (the libxaac encoder never produces it).
    /// After an exception from <see cref="DecodeAccessUnit"/> the caller should <see cref="Reset"/> the decoder (or accept a few glitchy frames).
    /// Algorithms and tables follow Ittiam libxaac (Apache-2.0, see THIRD_PARTY_NOTICES.md); the arithmetic is floating point.
    /// </summary>
    internal sealed partial class UsacCoreDecoder
    {
        /// <summary>The spectral values are scaled for 16 bit PCM; the output is divided by this so that full scale is 1.0.</summary>
        public const float OutputScale = 1f / 32768f;
        private const int SfOffset = 100;
        private const int TnsMaxFilt = 3;

        // ---- configuration
        private readonly int _ccfl, _rateRow;
        private readonly bool _noiseFilling;
        private readonly short[] _swbLong, _swbShort;      // cumulative end line of every scale factor band, long window and short window
        private readonly int _binsShort;
        public int FrameLength => _ccfl;
        public int CoreSampleRate { get; }
        /// <summary>Number of USAC extension elements after the single channel element (from the static configuration).</summary>
        public int ExtElements { get; }
        private readonly int _extBefore;

        // ---- state kept from access unit to access unit (one entry per core channel; only channel 0 is used now)
        private sealed class Channel
        {
            public readonly UsacArithmeticDecoder Arith = new();
            public readonly UsacFilterbank Bank;
            public uint Seed = 0x3039;
            public int LastSequence;                        // window sequence of the previous frame (after the start/stop-start conversion)
            public readonly int[] Quant = new int[1024];
            public readonly float[] Spec = new float[1024];
            public Channel(int ccfl) { Bank = new UsacFilterbank(ccfl); }
        }
        private readonly Channel[] _ch; private readonly bool _stereo;

        // LPD (ACELP/TCX) part: state shared with the time domain overlap
        private readonly UsacLpdDecoder _lpd; private readonly UsacLpdFrame _lpdFrame = new();
        private readonly float[] _overlap;              // overlap buffer of the LPD <-> FD transitions, 16 bit PCM units
        private bool _prevLpd, _started;
        private bool _fdFacPresent; private readonly int[] _fdFacData = new int[129];      // FAC data of a frequency domain frame
        public bool LastIsLpd { get; private set; }
        public int[] LastLpdMod { get; } = new int[4];
        public int LastAcelpCoreMode { get; private set; }
        public int LastFacDataPresent => _lpdFrame.FacDataPresent;
        public int LastShortFac => _lpdFrame.ShortFacFlag;
        public int LastCoreModeLast => _lpdFrame.CoreModeLast;

        // ---- information about the last decoded frame (for diagnostics and tests)
        public int LastWindowSequence { get; private set; }
        public int LastWindowShape { get; private set; }
        public int LastMaxSfb { get; private set; }
        public bool LastTnsActive { get; private set; }
        public bool LastIndependencyFlag { get; private set; }
        public int LastGlobalGain { get; private set; }
        public int LastNoiseLevel { get; private set; }
        public int LastNoiseOffset { get; private set; }

        private sealed class TnsFilter { public int Start, Stop, Order, Direction; public readonly int[] Coef = new int[16]; }
        private sealed class TnsWindow { public int NFilt, CoefRes; public readonly TnsFilter[] F = { new TnsFilter(), new TnsFilter(), new TnsFilter() }; }
        private readonly TnsWindow[] _tns = new TnsWindow[8];
        private readonly TnsWindow[] _tns1 = new TnsWindow[8];       // right channel of a channel pair

        /// <summary>For a DRM xHE-AAC stream: <paramref name="outputSampleRateHz"/> is the sampling rate after eSBR (the audio sampling rate of the DRM service).</summary>
        public UsacCoreDecoder(DrmXheaacConfig cfg, int outputSampleRateHz)
            : this(cfg.CoreSbrFrameLengthIndex == 2 ? 768 : 1024, CoreRate(cfg, outputSampleRateHz), cfg.NoiseFilling, cfg.ExtElements, cfg.Stereo && cfg.StereoConfigIndex != 1) { }   // stereoConfigIndex 1: one core channel (MPS212 parametric stereo on top)

        /// <param name="extElementsBefore">Extension elements that precede the single channel element in the configuration (none in DRM; the Ittiam encoder puts the audio pre-roll element first).</param>
        public UsacCoreDecoder(int coreFrameLength, int coreSampleRateHz, bool noiseFilling, int extElements = 0, bool stereo = false, int extElementsBefore = 0)
        {
            _stereo = stereo;
            if (coreFrameLength != 1024 && coreFrameLength != 768) throw new NotSupportedException("core frame length " + coreFrameLength);
            _ccfl = coreFrameLength; CoreSampleRate = coreSampleRateHz; _noiseFilling = noiseFilling; ExtElements = extElements; _extBefore = extElementsBefore;
            // the scale factor band table is picked by the core sampling rate (for 768 lines with the rate of the 1024 frame, as libxaac does)
            var rate = coreFrameLength == 768 ? 4 * coreSampleRateHz / 3 : coreSampleRateHz;
            var row = 0; for (; row < 11; row++) if (UsacTables.RateBoundaries[row] <= rate) break;
            _rateRow = row;
            _swbLong = coreFrameLength == 768 ? UsacTables.SfbLong768[row] : UsacTables.SfbLong1024[row];
            _swbShort = coreFrameLength == 768 ? UsacTables.SfbShort96[row] : UsacTables.SfbShort128[row];
            _binsShort = coreFrameLength / 8;
            _ch = stereo ? new[] { new Channel(_ccfl), new Channel(_ccfl) } : new[] { new Channel(_ccfl) };
            _lpd = new UsacLpdDecoder(_ccfl, coreSampleRateHz); _overlap = new float[_ccfl];
            for (var i = 0; i < 8; i++) { _tns[i] = new TnsWindow(); _tns1[i] = new TnsWindow(); }
        }

        private static int CoreRate(DrmXheaacConfig cfg, int outRate) => cfg.SbrRatioNum switch { 2 => outRate / 2, 4 => outRate / 4, 8 => outRate * 3 / 8, _ => outRate };

        /// <summary>Forgets everything kept between access units (stream start, after lost units).</summary>
        public void Reset()
        {
            foreach (var c in _ch) { c.Arith.Clear(); c.Bank.Reset(); c.Seed = 0x3039; c.LastSequence = 0; }
            _prevLpd = false; _started = false; Array.Clear(_overlap); _lpd.ResetAcelp(null, false); _lpd.ClearMemories();
        }

        // ------------------------------------------------------------------------------------------------------------------------------------------
        // access unit

        /// <summary>
        /// Decodes the core of one access unit. Returns FrameLength samples (core sampling rate, full scale = 1.0). <paramref name="sbrStartBit"/> is the
        /// bit position in <paramref name="au"/> right after the core coder data of the single channel element, where UsacSbrData begins.
        /// Throws AacException for damaged data and NotSupportedException for features that are not implemented.
        /// </summary>
        public float[] DecodeAccessUnit(byte[] au, out int sbrStartBit)
        {
            try { return DecodeAccessUnitCore(au, out sbrStartBit); }
            catch (Exception e) when (e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException || e is DivideByZeroException || e is InvalidOperationException)
            {
                // damaged data that slipped through the plausibility checks: report it like any other bit stream error and start the next unit clean
                Reset(); throw new AacException("damaged USAC access unit (" + e.GetType().Name + " in " + e.TargetSite?.Name + ")");
            }
        }

        private float[] DecodeAccessUnitCore(byte[] au, out int sbrStartBit)
        {
            var br = new AacBitReader(au, 0, au.Length);
            var indep = br.ReadBool(); LastIndependencyFlag = indep;
            for (var e = 0; e < _extBefore; e++) SkipExtElement(br, null);

            // usacSingleChannelElement -> UsacCoreCoderData(nrCoreCoderChannels = 1)
            var coreMode = br.Read(1);
            if (coreMode != 0) return DecodeLpdFrame(br, au, indep, out sbrStartBit);
            var afterLpd = _prevLpd;
            if (afterLpd) _lpd.LpdUpdate(_overlap);
            var tnsDataPresent = br.ReadBool();
            var ch = _ch[0]; LastIsLpd = false;
            ParseFdChannelStream(br, au, ch, tnsDataPresent, indep, out var seq, out var shape, out var maxSfb);

            var pcm = new float[_ccfl];
            if (afterLpd)
            {
                var lfac = seq == UsacFilterbank.EightShort ? _ccfl / 16 : _ccfl / 8;
                ch.Bank.Process(seq, shape, ch.Spec, pcm, 0, _overlap, _fdFacPresent ? _lpd.FdFac(_fdFacData, lfac) : null, lfac);
                _lpd.BpfFix(pcm, seq == UsacFilterbank.EightShort);
                Array.Clear(_overlap); _prevLpd = false;
            }
            else ch.Bank.Process(seq, shape, ch.Spec, pcm);
            for (var i = 0; i < pcm.Length; i++) pcm[i] *= OutputScale;
            ch.LastSequence = seq; _started = true;
            LastWindowSequence = seq; LastWindowShape = shape; LastMaxSfb = maxSfb;
            sbrStartBit = br.Pos;
            return pcm;
        }

        private float[] DecodeLpdFrame(AacBitReader br, byte[] au, bool indep, out int sbrStartBit)
        {
            var ch = _ch[0]; var wasShort = false;
            if (!_prevLpd)
            {
                // the LPD part starts: at the start of the stream (overlap empty) or after a frequency domain frame (its unwindowed second half is the overlap)
                wasShort = _started && ch.LastSequence == UsacFilterbank.EightShort;
                if (_started)
                {
                    if (!ch.Bank.RawOverlapValid) throw new AacException("no overlap to hand over");
                    Array.Copy(ch.Bank.RawOverlap, _overlap, _ccfl);
                }
                else Array.Clear(_overlap);
                _lpd.ResetAcelp(_overlap, wasShort); _lpd.ClearMemories();
            }
            _lpdFrame.Parse(br, au, ch.Arith, indep, _lpd.ModePrev, _lpd.LenSubfrm, _lpd.NumSubfr, _ccfl);
            var pcm = _lpd.Decode(_lpdFrame, ref ch.Seed, _overlap);
            if (!_prevLpd)
            {
                // td_frm_dec of the first frame: the part that belongs to the (absent) frequency domain overlap is replaced by the overlap buffer
                var lfac = wasShort ? _ccfl / 16 : _ccfl / 8;
                if (_lpdFrame.Mod[0] == 0)
                {
                    for (var i = 0; i < _ccfl / 2 - lfac - UsacLpdTools.LenSubfr; i++) pcm[i] = 0f;
                    for (var i = _ccfl / 2 - lfac - UsacLpdTools.LenSubfr; i < _ccfl / 2; i++) _overlap[i] = 0f;
                }
                else
                {
                    for (var i = 0; i < _ccfl / 2 - lfac; i++) pcm[i] = 0f;
                    for (var i = _ccfl / 2 - lfac; i < _ccfl; i++) _overlap[i] = 0f;
                }
            }
            for (var i = 0; i < _ccfl; i++) { pcm[i] = (_overlap[i] + pcm[i]) * OutputScale; _overlap[i] = 0f; }
            _prevLpd = true; _started = true; ch.LastSequence = UsacFilterbank.EightShort; ch.Bank.Reset();
            LastIsLpd = true; LastAcelpCoreMode = _lpdFrame.AcelpCoreMode; Array.Copy(_lpdFrame.Mod, LastLpdMod, 4);
            LastWindowSequence = UsacFilterbank.EightShort; LastWindowShape = 0; LastMaxSfb = 0; LastTnsActive = false; LastIndependencyFlag = indep;
            sbrStartBit = br.Pos;
            return pcm;
        }

        /// <summary>
        /// Walks over the USAC extension elements (fill elements) that follow the single channel element and its SBR data, starting at <paramref name="bitPos"/>.
        /// Returns the bit position after them. Needs the end of the SBR data, so it is called after the eSBR parser.
        /// </summary>
        public int ParseExtensionElements(byte[] au, int bitPos, List<UsacExtElementInfo>? report = null)
        {
            var br = new AacBitReader(au, 0, au.Length); br.Pos = bitPos;
            for (var e = 0; e < ExtElements; e++) SkipExtElement(br, report);
            return br.Pos;
        }

        // one usacExtElement of an access unit: present flag, length, payload (skipped)
        private static void SkipExtElement(AacBitReader br, List<UsacExtElementInfo>? report)
        {
            if (!br.ReadBool()) { report?.Add(new UsacExtElementInfo(false, 0, false)); return; }
            if (br.ReadBool()) throw new NotSupportedException("extension element with the default length");      // the DRM configuration declares none
            var len = br.Read(8);
            if (len == 255) len += br.Read(16) - 2;
            if (br.BitsLeft < len * 8) throw new AacException("extension element longer than the access unit");
            var fill = len > 0; var start = br.Pos;
            for (var i = 0; i < len; i++) if (br.Read(8) != 0xA5) fill = false;
            br.Pos = start + len * 8;
            report?.Add(new UsacExtElementInfo(true, len, fill));
        }

        // ------------------------------------------------------------------------------------------------------------------------------------------
        // fd_channel_stream

        private static int SelectWindowSequence(int coded, int last)
        {
            switch (coded)
            {
                case UsacFilterbank.OnlyLong: return UsacFilterbank.OnlyLong;
                case UsacFilterbank.LongStart:
                    return last == UsacFilterbank.LongStart || last == UsacFilterbank.EightShort || last == UsacFilterbank.StopStart ? UsacFilterbank.StopStart : UsacFilterbank.LongStart;
                case UsacFilterbank.LongStop: return UsacFilterbank.LongStop;      // value 3 of the 2-bit field
                default: return UsacFilterbank.EightShort;                          // value 2
            }
        }

        private void ParseFdChannelStream(AacBitReader br, byte[] au, Channel ch, bool tnsDataPresent, bool indep, out int seq, out int shape, out int maxSfb)
        {
            var globalGain = br.Read(8); LastGlobalGain = globalGain;
            int noiseLevel = 0, noiseOffset = 0;
            if (_noiseFilling) { noiseLevel = br.Read(3); noiseOffset = br.Read(5); }
            LastNoiseLevel = noiseLevel; LastNoiseOffset = noiseOffset;

            // ics_info (common_window = 0 for a single channel)
            var winCoded = br.Read(2);
            seq = SelectWindowSequence(winCoded, ch.LastSequence);
            shape = br.Read(1);
            var isLong = seq != UsacFilterbank.EightShort;
            var groupLen = new int[8]; var numGroups = 1; var nWin = 1;
            if (isLong) { maxSfb = br.Read(6); groupLen[0] = 1; }
            else
            {
                maxSfb = br.Read(4); nWin = 8;
                var grouping = br.Read(7); var run = 1; numGroups = 0;
                for (var i = 1; i < 8; i++)
                {
                    if (((grouping >> (7 - i)) & 1) != 0) run++;
                    else { groupLen[numGroups++] = run; run = 1; }
                }
                groupLen[numGroups++] = run;
            }
            var swb = isLong ? _swbLong : _swbShort; var numSfb = swb.Length; var bins = isLong ? _ccfl : _binsShort;
            if (maxSfb > numSfb) throw new AacException("max_sfb too large");
            // (time warped MDCT is not signalled by the DRM configuration)

            // scale_factor_data: one Huffman coded delta for every band of every group, the first value is the global gain
            var sf = new int[numGroups * 64];
            var factor = globalGain;
            for (var g = 0; g < numGroups; g++)
                for (var b = 0; b < maxSfb; b++)
                {
                    if (g != 0 || b != 0) factor += AacHuffman.DecodeScaleFactor(br) - 60;
                    sf[g * 64 + b] = factor;
                }

            // tns_data
            LastTnsActive = tnsDataPresent;
            if (tnsDataPresent) ReadTns(br, isLong, nWin, numSfb); else for (var w = 0; w < nWin; w++) _tns[w].NFilt = 0;

            // ac_spectral_data
            var reset = indep || br.ReadBool();
            var maxSpec = maxSfb > 0 ? swb[maxSfb - 1] : 0;
            var arith = ch.Arith;
            arith.MapContext(bins, reset);
            Array.Clear(ch.Quant);
            if (maxSpec > 0)
            {
                var pos = br.Pos;
                for (var w = 0; w < nWin; w++) pos = arith.DecodeBlock(au, pos, au.Length * 8, maxSpec, bins, ch.Quant, w * bins);
                br.Pos = pos;
            }
            else arith.EmptyBlock(bins);
            Dequantize(ch, swb, bins, isLong, numGroups, groupLen, maxSfb, sf, noiseLevel, noiseOffset);

            _fdFacPresent = br.ReadBool();
            if (_fdFacPresent)
            {
                Array.Clear(_fdFacData);
                _fdFacData[0] = br.Read(7);
                UsacLpdFrame.FacDecoding(isLong ? _ccfl / 8 : _ccfl / 16, _fdFacData, 1, br);
            }

            if (tnsDataPresent) ApplyTns(ch.Spec, swb, bins, isLong, nWin, maxSfb);
        }

        // ------------------------------------------------------------------------------------------------------------------------------------------
        // inverse quantisation and noise filling

        private static readonly double[] Pow43 = BuildPow43();
        private static double[] BuildPow43() { var t = new double[8192]; for (var i = 0; i < t.Length; i++) t[i] = Math.Pow(i, 4.0 / 3.0); return t; }

        private void Dequantize(Channel ch, short[] swb, int bins, bool isLong, int numGroups, int[] groupLen, int maxSfb, int[] sf, int noiseLevel, int noiseOffset)
        {
            var quant = ch.Quant; var spec = ch.Spec;
            Array.Clear(spec);
            var nfStart = _ccfl == 768 ? (isLong ? 120 : 15) : (isLong ? 160 : 20);
            var noiseAmp = noiseLevel > 0 ? Math.Pow(2.0, (noiseLevel - 14) / 3.0) : 0.0;
            var winTot = 0;
            for (var g = 0; g < numGroups; g++)
            {
                for (var b = 0; b < maxSfb; b++)
                {
                    var start = b == 0 ? 0 : swb[b - 1]; var end = swb[b];
                    var fac = sf[g * 64 + b] - SfOffset;
                    var allZero = true;
                    if (_noiseFilling)
                        for (var gw = 0; gw < groupLen[g] && allZero; gw++)
                            for (var k = start; k < end; k++) if (quant[(winTot + gw) * bins + k] != 0) { allZero = false; break; }
                    if (_noiseFilling && allZero) fac += noiseOffset - 16;
                    var gain = Math.Pow(2.0, fac * 0.25);
                    var nfPresent = _noiseFilling && start >= nfStart;
                    for (var gw = 0; gw < groupLen[g]; gw++)
                    {
                        var baseIdx = (winTot + gw) * bins;
                        for (var k = start; k < end; k++)
                        {
                            var q = quant[baseIdx + k];
                            if (q == 0)
                            {
                                if (nfPresent)
                                {
                                    ch.Seed = unchecked(ch.Seed * 69069u + 5u);
                                    var sign = (ch.Seed & 0x10000) != 0 ? -1.0 : 1.0;
                                    spec[baseIdx + k] = (float)(sign * noiseAmp * gain);
                                }
                                continue;
                            }
                            var a = q < 0 ? -q : q; if (a > 8191) a = 8191;
                            var v = Pow43[a] * gain;
                            spec[baseIdx + k] = (float)(q < 0 ? -v : v);
                        }
                    }
                }
                winTot += groupLen[g];
            }
        }

        // ------------------------------------------------------------------------------------------------------------------------------------------
        // TNS

        private void ReadTns(AacBitReader br, bool isLong, int nWin, int numSfb, TnsWindow[]? tns = null)
        {
            tns ??= _tns;
            int nFiltBits = isLong ? 2 : 1, startBits = isLong ? 6 : 4, orderBits = isLong ? 4 : 3;
            for (var w = 0; w < nWin; w++)
            {
                var t = tns[w];
                t.NFilt = br.Read(nFiltBits);
                if (t.NFilt == 0) continue;
                t.CoefRes = br.Read(1) + 3;
                var top = numSfb;
                for (var j = 0; j < t.NFilt; j++)
                {
                    var f = t.F[j];
                    f.Stop = top; top = f.Start = top - br.Read(startBits);
                    f.Order = br.Read(orderBits);
                    if (f.Order == 0) continue;
                    f.Direction = br.Read(1);
                    var compress = br.Read(1);
                    var res = t.CoefRes - compress;
                    for (var k = 0; k < f.Order; k++)
                    {
                        var v = br.Read(res);
                        if ((v & (1 << (res - 1))) != 0) v -= 1 << res;     // two's complement
                        f.Coef[k] = v;
                    }
                }
            }
        }

        // reflection coefficient of a TNS index (iqfac as in the AAC/USAC standard)
        private static double TnsParcor(int idx, int coefRes)
        {
            var half = 1 << (coefRes - 1);
            var iq = idx >= 0 ? (half - 0.5) / (Math.PI / 2) : (half + 0.5) / (Math.PI / 2);
            return Math.Sin(idx / iq);
        }

        private void ApplyTns(float[] spec, short[] swb, int bins, bool isLong, int nWin, int maxSfb, TnsWindow[]? tns = null)
        {
            tns ??= _tns;
            var maxBands = UsacTables.TnsMaxBands[_rateRow, isLong ? 0 : 1];
            var lpc = new double[17]; var tmp = new double[17]; var state = new double[17];
            for (var w = 0; w < nWin; w++)
            {
                var t = tns[w];
                for (var fi = 0; fi < t.NFilt; fi++)
                {
                    var f = t.F[fi];
                    if (f.Order == 0) continue;
                    // parcor -> lpc (step up)
                    Array.Clear(lpc); lpc[0] = 1;
                    for (var m = 0; m < f.Order; m++)
                    {
                        var k = TnsParcor(f.Coef[m], t.CoefRes);
                        tmp[0] = 1;
                        for (var i = 1; i <= m; i++) tmp[i] = lpc[i] + k * lpc[m + 1 - i];
                        tmp[m + 1] = k;
                        for (var i = 0; i <= m + 1; i++) lpc[i] = tmp[i];
                    }
                    var startBand = Math.Min(Math.Min(f.Start, maxBands), maxSfb);
                    var stopBand = Math.Min(Math.Min(f.Stop, maxBands), maxSfb);
                    if (startBand > swb.Length || stopBand > swb.Length) throw new AacException("TNS band out of range");
                    var start = startBand > 0 ? swb[startBand - 1] : 0;
                    var stop = stopBand > 0 ? swb[stopBand - 1] : 0;
                    var size = stop - start;
                    if (size <= 0) continue;
                    var off = w * bins;
                    Array.Clear(state);
                    for (var n = 0; n < size; n++)
                    {
                        var idx = off + (f.Direction != 0 ? stop - 1 - n : start + n);
                        double y = spec[idx];
                        for (var j = 1; j <= f.Order; j++) y -= lpc[j] * state[j - 1];
                        for (var j = f.Order - 1; j > 0; j--) state[j] = state[j - 1];
                        state[0] = y;
                        spec[idx] = (float)y;
                    }
                }
            }
        }
    }
}
