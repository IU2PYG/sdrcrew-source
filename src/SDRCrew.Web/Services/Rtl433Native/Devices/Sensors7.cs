using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of tfa_twin_plus_30.3049.c, tfa_30_3196.c, tfa_drop_30.3233.c and cotech_36_7959.c of rtl_433 (GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddSensors7(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "TFA-Twin-Plus-30.3049", Modulation = Modulation.OokPpm, Short = 2000, Long = 4000, Gap = 6000, Reset = 10000, Decode = TfaTwinPlus });
            l.Add(new DeviceDef { Name = "TFA 30.3196", Modulation = Modulation.FskManchesterZeroBit, Short = 245, Long = 0, Tolerance = 60, Reset = 22000, Decode = Tfa303196 });
            l.Add(new DeviceDef { Name = "TFA Drop 30.3233", Modulation = Modulation.OokPwm, Short = 255, Long = 510, Gap = 1300, Reset = 2500, Sync = 750, Decode = TfaDrop });
            l.Add(new DeviceDef { Name = "Cotech 36-7959", Modulation = Modulation.OokManchesterZeroBit, Short = 500, Long = 0, Gap = 1200, Reset = 1200, Decode = Cotech367959 });
        }

        private static List<Rtl433Message> TfaTwinPlus(BitBuffer bb)
        {
            var row = bb.FindRepeatedRow(2, 36); if (row < 0) return None; if (bb.BitsPerRow[row] != 36) return None;
            var b = bb.Bb[row]; if ((b[0] | b[1] | b[2] | b[3] | b[4]) == 0) return None;
            var rb = new byte[] { BitUtil.Reverse8(b[0]), BitUtil.Reverse8(b[1]), BitUtil.Reverse8(b[2]), BitUtil.Reverse8(b[3]), BitUtil.Reverse8(b[4]) };
            var sum = (rb[0] >> 4) + (rb[0] & 0xF) + (rb[1] >> 4) + (rb[1] & 0xF) + (rb[2] >> 4) + (rb[2] & 0xF) + (rb[3] >> 4) + (rb[3] & 0xF);
            var checksum = rb[4] & 0x0F; if (checksum != (sum & 0xF)) return None;
            var negative = b[2] & 7; var temp = ((rb[2] & 0x1F) << 4) | (rb[1] >> 4); var humidity = (rb[3] & 0x7F) - 28; var sensorId = (rb[0] & 0x0F) | ((rb[0] & 0xC0) >> 2);
            var low = b[1] >> 7; var channel = (b[0] >> 2) & 3; var tempC = (negative != 0 ? -((1 << 9) - temp) : temp) * 0.1f;
            return One(Msg("TFA-TwinPlus").Add("id", sensorId).Add("channel", channel).Add("battery_ok", low == 0 ? 1 : 0).Add("temperature_C", (double)tempC).Add("humidity", humidity).Add("mic", "CHECKSUM"));
        }

        private static List<Rtl433Message> Tfa303196(BitBuffer bb)
        {
            var pre = new byte[] { 0x55, 0x56 };
            var row = bb.FindRepeatedRow(2, 48 * 2 + 12); if (row < 0) return None;
            var start = bb.Search(row, 0, pre, 16); start += 12;
            if (bb.BitsPerRow[row] - start < 48 * 2) return None;
            var data = new BitBuffer(); bb.ManchesterDecode(row, start, data, 48);
            if (data.BitsPerRow[0] < 48) return None;
            var b = data.Bb[0]; if (b[0] != 0xA8) return None;
            var digest = (b[4] << 8) | b[5]; var chk = BitUtil.LfsrDigest16(b, 4, 0x8810, 0x22D0) ^ digest;
            var channel = (b[1] >> 4) + 1; var tempRaw = ((b[1] & 0x0F) << 8) | b[2]; var tempC = (tempRaw - 400) * 0.1f; var low = b[3] >> 7; var humidity = b[3] & 0x7F;
            return One(Msg("TFA-303196").Add("id", chk).Add("channel", channel).Add("battery_ok", low == 0 ? 1 : 0).Add("temperature_C", (double)tempC).Add("humidity", humidity).Add("mic", "missing"));
        }

        private static List<Rtl433Message> TfaDrop(BitBuffer bb)
        {
            bb.Invert();
            var row = bb.FindRepeatedRow(2, 66); if (row < 0 || bb.BitsPerRow[row] > 66 + 16) return None;
            var d = bb.Bb[row]; if ((d[0] & 0xF0) != (0x3 << 4)) return None;
            if (d[7] != BitUtil.LfsrDigest8Reflect(d, 7, 0x31, 0xF4)) return None;
            var sensorId = ((d[0] & 0x0F) << 16) | (d[1] << 8) | d[2]; var rain = (ushort)((d[6] << 8) | d[4]); rain = (ushort)(rain + 10); var rainMm = rain * 0.254f; var low = (d[3] & 0x80) >> 7;
            return One(Msg("TFA-Drop").Add("id", sensorId.ToString("x").PadLeft(5)).Add("battery_ok", low == 0 ? 1 : 0).Add("rain_mm", (double)rainMm).Add("mic", "CHECKSUM"));
        }

        private static List<Rtl433Message> Cotech367959(BitBuffer bb)
        {
            var pre = new byte[] { 0x01, 0x40 }; var r = -1; var b = new byte[16];
            if (bb.NumRows > 2) return None;
            if (bb.BitsPerRow[0] < 112 && bb.BitsPerRow[1] < 112) return None;
            for (var i = 0; i < bb.NumRows; i++)
            {
                var pos = bb.Search(i, 0, pre, 12) + 12;
                if (pos + 112 > bb.BitsPerRow[i]) continue;
                r = i; bb.ExtractBytes(i, pos, b, 112); break;
            }
            if (r < 0) return None;
            if (BitUtil.Crc8(b, 14, 0x31, 0xC0) != 0) return None;
            var id = ((b[0] & 0x0F) << 4) | (b[1] >> 4); var low = (b[1] & 0x08) >> 3; var degMsb = (b[1] & 0x04) >> 2; var gustMsb = (b[1] & 0x02) >> 1; var windMsb = b[1] & 0x01;
            var wind = (windMsb << 8) | b[2]; var gust = (gustMsb << 8) | b[3]; var windDir = (degMsb << 8) | b[4]; var rain = ((b[5] & 0x0F) << 8) | b[6]; var tempRaw = ((b[7] & 0x0F) << 8) | b[8]; var humidity = b[9];
            var lux = (b[10] << 8) | b[11] | ((b[7] & 0x80) << 9); var uvi = b[12]; var tempC = (tempRaw - 400) * 0.1f; var lightValid = uvi <= 150;
            var m = Msg("Cotech-367959").Add("id", id).Add("battery_ok", low == 0 ? 1 : 0).Add("temperature_F", (double)tempC).Add("humidity", (int)humidity).Add("rain_mm", (double)(rain * 0.1f)).Add("wind_dir_deg", windDir).Add("wind_avg_m_s", (double)(wind * 0.1f)).Add("wind_max_m_s", (double)(gust * 0.1f));
            if (lightValid) { m.Add("light_lux", lux); m.Add("uvi", (double)(uvi * 0.1f)); }
            return One(m.Add("mic", "CRC"));
        }
    }
}
