using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of the simple decoders of acurite.c of rtl_433 (rain gauge 896, 609TXC, 606TX, 590TX; GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddAcurite(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Acurite 896 Rain Gauge", Modulation = Modulation.OokPpm, Short = 1000, Long = 2000, Gap = 3500, Reset = 5000, Decode = AcuriteRain896 });
            l.Add(new DeviceDef { Name = "Acurite 609TXC", Modulation = Modulation.OokPpm, Short = 1000, Long = 2000, Gap = 3000, Reset = 10000, Decode = Acurite609 });
            l.Add(new DeviceDef { Name = "Acurite 606TX", Modulation = Modulation.OokPpm, Short = 2000, Long = 4000, Gap = 7000, Reset = 10000, Decode = Acurite606 });
            l.Add(new DeviceDef { Name = "Acurite 590TX", Modulation = Modulation.OokPpm, Short = 500, Long = 1500, Gap = 2000, Reset = 3500, Decode = Acurite590 });
        }

        private static List<Rtl433Message> AcuriteRain896(BitBuffer bb)
        {
            var b = bb.Bb[0];
            if (bb.BitsPerRow[0] < 24) return None;
            if (bb.NumRows < 12) return None;
            if (b[0] == 0 || b[1] == 0 || b[2] == 0 || b[3] != 0 || b[4] != 0) return None;
            float total = ((b[1] & 0xF) << 8) | b[2]; total *= 0.5f;
            return One(Msg("Acurite-Rain").Add("id", (int)b[0]).Add("rain_mm", (double)total));
        }

        private static List<Rtl433Message> Acurite609(BitBuffer bb)
        {
            var o = new List<Rtl433Message>();
            for (var brow = 0; brow < bb.NumRows; brow++)
            {
                if (bb.BitsPerRow[brow] != 40) continue;
                var b = bb.Bb[brow]; var ck = b[0] + b[1] + b[2] + b[3];
                if (ck == 0 || (ck & 0xFF) != b[4]) continue;
                var tempRaw = (short)(((b[1] & 0x0F) << 12) | (b[2] << 4)); var tempC = (tempRaw >> 4) * 0.1f; var id = b[0]; var status = (b[1] & 0xF0) >> 4; var low = status & 0x8; var humidity = b[3];
                if (humidity > 100) return None;
                o.Add(Msg("Acurite-609TXC").Add("id", (int)id).Add("battery_ok", low != 0 ? 0 : 1).Add("temperature_C", (double)tempC).Add("humidity", (int)humidity).Add("status", status).Add("mic", "CHECKSUM"));
            }
            return o;
        }

        private static List<Rtl433Message> Acurite606(BitBuffer bb)
        {
            var row = bb.FindRepeatedRow(3, 32); if (row < 0) return None;
            if (bb.BitsPerRow[row] > 33) return None;
            var b = bb.Bb[row]; if (b[0] == 0 && b[1] == 0 && b[2] == 0 && b[3] == 0) return None;
            if (BitUtil.LfsrDigest8(b, 3, 0x98, 0xF1) != b[3]) return None;
            var id = b[0]; var ok = (b[1] & 0x80) >> 7; var channel = ((b[1] & 0x30) >> 4) + 1; var button = (b[1] & 0x40) >> 6; var raw = (short)((b[1] << 12) | (b[2] << 4)); raw = (short)(raw >> 4); var tempC = raw * 0.1f;
            return One(Msg("Acurite-606TX").Add("id", (int)id).Add("channel", channel).Add("battery_ok", ok).Add("button", button).Add("temperature_C", (double)tempC).Add("mic", "CHECKSUM"));
        }

        private static List<Rtl433Message> Acurite590(BitBuffer bb)
        {
            var row = bb.FindRepeatedRow(3, 25); if (row < 0) return None;
            if (bb.BitsPerRow[row] > 25) return None;
            var b = bb.Bb[row]; if (b[4] != 0) return None; if (b[0] == 0 && b[1] == 0 && b[2] == 0 && b[3] == 0) return None;
            int parity = b[0]; parity = (parity >> 4) ^ (parity & 0xF); parity = (parity >> 2) ^ (parity & 0x3); parity ^= b[1] >> 6; parity = (parity >> 1) ^ (parity & 0x1);
            if (parity == 0) return None;
            var id = b[0] & 0xFE; var ok = b[0] & 0x01; var channel = (b[1] >> 4) & 0x03; var raw = (short)(((b[1] & 0x0F) << 12) | (b[2] << 4)); var t = raw >> 4; var tempC = (t - 500) * 0.1f;
            var humidity = -1; if (t >= 0 && t <= 100) humidity = t;
            var m = Msg("Acurite-590TX").Add("id", id).Add("channel", channel).Add("battery_ok", ok);
            if (humidity != -1) m.Add("humidity", humidity); else m.Add("temperature_C", (double)tempC);
            return One(m.Add("mic", "PARITY"));
        }
    }
}
