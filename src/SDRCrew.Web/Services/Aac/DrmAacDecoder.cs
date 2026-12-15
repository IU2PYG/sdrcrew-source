using System;

namespace SDRCrew.Web.Services.Aac
{
    /// <summary>
    /// Decoder for the classic DRM audio coding (ETSI ES 201 980 clause 5.4): MPEG-4 ER AAC-LC with the 960 transform, the Huffman codeword reordering (HCR) and the virtual
    /// codebooks (VCB11), mono (mono1..mono3) or interleaved stereo (stereo1..stereo7), optionally with SBR (data at the end of the frame, bits reversed) and parametric stereo.
    /// One call decodes one audio frame of an AAC audio super frame together with the 8-bit CRC that was sent for it (<see cref="Drm.DrmAacSuperframe"/> delivers both).
    /// <para>
    /// The frame syntax and the order of the reading steps follow <c>DRM_aac_scalable_main_element()</c> of FAAD2 (libfaad/syntax.c, Copyright (c) 2003-2005 M. Bakker, Nero AG,
    /// GPL-2.0-or-later); the spectral reconstruction (inverse quantisation, M/S, TNS, IMDCT with window switching) is the one of <see cref="AacDecoder"/>.
    /// </para>
    /// </summary>
    public sealed class DrmAacDecoder
    {
        private readonly AacDecoder _core; private readonly int _rateIndex; private readonly bool _stereo, _sbr, _ps; private readonly int _n;
        private int _lastShape;
        private DrmAacSbr? _sbrDec;

        /// <summary>Sampling rate of the PCM returned by <see cref="DecodeFrame"/> (twice the AAC rate with SBR).</summary>
        public int OutputRate { get; }
        /// <summary>1 for a mono service, 2 for stereo and parametric stereo (the PCM is then interleaved L R).</summary>
        public int OutputChannels { get; }
        /// <summary>PCM samples per channel of every returned frame (960, or 1920 with SBR).</summary>
        public int FrameSamples { get; }
        /// <summary>Statistics: frames handed to <see cref="DecodeFrame"/>, frames that passed the CRC and used TNS, and those with eight short windows.</summary>
        public int FramesDecoded { get; private set; }
        public int TnsFrames { get; private set; }
        public int ShortFrames { get; private set; }
        /// <summary>Frames whose SBR data failed its CRC or could not be parsed (decoded without the high band).</summary>
        public int SbrFailures { get; private set; }
        public int CrcErrors { get; private set; }
        public int SyntaxErrors { get; private set; }
        /// <summary>The SBR CRC failed or the SBR data could not be parsed in the last frame (the frame was then decoded without SBR).</summary>
        public bool LastSbrFailed { get; private set; }
        /// <summary>The SBR data of the last frame carried an SBR header.</summary>
        public bool LastSbrHeader => _sbrDec?.LastHadHeader ?? false;
        /// <summary>Bit positions of the last parsed frame (used by the tests): end of the header, end of the side info of the first channel, end of the TNS data (= end of the CRC range), end of the spectral data, number of ms_used flags.</summary>
        internal int[] Marks { get; } = new int[5];
        /// <summary>Why the last frame was rejected (empty when it was decoded).</summary>
        public string LastError { get; private set; } = "";

        /// <param name="aacSampleRateHz">Sampling rate of the AAC core: 12000 or 24000 (robustness modes A-D; 24000 for stereo), 48000 in mode E.</param>
        /// <param name="stereo">Audio mode "stereo": the frame holds a channel pair.</param>
        /// <param name="sbr">The SDC says SBR is used.</param>
        /// <param name="ps">Audio mode "parametric stereo": a mono core with SBR and PS data, stereo output.</param>
        public DrmAacDecoder(int aacSampleRateHz, bool stereo, bool sbr, bool ps)
        {
            _rateIndex = Array.IndexOf(AacConfig.SampleRates, aacSampleRateHz);
            if (_rateIndex < 0 || _rateIndex > 11) throw new ArgumentException("unsupported AAC sampling rate", nameof(aacSampleRateHz));
            if (ps && stereo) throw new ArgumentException("parametric stereo needs a mono core");
            _stereo = stereo; _ps = ps; _sbr = sbr || ps;
            _core = new AacDecoder(new AacConfig { SampleRateIndex = _rateIndex, ChannelConfig = stereo ? 2 : 1, Frame960 = true });
            _n = _core.FrameLength;
            OutputChannels = stereo || ps ? 2 : 1; OutputRate = _sbr ? aacSampleRateHz * 2 : aacSampleRateHz; FrameSamples = _sbr ? 2 * _n : _n;
            if (_sbr) _sbrDec = new DrmAacSbr(aacSampleRateHz, stereo, ps);
        }

