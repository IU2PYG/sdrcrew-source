using System;

namespace SDRCrew.Web.Services.Aac
{
    /// <summary>
    /// Spectral band replication and parametric stereo (HE-AAC v1/v2) for one single channel or channel pair element. The algorithm is the JAAD (public domain) port of the
    /// reference SBR / PS decoder, converted to C#; this class feeds it the payload of the fill element and the core decoder's PCM and returns the full band output.
    /// </summary>
    public sealed class AacSbrDecoder
    {
        /// <summary>The SBR extension payload of one frame: the bits starting at the extension type nibble, and its size in bytes.</summary>
        public sealed class PendingPayload { public bool Crc; public byte[] Data = Array.Empty<byte>(); public int Count; }

        private readonly AacConfig _cfg; private SBR? _sbr; private bool _stereoElement, _psSeen;
        public string PsInfo => _sbr?.ps?.Describe() ?? "";
        public bool PsUsed => _sbr != null && _sbr.isPSUsed();
        public AacSbrDecoder(AacConfig cfg) { _cfg = cfg; }

        public float[][] Process(float[][] core, PendingPayload? payload, int elementChannels)
        {
            if (core.Length != elementChannels) throw new AacException("SBR with several elements is not supported");
            var n = core[0].Length; var stereo = elementChannels == 2;
            if (_sbr == null || _stereoElement != stereo)
            {
                _stereoElement = stereo;
                _sbr = new SBR(_cfg.Frame960, stereo, new SampleFrequency(OutRateIndex()), false);
            }
            if (payload != null)
            {
                var br = new AacBitReader(payload.Data, 0, payload.Data.Length);
                _sbr.ret = _sbr.decode(new SbrBits(br), payload.Count);
            }
            if (stereo)
            {
                var l = new float[2 * n]; var r = new float[2 * n]; Array.Copy(core[0], l, n); Array.Copy(core[1], r, n);
                _sbr.process(l, r, false); return new[] { l, r };
            }
            var m = new float[2 * n]; Array.Copy(core[0], m, n);
            if (_sbr.isPSUsed())
            {
                _psSeen = true;
                var r = new float[2 * n]; _sbr.processPS(m, r, false); return new[] { m, r };
            }
            _sbr.process(m, false);
            // a parametric stereo stream whose PS header has not arrived yet (or was lost): keep the output stereo by repeating the mono signal
            if (_cfg.Ps || _psSeen) return new[] { m, (float[])m.Clone() };
            return new[] { m };
        }

        // the SBR tables are indexed by the output sampling frequency (twice the core rate)
        private int OutRateIndex() { var f = _cfg.CoreRate * 2; for (var i = 0; i < AacConfig.SampleRates.Length; i++) if (AacConfig.SampleRates[i] == f) return i; return 3; }
    }
}
