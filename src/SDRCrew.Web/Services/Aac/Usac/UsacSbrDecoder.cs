// Enhanced SBR (eSBR) decoder of USAC / xHE-AAC (ISO/IEC 23003-3 clause 7.5), single channel element, ratios 4:1 (verified) and 2:1.
// Written in C# after the ISO algorithm and following the structure of Ittiam libxaac (decoder/ixheaacd_sbr*.c, ixheaacd_env_*.c, ixheaacd_lpp_tran.c,
// ixheaacd_esbr_envcal.c, ixheaacd_freq_sca.c), Apache License 2.0, Copyright (c) 2018 Ittiam Systems Pvt. Ltd. See THIRD_PARTY_NOTICES.md.
using System;
using SDRCrew.Web.Services.Drm;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>
    /// eSBR decoder for one mono channel. Feed it, per access unit, the decoded core samples (1024 samples at the core rate, in the same units as the output,
    /// i.e. 16-bit scale floats) and the position in the access unit where the UsacSbrData begins; it returns the SBR-extended output
    /// (4096 samples for the 4:1 ratio, 2048 for 2:1).
    /// <para>Supported: SCE, sbrRatioIndex 4:1 and 2:1, no harmonic transposer, no PVC, inter-TES (untested). With harmonicSBR or PVC configured the decoder
    /// still runs but outputs the band-limited core only (see <see cref="Unsupported"/>).</para>
    /// </summary>
    internal sealed partial class UsacSbrDecoder
    {
        private const int HfAdjOffset = 2;          // SBR_HF_ADJ_OFFSET
        private const int TimeSlots = 16;           // SBR_TIME_SLOTS: envelope time slots per frame
        private const int Rows = 96;

        private readonly DrmXheaacConfig _cfg;
        private readonly int _outRate;
        private readonly bool _usf4;                // 4:1
        private readonly int _m;                    // analysis QMF bands
        private readonly int _rate;                 // QMF slots per envelope time slot
        private readonly int _slots;                // QMF slots per frame (= synthesis slots)
        private readonly int _opDelay;              // slots of delay between core and SBR output
        private readonly int _coreLen;              // core samples per access unit

        // default header (from the stream configuration) and the current header
        private readonly UsacSbrHeader _dflt = new UsacSbrHeader();
        private readonly UsacSbrHeader _hdr = new UsacSbrHeader();
        private readonly UsacSbrFreqBands _fb = new UsacSbrFreqBands();
        private bool _active;                       // sync_state == SBR_ACTIVE

        // QMF buffers: the real/imag matrices of libxaac (qmf_buf = low band from the analysis, sbrOut = generated + adjusted high band)
        internal readonly float[][] QRe, QIm, ORe, OIm;
        private readonly UsacQmfAnalysis _ana;
        private readonly UsacQmfSynthesis _syn = new UsacQmfSynthesis();
        private readonly float[] _synRe = new float[64], _synIm = new float[64];

        /// <summary>Test hook: when set (two matrices real/imag, <c>Rows</c> x 64) the high band right after HF generation is copied here.</summary>
        internal float[][][]? DebugHf;

        /// <summary>Non-null if the configured tools (harmonic SBR, PVC) are not supported; the output is then the core band only.</summary>
        public string? Unsupported { get; }
        /// <summary>First and one-past-last QMF slot of the frame for which the high band is generated (test aid).</summary>
        internal (int Start, int End) GeneratedSlots => (_rate * _fr.Border[0], _slots + (_fr.Border[_fr.NumEnv] - TimeSlots) * _rate);
        /// <summary>Noise generator phase after a reset (0 in the standard); a test can set it to continue the state of a reference that had decoded pre-roll frames.</summary>
        internal int StartPhaseIndex;
        /// <summary>Number of output samples per access unit.</summary>
        public int OutputLength => _slots * 64;
        /// <summary>True if the last access unit carried valid SBR data that was applied.</summary>
        public bool LastFrameSbr { get; private set; }
        /// <summary>Reason why the last SBR payload was rejected, or null.</summary>
        public string? LastError { get; private set; }

        public UsacSbrDecoder(DrmXheaacConfig cfg, int outputRate)
        {
            _cfg = cfg; _outRate = outputRate;
            // coreSbrFrameLengthIndex (ISO/IEC 23003-3 table 70): 1 = 1024 no SBR, 2 = 768 with 8:3, 3 = 1024 with 2:1, 4 = 1024 with 4:1.
            // (DrmXheaacConfig.SbrRatioIndex maps indices 2 and 3 the other way round, so the index is used directly here.)
            switch (cfg.CoreSbrFrameLengthIndex)
            {
                case 4: _usf4 = true; _m = 16; _rate = 4; _slots = 64; _opDelay = 12; break;     // 4:1
                case 3: _usf4 = false; _m = 32; _rate = 2; _slots = 32; _opDelay = 6; break;     // 2:1
                case 2: throw new NotSupportedException("eSBR 8:3 is not implemented");
                default: throw new NotSupportedException("the stream has no SBR (coreSbrFrameLengthIndex 1)");
            }
            _coreLen = _m * _slots;
            if (cfg.Stereo && cfg.StereoConfigIndex > 1) throw new NotSupportedException("stereoConfigIndex " + cfg.StereoConfigIndex);     // 0: channel pair (UsacSbrPair), 1: the SBR data is that of a single channel
            if (cfg.HarmonicSbr) Unsupported = "harmonic SBR (HBE) is not implemented";
            else if (cfg.Pvc) Unsupported = "PVC is not implemented";

            // default header values; missing extras take the standard defaults
            _dflt.StartFreq = cfg.StartFreq; _dflt.StopFreq = cfg.StopFreq;
            if (cfg.HeaderExtra1) { _dflt.FreqScale = cfg.FreqScale; _dflt.AlterScale = cfg.AlterScale; _dflt.NoiseBands = cfg.NoiseBands; }
            else { _dflt.FreqScale = 2; _dflt.AlterScale = 1; _dflt.NoiseBands = 2; }
            if (cfg.HeaderExtra2) { _dflt.LimiterBands = cfg.LimiterBands; _dflt.LimiterGains = cfg.LimiterGains; _dflt.InterpolFreq = cfg.InterpolFreq; _dflt.SmoothingMode = cfg.SmoothingMode; }
            else { _dflt.LimiterBands = 2; _dflt.LimiterGains = 2; _dflt.InterpolFreq = 1; _dflt.SmoothingMode = 1; }

            QRe = Alloc(); QIm = Alloc(); ORe = Alloc(); OIm = Alloc();
            _ana = new UsacQmfAnalysis(_m);
            InitState();
        }

        private static float[][] Alloc()
        {
            var a = new float[Rows][];
            for (var i = 0; i < Rows; i++) a[i] = new float[64];
            return a;
        }

        /// <summary>Forgets all state (new stream or after a long gap).</summary>
        public void Reset()
        {
            foreach (var m in new[] { QRe, QIm, ORe, OIm }) foreach (var r in m) Array.Clear(r, 0, r.Length);
            _ana.Reset(); _syn.Reset();
            _active = false; _fb.QmfSbPrev = 64;
            InitState();
        }

        /// <summary>
        /// Decodes the SBR data of one access unit.
        /// </summary>
        /// <param name="au">The complete access unit (bit 0 is usacIndependencyFlag).</param>
        /// <param name="sbrStartBit">Bit position in <paramref name="au"/> where the UsacSbrData begins (right after the core coder data).</param>
        /// <param name="corePcm">The decoded core output, 1024 samples (16-bit scale).</param>
        /// <returns>The output samples: 4096 for the 4:1 ratio, 2048 for 2:1 (16-bit scale, not clipped).</returns>
        public float[] Process(byte[] au, int sbrStartBit, float[] corePcm)
        {
            Begin(au, sbrStartBit);
            Analyze(corePcm);
            return End();
        }

        private bool _process;

        /// <summary>Bit position right after the SBR data of the last access unit (where Mps212Data begins), or -1 if the SBR data could not be parsed.</summary>
        public int SbrEndBit { get; private set; } = -1;

        /// <summary>First part of <see cref="Process"/>: parses the SBR data and shifts the overlap rows.</summary>
        public void Begin(byte[] au, int sbrStartBit)
        {
            var indep = au.Length > 0 && (au[0] & 0x80) != 0;
            LastError = null; LastFrameSbr = false; SbrEndBit = -1;
            var parsed = false;
            if (Unsupported == null)
            {
                try { parsed = ParseAndDecode(au, sbrStartBit, indep); }
                catch (Exception ex) when (ex is IndexOutOfRangeException || ex is InvalidOperationException) { parsed = false; LastError ??= "SBR payload overrun"; }
            }
            else LastError = Unsupported;
            AfterParse(parsed);
        }

        /// <summary>Second half of <see cref="Begin"/>: decides whether the frame is processed and shifts the overlap rows.</summary>
        private void AfterParse(bool parsed)
        {
            _process = _active && parsed;

            // memmove of the overlap rows (libxaac ixheaacd_sbr_dec)
            var keep = _opDelay + HfAdjOffset;
            for (var i = 0; i < keep; i++)
            {
                Array.Copy(QRe[_slots + i], QRe[i], 64); Array.Copy(QIm[_slots + i], QIm[i], 64);
                Array.Copy(ORe[_slots + i], ORe[i], 64); Array.Copy(OIm[_slots + i], OIm[i], 64);
            }
        }

        /// <summary>Number of QMF analysis bands (16 for 4:1, 32 for 2:1) and number of slots per access unit.</summary>
        public int AnalysisBands => _m;
        public int SlotsPerFrame => _slots;
        internal int AnalysisRow(int slot) => _opDelay + HfAdjOffset + slot;

        /// <summary>Complex QMF analysis of the core output into the rows of the new frame.</summary>
        public void Analyze(float[] corePcm)
        {
            if (corePcm.Length < _coreLen) throw new ArgumentException("corePcm must hold " + _coreLen + " samples");
            var ar = new float[_m]; var ai = new float[_m];
            for (var s = 0; s < _slots; s++)
            {
                _ana.Process(corePcm, s * _m, ar, ai);
                var row = _opDelay + HfAdjOffset + s;
                Array.Copy(ar, QRe[row], _m); Array.Copy(ai, QIm[row], _m);
                // the columns above the analysis bands carry no low-band data
                Array.Clear(QRe[row], _m, 64 - _m); Array.Clear(QIm[row], _m, 64 - _m);
            }
        }

        /// <summary>Replaces the analysis rows of the new frame (used with MPS212 parametric stereo).</summary>
        public void SetLowBand(float[][] re, float[][] im)
        {
            for (var s = 0; s < _slots; s++)
            {
                var row = _opDelay + HfAdjOffset + s;
                Array.Clear(QRe[row], 0, 64); Array.Clear(QIm[row], 0, 64);
                Array.Copy(re[s], QRe[row], _m); Array.Copy(im[s], QIm[row], _m);
            }
        }

        /// <summary>HF generation and envelope adjustment only; the full 64-band QMF spectrum of every slot is returned (for MPS212, which works on it).</summary>
        public void EndSpectrum(out float[][] re, out float[][] im)
        {
            RunHf();
            Gather(_process, out re, out im);
            FinishFrame();
        }

        private void RunHf()
        {
            if (_process)
            {
                GenerateHf();
                if (DebugHf != null) for (var i = 0; i < Rows; i++) { Array.Copy(ORe[i], DebugHf[0][i], 64); Array.Copy(OIm[i], DebugHf[1][i], 64); }
                AdjustEnvelope();
                LastFrameSbr = true;
            }
            else
            {
                for (var i = 0; i < _slots; i++) { Array.Clear(ORe[i], 0, 64); Array.Clear(OIm[i], 0, 64); }
            }
        }

        private void FinishFrame()
        {
            _fr.ResetFlag = false;
            if (_process) _fb.QmfSbPrev = _fb.SubBandStart;
        }

        /// <summary>HF generation, envelope adjustment and synthesis.</summary>
        public float[] End()
        {
            RunHf();
            Gather(_process, out var re, out var im);
            var output = new float[_slots * 64];
            for (var i = 0; i < _slots; i++) _syn.Process(re[i], im[i], output, i * 64);
            FinishFrame();
            return output;
        }

        /// <summary>Slots of the merged low band + adjusted high band, as fed to the synthesis filter bank.</summary>
        private void Gather(bool process, out float[][] re, out float[][] im)
        {
            re = new float[_slots][]; im = new float[_slots][];
            var stopBorder = 0; var xoverBand = _m;
            if (process) { stopBorder = _rate * _fr.Border[0]; xoverBand = _fb.QmfSbPrev; }
            for (var i = 0; i < _slots; i++)
            {
                if (process && i == stopBorder) xoverBand = _fb.SubBandStart;
                var qr = QRe[HfAdjOffset + i]; var qi = QIm[HfAdjOffset + i]; var hr = ORe[HfAdjOffset + i]; var hi = OIm[HfAdjOffset + i];
                re[i] = new float[64]; im[i] = new float[64];
                int k; for (k = 0; k < xoverBand; k++) { re[i][k] = qr[k]; im[i][k] = qi[k]; }
                for (; k < 64; k++) { re[i][k] = hr[k]; im[i][k] = hi[k]; }
            }
        }

        /// <summary>Regroups the low band and the adjusted high band (ixheaacd_esbr_synthesis_regrp) and runs the 64-band synthesis.</summary>
        private void Synthesize(float[] output, bool process)
        {
            var stopBorder = 0; var xoverBand = _m;
            if (process)
            {
                stopBorder = _rate * _fr.Border[0];
                xoverBand = _fb.QmfSbPrev;
            }
            for (var i = 0; i < _slots; i++)
            {
                if (process && i == stopBorder) xoverBand = _fb.SubBandStart;
                var qr = QRe[HfAdjOffset + i]; var qi = QIm[HfAdjOffset + i];
                var hr = ORe[HfAdjOffset + i]; var hi = OIm[HfAdjOffset + i];
                int k;
                for (k = 0; k < xoverBand; k++) { _synRe[k] = qr[k]; _synIm[k] = qi[k]; }
                for (; k < 64; k++) { _synRe[k] = hr[k]; _synIm[k] = hi[k]; }
                _syn.Process(_synRe, _synIm, output, i * 64);
            }
        }
    }
}