        /// <summary>
        /// Decodes one audio frame. <paramref name="frame"/> is the frame as cut from the super frame (without the CRC byte), <paramref name="crc"/> the CRC byte sent for it.
        /// Returns <see cref="FrameSamples"/> x <see cref="OutputChannels"/> samples (interleaved, 16-bit scale as floats). A frame that fails the CRC or cannot be parsed gets
        /// <paramref name="crcOk"/> = false and is concealed the way faad2 treats a lost frame, but with audible output: the tail of the previous frame (the overlap of the filterbank,
        /// run on a zero spectrum) is played out, the overlap and, with SBR, the SBR state are reset, and SBR stays off until the next frame that carries an SBR header.
        /// SBR data that fails its own CRC only switches SBR off for that frame (<see cref="LastSbrFailed"/>); the frame is still returned and <paramref name="crcOk"/> stays true.
        /// </summary>
        public float[] DecodeFrame(byte[] frame, byte crc, out bool crcOk)
        {
            LastError = ""; LastSbrFailed = false; crcOk = true; FramesDecoded++;
            try
            {
                var pcm = Decode(frame, crc, out crcOk);
                if (!crcOk) { CrcErrors++; LastError = "CRC"; return Conceal(); }
                return pcm;
            }
            // a corrupted frame that still passes the CRC (it only covers the side information) can send the spectral or SBR code into a range it does not expect: never let that escape
            catch (Exception e) when (e is AacException or IndexOutOfRangeException or ArgumentException or InvalidOperationException or NullReferenceException or OverflowException)
            { SyntaxErrors++; crcOk = false; LastError = e.Message; return Conceal(); }
        }

        private float[] Conceal()
        {
            _core.BeginFrame(); var chans = new float[_stereo ? 2 : 1][];
            for (var c = 0; c < chans.Length; c++) chans[c] = _core.Reconstruct(new AacDecoder.Ics { Sequence = 0, Shape = _lastShape, Spec = new float[_n], Q = new int[_n] });
            return Output(chans, _sbrDec?.Conceal(chans));
        }

        private float[] Output(float[][] core, float[][]? sbrOut)
        {
            var o = sbrOut ?? core; var n = o[0].Length;
            if (OutputChannels == 1) return (float[])o[0].Clone();
            var r = new float[2 * n]; var left = o[0]; var right = o.Length > 1 ? o[1] : o[0];
            for (var i = 0; i < n; i++) { r[2 * i] = left[i]; r[2 * i + 1] = right[i]; }
            return r;
        }

        // ----------------------------------------------------------------- the frame

        private sealed class Ch { public AacDecoder.Ics Ics = new(); public int HcrLen, HcrLongest; }

        private float[] Decode(byte[] frame, byte crc, out bool crcOk)
        {
            var br = new AacBitReader(frame, 0, frame.Length);
            var a = new Ch(); var b = _stereo ? new Ch() : null; bool[]? ms = null; var msMask = 0;
            // header: one window sequence / shape / grouping for both channels (aac_scalable_main_header)
            if (br.ReadBit() != 0) throw new AacException("reserved bit set");
            var ia = a.Ics; ia.Sequence = br.Read(2); ia.Shape = br.Read(1);
            ia.NumGroups = 1; Array.Clear(ia.GroupLen); ia.GroupLen[0] = 1;
            if (ia.Sequence == 2)
            {
                ia.MaxSfb = br.Read(4);
                for (var i = 0; i < 7; i++) { if (br.ReadBool()) ia.GroupLen[ia.NumGroups - 1]++; else { ia.NumGroups++; ia.GroupLen[ia.NumGroups - 1] = 1; } }
            }
            else ia.MaxSfb = br.Read(6);
            _core.SetWindowGeometry(ia);
            Marks[0] = br.Pos; Marks[4] = ia.NumGroups * ia.MaxSfb;
            if (b != null)
            {
                msMask = br.Read(2); if (msMask == 3) throw new AacException("reserved ms_mask_present");
                ms = new bool[ia.NumGroups * ia.MaxSfb];
                if (msMask == 1) for (var i = 0; i < ms.Length; i++) ms[i] = br.ReadBool(); else if (msMask == 2) Array.Fill(ms, true);
                var ib = b.Ics; ib.Sequence = ia.Sequence; ib.Shape = ia.Shape; ib.MaxSfb = ia.MaxSfb; ib.NumWindows = ia.NumWindows; ib.NumGroups = ia.NumGroups; ib.Swb = ia.Swb; ib.NumSwb = ia.NumSwb; Array.Copy(ia.GroupLen, ib.GroupLen, 8);
            }
            // mono1 / stereo2, stereo3: tns flag, (no) LTP flag, section data, scale factors, HCR lengths
            ia.TnsPresent = br.ReadBool(); if (br.ReadBool()) throw new AacException("LTP is not allowed in DRM");
            SideInfo(br, a); Marks[1] = br.Pos;
            if (b != null) { b.Ics.TnsPresent = br.ReadBool(); br.ReadBool(); SideInfo(br, b); }
            // mono2 / stereo4, stereo5: TNS
            if (ia.TnsPresent) _core.ReadTns(br, ia);
            if (b != null && b.Ics.TnsPresent) _core.ReadTns(br, b.Ics);
            // the CRC covers everything up to here (mono1 + mono2, or stereo1 .. stereo5)
            Marks[2] = br.Pos;
            crcOk = CheckCrc(frame, 0, br.Pos, crc);
            if (!crcOk) return Array.Empty<float>();
            if (ia.TnsPresent || (b != null && b.Ics.TnsPresent)) TnsFrames++; if (ia.Short) ShortFrames++;
            // mono3 / stereo6, stereo7: the reordered spectral data
            var wl = ia.Short ? _core.ShortLength : _n;
            DrmAacHcr.Decode(br, ia, a.HcrLen, a.HcrLongest, ia.Q, wl);
            if (b != null) DrmAacHcr.Decode(br, b.Ics, b.HcrLen, b.HcrLongest, b.Ics.Q, wl);
            var spectralEnd = br.Pos; Marks[3] = spectralEnd;

            float[][]? sbrOut = null;
            if (_sbrDec != null) _sbrDec.Parse(frame, spectralEnd);

            _core.BeginFrame(); _lastShape = ia.Shape;
            _core.Dequantize(ia); if (b != null) _core.Dequantize(b.Ics);
            if (b != null) _core.Stereo(ia, b.Ics, ms, msMask != 0);
            var chans = b != null ? new[] { _core.Reconstruct(ia), _core.Reconstruct(b.Ics) } : new[] { _core.Reconstruct(ia) };
            if (_sbrDec != null) { sbrOut = _sbrDec.Process(chans, ia); LastSbrFailed = _sbrDec.LastFailed; if (LastSbrFailed) SbrFailures++; }
            return Output(chans, sbrOut);
        }

