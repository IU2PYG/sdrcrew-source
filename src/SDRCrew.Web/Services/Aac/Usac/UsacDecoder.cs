using System;
using SDRCrew.Web.Services.Drm;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>
    /// xHE-AAC (USAC) decoder for DRM: core (FD / LPD) followed by eSBR. One call per access unit; mono for now.
    /// The output is 16-bit PCM scaled floats at the SDC sampling rate (e.g. 4096 samples per access unit at 38.4 kHz with 4:1 SBR).
    /// </summary>
    internal sealed class UsacDecoder
    {
        private readonly UsacCoreDecoder _core; private readonly UsacSbrDecoder? _sbr, _sbr2; private readonly bool _pair; private readonly UsacQmfSynthesis? _synL, _synR; private readonly UsacMps212? _mps; private readonly int _frame;
        public int OutputRateHz { get; }
        public int SamplesPerAccessUnit { get; }
        /// <summary>1 (mono) or 2 (MPS212 parametric stereo: the output of <see cref="DecodeAccessUnit"/> is then interleaved L,R).</summary>
        public int Channels { get; } = 1;
        public string LastError { get; private set; } = "";
        public int Errors { get; private set; }

        /// <param name="extElementsBefore">Extension elements that precede the core element in every access unit (none in DRM; streams of the Ittiam encoder start with the audio pre-roll element).</param>
        public UsacDecoder(DrmXheaacConfig cfg, int outputRateHz, int extElementsBefore = 0)
        {
            OutputRateHz = outputRateHz;
            _core = extElementsBefore == 0 ? new UsacCoreDecoder(cfg, outputRateHz)
                : new UsacCoreDecoder(cfg.CoreSbrFrameLengthIndex == 2 ? 768 : 1024, cfg.SbrRatioNum switch { 2 => outputRateHz / 2, 4 => outputRateHz / 4, 8 => outputRateHz * 3 / 8, _ => outputRateHz }, cfg.NoiseFilling, cfg.ExtElements, cfg.Stereo && cfg.StereoConfigIndex != 1, extElementsBefore); _frame = cfg.OutputFrameLength;
            if (cfg.SbrRatioIndex > 0) { _sbr = new UsacSbrDecoder(cfg, outputRateHz); SamplesPerAccessUnit = _sbr.OutputLength; }
            if (cfg.Stereo && cfg.StereoConfigIndex == 1)
            {
                if (_sbr == null) throw new NotSupportedException("MPS212 without SBR");
                _synL = new UsacQmfSynthesis(); _synR = new UsacQmfSynthesis(); _mps = new UsacMps212(cfg, _sbr.SlotsPerFrame, 64, 6); Channels = 2;
            }
            else if (cfg.Stereo && cfg.StereoConfigIndex == 0)
            {
                _pair = true; Channels = 2;
                if (_sbr != null) _sbr2 = new UsacSbrDecoder(cfg, outputRateHz); else SamplesPerAccessUnit = _frame;
            }
            else SamplesPerAccessUnit = _frame;
        }

        public void Reset() { _core.Reset(); _sbr?.Reset(); _sbr2?.Reset(); _synL?.Reset(); _synR?.Reset(); }

        /// <summary>Decodes one access unit; on a damaged unit the decoder restarts cold and silence is returned for it.</summary>
        public float[] DecodeAccessUnit(byte[] au)
        {
            try
            {
                if (_pair) return DecodePair(au);
                var core = _core.DecodeAccessUnit(au, out var sbrBit);
                for (var i = 0; i < core.Length; i++) core[i] *= 32768f;
                if (_sbr == null) return core;
                if (_mps != null) return DecodeStereo(au, sbrBit, core);
                var o = _sbr.Process(au, sbrBit, core);
                if (!string.IsNullOrEmpty(_sbr.LastError)) LastError = _sbr.LastError;
                return o;
            }
            catch (Exception e) when (e is AacException || e is NotSupportedException || e is IndexOutOfRangeException || e is ArgumentException || e is InvalidOperationException)
            {
                LastError = e.Message; Errors++; Reset();
                return new float[SamplesPerAccessUnit * Channels];
            }
        }

        /// <summary>Channel pair element: two discrete core channels, each with its own eSBR (envelopes possibly coupled). Output interleaved L,R.</summary>
        private float[] DecodePair(byte[] au)
        {
            var pcm = _core.DecodeAccessUnitPair(au, out var sbrBit);
            for (var c = 0; c < 2; c++) for (var i = 0; i < pcm[c].Length; i++) pcm[c][i] *= 32768f;
            float[] l, r;
            if (_sbr == null) { l = pcm[0]; r = pcm[1]; }
            else
            {
                UsacSbrDecoder.BeginPair(_sbr, _sbr2!, au, sbrBit);
                _sbr.Analyze(pcm[0]); _sbr2!.Analyze(pcm[1]);
                l = _sbr.End(); r = _sbr2.End();
                if (!string.IsNullOrEmpty(_sbr.LastError)) LastError = _sbr.LastError;
            }
            var o = new float[l.Length * 2];
            for (var i = 0; i < l.Length; i++) { o[2 * i] = l[i]; o[2 * i + 1] = r[i]; }
            return o;
        }

        /// <summary>MPS212 path: SBR on the core channel (full 64-band QMF spectrum), parametric upmix in the QMF domain, then one synthesis filter bank per channel.</summary>
        private float[] DecodeStereo(byte[] au, int sbrBit, float[] core)
        {
            var sbr = _sbr!; var mps = _mps!; var n = sbr.SlotsPerFrame;
            sbr.Begin(au, sbrBit); sbr.Analyze(core); sbr.EndSpectrum(out var inRe, out var inIm);
            var indep = au.Length > 0 && (au[0] & 0x80) != 0;
            if (sbr.SbrEndBit < 0 || !mps.Parse(au, sbr.SbrEndBit, indep)) { mps.Invalidate(); StereoErrors++; }
            var lRe = new float[n][]; var lIm = new float[n][]; var rRe = new float[n][]; var rIm = new float[n][];
            for (var s = 0; s < n; s++) { lRe[s] = new float[64]; lIm[s] = new float[64]; rRe[s] = new float[64]; rIm[s] = new float[64]; }
            mps.Process(inRe, inIm, lRe, lIm, rRe, rIm);
            var l = new float[n * 64]; var r = new float[n * 64]; var o = new float[n * 128];
            for (var s = 0; s < n; s++) { _synL!.Process(lRe[s], lIm[s], l, s * 64); _synR!.Process(rRe[s], rIm[s], r, s * 64); }
            for (var i = 0; i < l.Length; i++) { o[2 * i] = l[i]; o[2 * i + 1] = r[i]; }
            if (!string.IsNullOrEmpty(sbr.LastError)) LastError = sbr.LastError;
            return o;
        }

        /// <summary>Access units whose MPS212 data could not be parsed (they are played as mono).</summary>
        public int StereoErrors { get; private set; }
        /// <summary>Last parsed MPS212 data end position, for diagnostics.</summary>
        internal int MpsEndBit => _mps?.LastEndBit ?? -1;

        /// <summary>Converts decoder output to 16-bit samples.</summary>
        public static void ToPcm16(float[] x, short[] dst, int offset = 0) { for (var i = 0; i < x.Length; i++) dst[offset + i] = (short)Math.Clamp((int)Math.Round(x[i]), short.MinValue, short.MaxValue); }
    }
}
