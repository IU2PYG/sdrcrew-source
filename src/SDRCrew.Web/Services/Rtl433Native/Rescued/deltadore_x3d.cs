// Hand port of rtl_433 src/devices/deltadore_x3d.c (GPL-2.0-or-later).
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_deltadore_x3d
    {
        private static readonly byte[] preamble = { 0xaa, 0xaa, 0x81, 0x69, 0x96, 0x7e };
        private const int MAX_PKT_LEN = 64, STANDARD_PAYLOAD_LEN = 12;

        private static void ccitt_whitening(byte[] buf, int size)
        {
            int keyMsb = 0x01, keyLsb = 0xff;
            for (var pos = 0; pos < size; pos++)
            {
                var r = (keyLsb & 0xf0) >> 4 | (keyLsb & 0x0f) << 4;
                r = (r & 0xcc) >> 2 | (r & 0x33) << 2;
                r = (r & 0xaa) >> 1 | (r & 0x55) << 1;
                buf[pos] ^= (byte)r;
                for (var i = 0; i < 8; i++)
                {
                    var prev = keyMsb;
                    keyMsb = (keyLsb & 1) ^ ((keyLsb >> 5) & 1);
                    keyLsb = ((prev << 7) & 0x80) | ((keyLsb >> 1) & 0xff);
                }
            }
        }

        private static int decode(BitBuffer bb)
        {
            if (bb.NumRows != 1) return DECODE_ABORT_EARLY;
            var start = bb.Search(0, 0, preamble, preamble.Length * 8);
            if (start >= bb.BitsPerRow[0]) return DECODE_ABORT_EARLY;
            start += preamble.Length * 8;
            if (bb.BitsPerRow[0] < 80) return DECODE_ABORT_LENGTH;
            var lenb = new byte[2]; bb.ExtractBytes(0, start, lenb, 8); ccitt_whitening(lenb, 1);
            int len = lenb[0];
            if (len < 2 || len > MAX_PKT_LEN) return DECODE_ABORT_LENGTH;
            var frame = new byte[80]; bb.ExtractBytes(0, start, frame, len * 8);
            ccitt_whitening(frame, len);
            var crc = crc16(frame, len - 2, 0x1021, 0x0000); var actual = (frame[len - 2] << 8) | frame[len - 1];
            if (actual != crc) return DECODE_FAIL_MIC;

            var p = 2; // length and FF
            int number = frame[p++], type = frame[p++];
            var headerLen = frame[p] & 0x1f; var headerFlags = frame[p++] & 0xe0;
            _ = headerLen;
            var deviceId = (uint)(frame[p] | frame[p + 1] << 8 | frame[p + 2] << 16); p += 3;
            int network = frame[p++]; p++;   // network, unknown flags 1
            int flags2 = frame[p++], flags3 = frame[p++];
            var bytesRead = 16; int tempType = 0; short temperature = 0;
            if (flags3 == 0x01) { p++; bytesRead++; }
            else if (flags3 == 0x08) { tempType = frame[p++]; temperature = (short)(frame[p] | frame[p + 1] << 8); p += 2; bytesRead += 3; }
            var messageId = frame[p] | frame[p + 1] << 8; p += 2;
            p += 2;   // header check
            if (type == 1 && (headerFlags & 0x20) == 0 && len < bytesRead + STANDARD_PAYLOAD_LEN + 2) return DECODE_ABORT_LENGTH;

            var cls = type switch { 0 => "Sensor", 1 => "Standard", 2 => "Pairing", 3 => "Beacon", _ => "Unknown" };
            var wnd = flags2 == 0x01 ? "Closed" : flags2 == 0x41 ? "Opened" : "";
            var tt = tempType == 0 ? "indoor" : tempType == 1 ? "outdoor" : "";
            var m = new Rtl433Message().A("model", "DeltaDore-X3D").A("id", deviceId).A("network", network).A("subtype", cls).A("msg_id", messageId).A("msg_no", number).A("mic", "CRC");
            if (flags3 == 0x08) { m.A("temperature_C", temperature / 100.0f); m.A("temperature_type", tt); }
            if ((headerFlags & 0x20) != 0) { if (wnd.Length > 0) m.A("wnd_stat", wnd); }
            else if (type == 1)
            {
                int q = bytesRead;   // bytes_read counts the length and FF bytes too
                int retry = frame[q++];
                int transfer = frame[q] | frame[q + 1] << 8; q += 2;
                int transferAck = frame[q] | frame[q + 1] << 8; q += 2;
                int target = frame[q] | frame[q + 1] << 8; q += 2;
                int action = frame[q++], regHigh = frame[q++], regLow = frame[q++];
                int targetAck = frame[q] | frame[q + 1] << 8; q += 2;
                var rawLen = len - (bytesRead + STANDARD_PAYLOAD_LEN) - 2; if (rawLen < 0) rawLen = 0;
                m.A("retry", retry).A("transfer", transfer).A("transfer_ack", transferAck).A("target", target).A("target_ack", targetAck).A("action", action)
                    .A("register_high", regHigh).A("register_low", regLow).A("raw_msg", Convert.ToHexString(frame, q, rawLen).ToLowerInvariant());
            }
            Emit(m);
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "DeltaDore X3D devices", Modulation = Modulation.FskPcm, Short = 25, Long = 25, Reset = 800, Decode = bb => Run(bb, decode) });
        }
    }
}
