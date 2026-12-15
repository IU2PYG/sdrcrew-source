using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of honeywell.c and interlogix.c of rtl_433 (door/window sensors and alarm devices; GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddSecurity(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Honeywell Door/Window Sensor, 2Gig DW10/DW11", Modulation = Modulation.OokPcm, Short = 136, Long = 136, Reset = 408, Decode = Honeywell });
            l.Add(new DeviceDef { Name = "Interlogix GE UTC Security Devices", Modulation = Modulation.OokPpm, Short = 122, Long = 244, Reset = 500, Decode = Interlogix });
        }

        private static List<Rtl433Message> Honeywell(BitBuffer bb)
        {
            var pre = new byte[] { 0x55, 0x55, 0x56 };
            if (bb.NumRows != 1 || bb.BitsPerRow[0] < 120) return None;
            var rawLen = bb.BitsPerRow[0]; var b = new byte[12]; int channel = 0, deviceId = 0, crc = 0; var rawPos = 0; var found = false;
            while ((rawPos = bb.Search(0, rawPos, pre, 24)) + 24 < rawLen)
            {
                var decoded = new BitBuffer(); bb.ManchesterDecode(0, rawPos + 24, decoded, 96); rawPos += 1;
                var len = decoded.BitsPerRow[0]; if (len < 48) continue;
                Array.Copy(decoded.Bb[0], b, 10);
                channel = b[0] >> 4; deviceId = ((b[0] & 0xF) << 16) | (b[1] << 8) | b[2]; crc = (b[4] << 8) | b[5];
                if (deviceId == 0 && crc == 0) continue;
                int calc = channel is 0x2 or 0x4 or 0x9 or 0xA or 0xC ? BitUtil.Crc16(b, 4, 0x8050, 0) : BitUtil.Crc16(b, 4, 0x8005, 0);
                if (crc == calc) { found = true; break; }
            }
            if (!found) return None;
            var ev = b[3]; var contact = (ev & 0x80) >> 7; var tamper = (ev & 0x40) >> 6; var reed = (ev & 0x20) >> 5; var alarm = (ev & 0x10) >> 4; var low = (ev & 0x08) >> 3; var heartbeat = (ev & 0x04) >> 2;
            return One(Msg("Honeywell-Security").Add("id", deviceId.ToString("x5")).Add("channel", channel).Add("event", ev.ToString("x2")).Add("state", contact != 0 ? "open" : "closed").Add("contact_open", contact).Add("reed_open", reed).Add("alarm", alarm).Add("tamper", tamper).Add("battery_ok", low == 0 ? 1 : 0).Add("heartbeat", heartbeat).Add("mic", "CRC"));
        }

        private static List<Rtl433Message> Interlogix(BitBuffer bb)
        {
            var pre = new byte[] { 0x01 };
            if (bb.NumRows != 1) return None;
            if (bb.BitsPerRow[0] < 57 || bb.BitsPerRow[0] > 64) return None;
            var off = bb.Search(0, 0, pre, 8); if (off == bb.BitsPerRow[0]) return None;
            off += 8; var m = new byte[8]; bb.ExtractBytes(0, off, m, 46);   // INTERLOGIX_MSG_BIT_LEN
            if (m[0] == 0 && m[1] == 0 && m[2] == 0) return None; if (m[0] == 0xFF && m[1] == 0xFF && m[2] == 0xFF) return None;
            if (m[3] == 0 && m[4] == 0 && m[5] == 0) return None; if (m[3] == 0xFF && m[4] == 0xFF && m[5] == 0xFF) return None;
            var parity = m[0] ^ m[1] ^ m[2] ^ m[3] ^ m[4]; parity = (parity >> 4) ^ (parity & 0xF); parity = (parity >> 2) ^ (parity & 0x3); parity ^= m[5] >> 6;
            if ((parity ^ 0x3) != 0) return None;
            var t = BitUtil.Reverse8(m[2]) >> 4;
            string? type = t switch { 0xA => "contact", 0xF => "keyfob", 0x4 => "motion", 0x6 => "heat", 0x9 => "glass", 0xD => "glass", 0xE => "freeze", 0x2 => "smoke", 0x3 => "panic", _ => null };
            if (type == null) return None;
            var serial = $"{BitUtil.Reverse8(m[2]):x2}{BitUtil.Reverse8(m[1]):x2}{BitUtil.Reverse8(m[0]):x2}"; var raw = $"{m[3]:x2}{m[4]:x2}{m[5]:x2}";
            int low; string f1, f2, f3, f4, f5;
            if (t == 0xF) { low = 0; f1 = (m[3] & 0xE) == 0x4 ? "CLOSED" : "OPEN"; f2 = (m[3] & 0xE) == 0x8 ? "CLOSED" : "OPEN"; f3 = (m[3] & 0xE) == 0xC ? "CLOSED" : "OPEN"; f4 = (m[3] & 0xE) == 0x2 ? "CLOSED" : "OPEN"; f5 = (m[3] & 0xE) == 0xA ? "CLOSED" : "OPEN"; }
            else { low = (m[3] & 0x10) != 0 ? 1 : 0; f1 = (m[3] & 0x04) != 0 ? "OPEN" : "CLOSED"; f2 = (m[3] & 0x01) != 0 ? "OPEN" : "CLOSED"; f3 = (m[4] & 0x40) != 0 ? "OPEN" : "CLOSED"; f4 = (m[4] & 0x10) != 0 ? "OPEN" : "CLOSED"; f5 = (m[4] & 0x04) != 0 ? "OPEN" : "CLOSED"; }
            return One(Msg("Interlogix-Security").Add("subtype", type).Add("id", serial).Add("battery_ok", low == 0 ? 1 : 0).Add("switch1", f1).Add("switch2", f2).Add("switch3", f3).Add("switch4", f4).Add("switch5", f5).Add("raw_message", raw));
        }
    }
}