        private void SideInfo(AacBitReader br, Ch c)
        {
            var ics = c.Ics; ics.GlobalGain = br.Read(8);
            // section data: 5-bit codebook (VCB11), single band sections for codebook 11 and the virtual codebooks 16..31
            var bits = ics.Short ? 3 : 5; var esc = (1 << bits) - 1; var idx = 0; var sectLim = ics.Short ? 8 * 15 : 51;
            Array.Clear(ics.Cb); Array.Clear(ics.SectEnd);
            for (var g = 0; g < ics.NumGroups; g++)
            {
                var k = 0; var sections = 0;
                while (k < ics.MaxSfb)
                {
                    if (++sections > sectLim) throw new AacException("too many sections");
                    var cb = br.Read(5); if (cb == 12) throw new AacException("reserved codebook"); if (cb == 13) throw new AacException("PNS is not allowed in DRM");
                    var len = 0; int incr;
                    if (cb == 11 || (cb >= 16 && cb <= 31)) incr = 1; else incr = br.Read(bits);
                    while (incr == esc) { len += incr; if (len > sectLim) throw new AacException("section too long"); incr = br.Read(bits); }
                    len += incr; var end = k + len;
                    if (end > ics.MaxSfb) throw new AacException("section too long");
                    for (; k < end; k++) { ics.Cb[idx] = cb; ics.SectEnd[idx++] = end; }
                }
            }
            _core.ReadScaleFactors(br, ics);
            c.HcrLen = br.Read(14); c.HcrLongest = br.Read(6);
            var maxLen = _stereo ? 6144 : 12288; if (c.HcrLen > maxLen) c.HcrLen = maxLen; if (c.HcrLongest > 49) c.HcrLongest = 49;
            ics.Q = new int[_n]; ics.Spec = new float[_n];
        }

        // ----------------------------------------------------------------- CRC (G8 = x^8 + x^4 + x^3 + x^2 + 1, register preset to ones, result inverted: annex D)

        private static readonly byte[] CrcTable = BuildCrcTable();
        private static byte[] BuildCrcTable()
        {
            var t = new byte[256];
            for (var i = 0; i < 256; i++) { var c = i; for (var k = 0; k < 8; k++) c = (c & 0x80) != 0 ? (c << 1) ^ 0x11D : c << 1; t[i] = (byte)c; }
            return t;
        }

        /// <summary>CRC-8 over <paramref name="nBits"/> bits of <paramref name="buf"/> starting at byte <paramref name="start"/>, compared with the transmitted (inverted) byte.</summary>
        internal static bool CheckCrc(byte[] buf, int start, int nBits, byte sent)
        {
            if (nBits < 0 || start + (nBits >> 3) + ((nBits & 7) != 0 ? 1 : 0) > buf.Length) return false;
            return ComputeCrc(buf, start, nBits) == sent;
        }

        /// <summary>The CRC byte to transmit for <paramref name="nBits"/> bits of <paramref name="buf"/> starting at byte <paramref name="start"/>.</summary>
        internal static byte ComputeCrc(byte[] buf, int start, int nBits)
        {
            var r = 0xFF; var bytes = nBits >> 3;
            for (var i = 0; i < bytes; i++) r = CrcTable[(r ^ buf[start + i]) & 0xFF];
            for (var i = 0; i < (nBits & 7); i++) { var bit = buf[start + bytes] >> (7 - i) & 1; r = ((r << 1) ^ (((bit ^ (r >> 7)) & 1) * 0x11D)) & 0xFF; }
            return (byte)~r;
        }
    }
}
