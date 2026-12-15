using System;

namespace SDRCrew.Web.Services.Aac
{
    /// <summary>LATM/LOAS (ISO/IEC 14496-3 §1.7.3): extracts the configuration and the raw access unit from one AudioSyncStream with a single audio stream (what DAB+ uses).</summary>
    public static class AacLatm
    {
        /// <summary>Parses one LOAS frame (0x2B7 sync). Returns false when the frame is not a supported single-stream LATM element.</summary>
        public static bool TryParse(byte[] f, out AacConfig? cfg, out byte[] au)
        {
            cfg = null; au = Array.Empty<byte>();
            if (f.Length < 6 || f[0] != 0x56 || (f[1] & 0xE0) != 0xE0) return false;
            var muxLen = ((f[1] & 0x1F) << 8) | f[2]; if (3 + muxLen > f.Length) return false;
            var br = new AacBitReader(f, 3, muxLen);
            if (br.ReadBool()) return false;                 // useSameStreamMux: the config was in an earlier frame (not produced by DAB+)
            if (br.ReadBit() != 0) return false;             // audioMuxVersion 1 not supported
            if (!br.ReadBool()) return false;                // allStreamsSameTimeFraming
            if (br.Read(6) != 0 || br.Read(4) != 0 || br.Read(3) != 0) return false; // one sub frame, one program, one layer
            cfg = AacConfig.FromBitReader(br);
            if (br.Read(3) != 0) return false;               // frameLengthType 0: variable length, signalled below
            br.Read(8);                                      // latmBufferFullness
            if (br.ReadBool()) return false;                 // otherDataPresent
            if (br.ReadBool()) br.Read(8);                   // crcCheck
            var len = 0; int b; do { b = br.Read(8); len += b; } while (b == 255);
            // the payload follows the length field bit for bit (it is generally not byte aligned): copy it out aligned
            if (br.BitsLeft < len * 8) return false;
            au = new byte[len]; for (var i = 0; i < len; i++) au[i] = (byte)br.Read(8);
            return true;
        }
    }
}
