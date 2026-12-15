using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>The xHE-AAC static configuration of the SDC (ES 201 980 5.3.2, "xHEAACStaticConfig"), a reduced UsacConfig.</summary>
    internal sealed class DrmXheaacConfig
    {
        public int CoreSbrFrameLengthIndex;         // as in ISO/IEC 23003-3: 1 = 1024 no SBR, 2 = 768 8:3, 3 = 1024 2:1, 4 = 1024 4:1
        public bool Stereo, NoiseFilling, HarmonicSbr, InterTes, Pvc;
        public int StartFreq, StopFreq, FreqScale, AlterScale, NoiseBands, LimiterBands, LimiterGains, InterpolFreq, SmoothingMode;
        public bool HeaderExtra1, HeaderExtra2;
        public int StereoConfigIndex;                // 0 = none (two discrete channels), 1.. = MPS212 parametric stereo
        public int BsFreqRes, BsFixedGainDmx, BsTempShapeConfig, BsHighRateMode, BsPhaseCoding, BsOttBandsPhase; public bool OttBandsPhasePresent;
        public int BsResidualBands, BsPseudoLr;
        public int ExtElements;                     // number of USAC extension elements (fill)
        public int SbrRatioIndex => CoreSbrFrameLengthIndex switch { 2 => 2, 3 => 3, 4 => 1, _ => 0 };      // ISO: 0 none, 1 = 4:1, 2 = 8:3, 3 = 2:1
        public int OutputFrameLength => 1024;
        public int SbrRatioNum => CoreSbrFrameLengthIndex switch { 3 => 2, 4 => 4, 2 => 8, _ => 1 };

        private sealed class R
        {
            private readonly byte[] _b; public int Pos; public R(byte[] b) { _b = b; }
            public int Bits(int n) { var v = 0; for (var i = 0; i < n; i++) { var p = Pos++; var bit = p >> 3 < _b.Length ? _b[p >> 3] >> (7 - (p & 7)) & 1 : 0; v = v << 1 | bit; } return v; }
            public int Escaped(int n1, int n2, int n3) { var v = Bits(n1); if (v == (1 << n1) - 1) { var w = Bits(n2); v += w; if (w == (1 << n2) - 1) v += Bits(n3); } return v; }
        }

        public static DrmXheaacConfig? Parse(byte[] cfg, bool stereo)
        {
            var r = new R(cfg); var c = new DrmXheaacConfig { Stereo = stereo };
            c.CoreSbrFrameLengthIndex = r.Bits(2) + 1;
            c.NoiseFilling = r.Bits(1) == 1;
            if (c.SbrRatioIndex > 0)
            {
                c.HarmonicSbr = r.Bits(1) == 1; c.InterTes = r.Bits(1) == 1; c.Pvc = r.Bits(1) == 1;
                c.StartFreq = r.Bits(4); c.StopFreq = r.Bits(4); c.HeaderExtra1 = r.Bits(1) == 1; c.HeaderExtra2 = r.Bits(1) == 1;
                if (c.HeaderExtra1) { c.FreqScale = r.Bits(2); c.AlterScale = r.Bits(1); c.NoiseBands = r.Bits(2); }
                if (c.HeaderExtra2) { c.LimiterBands = r.Bits(2); c.LimiterGains = r.Bits(2); c.InterpolFreq = r.Bits(1); c.SmoothingMode = r.Bits(1); }
                if (stereo)
                {
                    c.StereoConfigIndex = r.Bits(2);
                    if (c.StereoConfigIndex > 0)
                    {
                        c.BsFreqRes = r.Bits(3); c.BsFixedGainDmx = r.Bits(3); c.BsTempShapeConfig = r.Bits(1) == 1 ? 3 : 0; c.BsHighRateMode = r.Bits(1); c.BsPhaseCoding = r.Bits(1);
                        c.OttBandsPhasePresent = r.Bits(1) == 1; if (c.OttBandsPhasePresent) c.BsOttBandsPhase = r.Bits(5);
                        if (c.StereoConfigIndex >= 2) { c.BsResidualBands = r.Bits(5); c.BsOttBandsPhase = Math.Max(c.BsOttBandsPhase, c.BsResidualBands); c.BsPseudoLr = r.Bits(1); }
                    }
                }
            }
            c.ExtElements = r.Escaped(2, 4, 8);
            for (var i = 0; i < c.ExtElements; i++)
            {
                var type = r.Escaped(4, 8, 16); var len = r.Escaped(4, 8, 16);
                if (r.Bits(1) == 1) r.Escaped(8, 16, 0);              // default length
                r.Bits(1);                                              // payload fragmentation
                if (type != 0) r.Pos += 8 * len;                        // configuration payload of an extension we do not know
            }
            return c;
        }

        private void WriteUsac(W w, int usacSamplingIndex)
        {
            w.Put(usacSamplingIndex, 5); w.Put(CoreSbrFrameLengthIndex, 3); w.Put(Stereo ? 2 : 1, 5);
            w.Escaped(ExtElements, 4, 8, 16);                            // numElements - 1 (the extension elements count as elements)
            w.Put(Stereo ? 1 : 0, 2);                                   // SCE or CPE
            w.Put(0, 1); w.Put(NoiseFilling ? 1 : 0, 1);                // tw_mdct, noiseFilling
            if (SbrRatioIndex > 0)
            {
                w.Put(HarmonicSbr ? 1 : 0, 1); w.Put(InterTes ? 1 : 0, 1); w.Put(Pvc ? 1 : 0, 1);
                w.Put(StartFreq, 4); w.Put(StopFreq, 4); w.Put(HeaderExtra1 ? 1 : 0, 1); w.Put(HeaderExtra2 ? 1 : 0, 1);
                if (HeaderExtra1) { w.Put(FreqScale, 2); w.Put(AlterScale, 1); w.Put(NoiseBands, 2); }
                if (HeaderExtra2) { w.Put(LimiterBands, 2); w.Put(LimiterGains, 2); w.Put(InterpolFreq, 1); w.Put(SmoothingMode, 1); }
                if (Stereo)
                {
                    w.Put(StereoConfigIndex, 2);
                    if (StereoConfigIndex > 0)
                    {
                        w.Put(BsFreqRes, 3); w.Put(BsFixedGainDmx, 3); w.Put(BsTempShapeConfig, 2); w.Put(0, 2); w.Put(BsHighRateMode, 1); w.Put(BsPhaseCoding, 1);
                        w.Put(OttBandsPhasePresent ? 1 : 0, 1); if (OttBandsPhasePresent) w.Put(BsOttBandsPhase, 5);
                        if (StereoConfigIndex >= 2) { w.Put(BsResidualBands, 5); w.Put(BsPseudoLr, 1); }
                    }
                }
            }
            for (var i = 0; i < ExtElements; i++) { w.Put(3, 2); w.Escaped(0, 4, 8, 16); w.Escaped(0, 4, 8, 16); w.Put(0, 1); w.Put(0, 1); }       // fill elements without payload
            w.Put(0, 1);                                                // usacConfigExtensionPresent
        }

        /// <summary>The same configuration as a standard UsacConfig() (ISO/IEC 23003-3 5.2); <paramref name="usacSamplingIndex"/> is the 5-bit index of the output rate.</summary>
        public byte[] ToUsacConfig(int usacSamplingIndex) { var w = new W(); WriteUsac(w, usacSamplingIndex); return w.ToBytes(); }

        /// <summary>AudioSpecificConfig with audio object type 42 around the UsacConfig (what an MP4 file or libxaac expects).</summary>
        public byte[] ToAudioSpecificConfig(int usacSamplingIndex, int outputRateHz)
        {
            var w = new W(); w.Put(31, 5); w.Put(42 - 32, 6); w.Put(15, 4); w.Put(outputRateHz, 24); w.Put(Stereo ? 2 : 1, 4);
            WriteUsac(w, usacSamplingIndex); return w.ToBytes();
        }

        /// <summary>Index of an output sampling rate in the USAC table (ISO/IEC 23003-3 table 67), or -1.</summary>
        public static int UsacRateIndex(int hz) { var t = new[] { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350, 0, 0, 57600, 51200, 40000, 38400, 34150, 28800, 25600, 20000, 19200, 17075, 14400, 12800, 9600 }; return Array.IndexOf(t, hz); }

        private sealed class W
        {
            private readonly List<int> _bits = new();
            public void Put(int v, int n) { for (var i = n - 1; i >= 0; i--) _bits.Add(v >> i & 1); }
            public void Escaped(int v, int n1, int n2, int n3) { var m1 = (1 << n1) - 1; if (v < m1) { Put(v, n1); return; } Put(m1, n1); v -= m1; var m2 = (1 << n2) - 1; if (v < m2) { Put(v, n2); return; } Put(m2, n2); v -= m2; Put(v, n3); }
            public byte[] ToBytes() { var b = new byte[(_bits.Count + 7) / 8]; for (var i = 0; i < _bits.Count; i++) if (_bits[i] != 0) b[i >> 3] |= (byte)(0x80 >> (i & 7)); return b; }
        }
    }
}
