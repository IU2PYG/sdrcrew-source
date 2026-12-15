using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>
    /// Audio super frame of DRM xHE-AAC (ETSI TS 102 820, 5.3): header (frame border count, bit reservoir level, CRC-8), payload with the USAC access units laid end to end
    /// (they continue from one super frame to the next), directory of frame borders at the end.
    /// </summary>
    internal sealed class DrmXheaacSuperframe
    {
        private readonly List<byte> _carry = new();         // bytes of an access unit that started in an earlier super frame
        public int LastBitReservoir { get; private set; }
        public string LastError = "";
        public byte[] LastText = Array.Empty<byte>();

        /// <summary>Forget the bytes carried over (after a lost super frame).</summary>
        public void Reset() { _carry.Clear(); _needSync = true; }
        private bool _needSync = true;

        /// <summary>Splits one super frame into the access units that end in it; null if the header or the directory is damaged.</summary>
        public List<byte[]>? Parse(byte[] sf, bool textFlag = false)
        {
            if (textFlag && sf.Length > 8) { LastText = sf[^4..]; sf = sf[..^4]; }         // the last 4 bytes carry the text message when the SDC says so
            if (sf.Length < 4) { LastError = "short"; return null; }
            var count = sf[0] >> 4; LastBitReservoir = sf[0] & 15;
            var crc = DrmCoding.Crc(ToBits(sf, 8), 8, 8); if (crc != sf[1]) { LastError = "header crc"; return null; }
            var dirStart = sf.Length - 2 * count; if (dirStart < 2) { LastError = "directory"; return null; }
            var start = _carry.Count;
            var payload = new List<byte>(_carry); for (var i = 2; i < dirStart; i++) payload.Add(sf[i]);
            var aus = new List<byte[]>();
            if (count == 0) { _carry.Clear(); _carry.AddRange(payload); return aus; }       // one access unit spans the whole payload
            var borders = new int[count];
            for (var i = count - 1; i >= 0; i--)
            {
                var p = dirStart + 2 * (count - 1 - i); var v = sf[p] << 8 | sf[p + 1];
                if ((v & 15) != count) { LastError = "repeat count"; return null; }
                borders[i] = v >> 4;
            }
            switch (borders[0])
            {
                case 0xFFE: if (start < 2) { LastError = "0xFFE without carry"; return null; } borders[0] = start - 2; break;
                case 0xFFF: if (start < 1) { LastError = "0xFFF without carry"; return null; } borders[0] = start - 1; break;
                default: borders[0] += start; break;
            }
            for (var i = 1; i < count; i++) borders[i] += start;
            var pos = 0;
            for (var i = 0; i < count; i++)
            {
                var end = borders[i]; if (end < pos || end > payload.Count) { LastError = $"border {i}={end} pos {pos} payload {payload.Count}"; return null; }
                aus.Add(payload.GetRange(pos, end - pos).ToArray()); pos = end;
            }
            _carry.Clear(); _carry.AddRange(payload.GetRange(pos, payload.Count - pos));
            if (_needSync && aus.Count > 0) { aus.RemoveAt(0); _needSync = false; }       // the first unit began in a super frame we never saw
            return aus;
        }

        private static byte[] ToBits(byte[] b, int nBits) { var r = new byte[nBits]; for (var i = 0; i < nBits; i++) r[i] = (byte)(b[i >> 3] >> (7 - (i & 7)) & 1); return r; }
    }
}
