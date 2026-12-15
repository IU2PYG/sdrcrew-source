using System;

namespace SDRCrew.Web.Services.Aac
{
    /// <summary>
    /// SBR / parametric stereo of a DRM AAC frame (ES 201 980 5.4.2, 5.4.3): the SBR data sits at the end of the audio frame with the bit order reversed (the first SBR bit is the last
    /// bit of the frame), starts with an 8-bit CRC and then holds <c>sbr_extension_data()</c> without the MPEG-4 extension type and CRC and without alignment bits. The SBR tool itself
    /// is the one of <see cref="AacSbrDecoder"/> (<see cref="SBR"/>) with the DRM syntax switches of FAAD2 (libfaad/sbr_syntax.c, Copyright (c) 2003-2005 M. Bakker, Nero AG, GPL-2.0-or-later).
    /// </summary>
    internal sealed class DrmAacSbr
    {
        private readonly SBR _sbr; private readonly bool _stereo, _ps;
        private static readonly byte[] Rev = BuildRev();
        public bool LastFailed { get; private set; }
        /// <summary>The last SBR data carried a header (the decoder can start from this frame).</summary>
        public bool LastHadHeader => _sbr.bs_header_flag;

        public DrmAacSbr(int aacRate, bool stereo, bool ps)
        {
            _stereo = stereo; _ps = ps;
            var idx = Array.IndexOf(AacConfig.SampleRates, aacRate * 2); if (idx < 0) throw new ArgumentException("unsupported SBR sampling rate");
            _sbr = new SBR(true, stereo, new SampleFrequency(idx), false) { isDRM = true };
        }

        private static byte[] BuildRev()
        {
            var t = new byte[256]; for (var i = 0; i < 256; i++) { var r = 0; for (var k = 0; k < 8; k++) if ((i >> k & 1) != 0) r |= 0x80 >> k; t[i] = (byte)r; }
            return t;
        }

        /// <summary>Reads the SBR data from the end of <paramref name="frame"/>; <paramref name="aacEndBit"/> is where the AAC spectral data ended.</summary>
        public void Parse(byte[] frame, int aacEndBit)
        {
            LastFailed = false; var n = frame.Length; var count = (n * 8 - aacEndBit + 7) / 8;
            if (count < 2 || count > n) { Fail(); return; }
            var rev = new byte[count]; for (var i = 0; i < count; i++) rev[i] = Rev[frame[n - 1 - i]];
            var ret = 0; var br = new AacBitReader(rev, 1, count - 1);
            try
            {
                ret = _sbr.decode(new SbrBits(br), count);
                // CRC over everything sbr_extension_data() consumed (the 8 CRC bits come first)
                if (ret == 0 && !DrmAacDecoder.CheckCrc(rev, 1, br.Pos - 8, (byte)rev[0])) ret = 28;
            }
            catch (Exception e) when (e is AacException or IndexOutOfRangeException or ArgumentException or InvalidOperationException or NullReferenceException) { ret = 1; }
            _sbr.ret = ret;
            if (ret != 0) { _sbr.header_count = 0; LastFailed = true; }          // corrupted SBR data: off until the next header
        }

        private void Fail() { _sbr.ret = 1; _sbr.header_count = 0; LastFailed = true; }

        /// <summary>Upsamples the core output to the SBR output rate and adds the high band (mono, stereo or parametric stereo).</summary>
        public float[][] Process(float[][] core, AacDecoder.Ics ics)
        {
            try { return ProcessCore(core); }
            catch (Exception e) when (e is AacException or IndexOutOfRangeException or ArgumentException or InvalidOperationException or NullReferenceException)
            {
                // corrupted SBR parameters that parsed but cannot be applied: start the SBR tool over and deliver the core signal without a high band
                LastFailed = true; _sbr.sbrReset(); var n = core[0].Length; var o = new float[core.Length][];
                for (var c = 0; c < core.Length; c++) { o[c] = new float[2 * n]; for (var i = 0; i < n; i++) o[c][2 * i] = core[c][i] * 2; }          // zero-stuffing upsampler (no filter: only reached on corrupted data)
                return _stereo || !_ps ? o : new[] { o[0], (float[])o[0].Clone() };
            }
        }

        private float[][] ProcessCore(float[][] core)
        {
            var n = core[0].Length;
            if (_stereo)
            {
                var l = new float[2 * n]; var r = new float[2 * n]; Array.Copy(core[0], l, n); Array.Copy(core[1], r, n);
                _sbr.process(l, r, false); return new[] { l, r };
            }
            var m = new float[2 * n]; Array.Copy(core[0], m, n);
            if (_ps && _sbr.isPSUsed())
            {
                var r = new float[2 * n]; _sbr.processPS(m, r, false); return new[] { m, r };
            }
            _sbr.process(m, false);
            return _ps ? new[] { m, (float[])m.Clone() } : new[] { m };           // PS announced but not (yet) received: both channels carry the mono signal
        }

        /// <summary>Output for a frame whose AAC part was lost: the (silent) core is upsampled without high band.</summary>
        public float[][]? Conceal(float[][] core)
        {
            // like faad2 after a lost frame: the SBR state is reset and SBR stays off until the next SBR header
            _sbr.ret = 1; LastFailed = true; var o = Process(core, null!); _sbr.sbrReset(); return o;
        }
    }
}
