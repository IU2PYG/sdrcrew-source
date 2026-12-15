using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of lacrosse_tx141x.c, ambientweather_tx8300.c, ambient_weather.c and ambientweather_wh31e.c of rtl_433 (GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddSensors3(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "LaCrosse TX141", Modulation = Modulation.OokPwm, Short = 208, Long = 417, Sync = 833, Gap = 625, Reset = 1700, Decode = LaCrosseTx141x });
            l.Add(new DeviceDef { Name = "AmbientWeather TX-8300", Modulation = Modulation.OokPpm, Short = 2000, Long = 4000, Gap = 6500, Reset = 8000, Decode = AmbientTx8300 });
            l.Add(new DeviceDef { Name = "Ambient Weather F007TH", Modulation = Modulation.OokManchesterZeroBit, Short = 500, Long = 0, Reset = 2400, Decode = AmbientF007 });
            l.Add(new DeviceDef { Name = "Ambient Weather WH31E", Modulation = Modulation.FskPcm, Short = 56, Long = 56, Reset = 1500, Gap = 1800, Decode = AmbientWhx });
        }

        private static List<Rtl433Message> LaCrosseTx141x(BitBuffer bb)
        {
            bb.Invert();
            var r = bb.FindRepeatedRow(bb.NumRows > 5 ? 5 : 3, 32);
            if (r < 0) r = bb.FindRepeatedRow(2, 64);
            if (r < 0 && bb.NumRows <= 4)
                for (var row = 0; row < bb.NumRows; row++)
                    if ((bb.BitsPerRow[row] == 40 || bb.BitsPerRow[row] == 41) && BitUtil.LfsrDigest8Reflect(bb.Bb[row], 4, 0x31, 0xF4) == bb.Bb[row][4]) { r = row; break; }
            if (r < 0) return None;
            string device; var bits = bb.BitsPerRow[r];
            if (bits >= 64) device = "W";
            else if (bits > 41) return None;
            else if (bits >= 41) { if (bb.NumRows > 12) return None; device = "TH"; }
            else if (bits >= 40) device = "TH";
            else if (bits >= 37) device = "141";
            else if (bits == 32) device = "B";
            else device = "BV3";
            var b = bb.Bb[r];
            if (device == "W")
            {
                var pre = b[0] >> 3; if (pre != 0x01) return None;
                if (BitUtil.Crc8(b, 8, 0x31, 0x00) != 0) return None;
                var id = ((b[0] & 0x07) << 16) | (b[1] << 8) | b[2]; var low = b[3] >> 7; var test = (b[3] & 0x40) >> 6; var channel = (b[3] & 0x30) >> 4; var type = b[3] & 0x0F;
                var tempRaw = (b[4] << 4) | (b[5] >> 4); var humidity = ((b[5] & 0x0F) << 8) | b[6];
                if (type == 1) return One(Msg("LaCrosse-TX141W").Add("id", id.ToString("x5")).Add("channel", channel.ToString("x1")).Add("battery_ok", low == 0 ? 1 : 0).Add("temperature_C", (double)((tempRaw - 500) * 0.1f)).Add("humidity", humidity).Add("test", test).Add("mic", "CRC"));
                if (type == 2) return One(Msg("LaCrosse-TX141W").Add("id", id.ToString("x5")).Add("channel", channel.ToString("x1")).Add("battery_ok", low == 0 ? 1 : 0).Add("wind_avg_km_h", (double)(tempRaw * 0.1f)).Add("wind_dir_deg", humidity).Add("test", test).Add("mic", "CRC"));
                return None;
            }
            var id2 = b[0]; int batteryLow = device == "TH" ? b[1] >> 7 : (b[1] >> 7) == 0 ? 1 : 0;
            var test2 = (b[1] & 0x40) >> 6; var ch = (b[1] & 0x30) >> 4; var raw = ((b[1] & 0x0F) << 8) | b[2]; var tempC = (raw - 500) * 0.1f;
            var hum = device == "TH" ? (int)b[3] : 0;
            if (id2 == 0 || (device == "TH" && (hum == 0 || hum > 100)) || tempC < -40.0 || tempC > 140.0) return None;
            var idStr = id2.ToString("x2");
            if (device == "B") return One(Msg("LaCrosse-TX141B").Add("id", idStr).Add("temperature_C", (double)tempC).Add("battery_ok", batteryLow == 0 ? 1 : 0).Add("test", test2 != 0 ? "Yes" : "No"));
            if (device == "141") return One(Msg("LaCrosse-TX141Bv2").Add("id", idStr).Add("channel", ch).Add("temperature_C", (double)tempC).Add("battery_ok", batteryLow == 0 ? 1 : 0).Add("test", test2 != 0 ? "Yes" : "No"));
            if (device == "BV3") return One(Msg("LaCrosse-TX141Bv3").Add("id", idStr).Add("channel", ch).Add("battery_ok", batteryLow == 0 ? 1 : 0).Add("temperature_C", (double)tempC).Add("test", test2 != 0 ? "Yes" : "No"));
            if (BitUtil.LfsrDigest8Reflect(b, 4, 0x31, 0xF4) != b[4]) return None;
            return One(Msg("LaCrosse-TX141THBv2").Add("id", idStr).Add("channel", ch).Add("battery_ok", batteryLow == 0 ? 1 : 0).Add("temperature_C", (double)tempC).Add("humidity", hum).Add("test", test2 != 0 ? "Yes" : "No").Add("mic", "CRC"));
        }

        private static byte Tx8300Chk(byte[] b)
        {
            int x = 0, y = 0;
            for (var i = 0; i < 4; i++) { x += (b[i] & 0xF) + ((b[i] & 0xF0) >> 4); y += (b[i] & 0x5) + ((b[i] & 0x50) >> 4); }
            var c0 = (~(x & 0xF)) & 0xF; var c1 = (~(y & 0xF)) & 0xF;
            return (byte)((c0 << 4) | c1);
        }

        private static List<Rtl433Message> AmbientTx8300(BitBuffer bb)
        {
            if (bb.BitsPerRow[0] != 74) return None;
            var b = new byte[10]; bb.ExtractBytes(0, 2, b, 72);
            b[4] ^= 0xFF; b[5] ^= 0xFF; b[6] ^= 0xFF; b[7] ^= 0xFF;
            b[0] = (byte)((b[0] & 0x7F) | (b[4] & 0x80));
            if (b[0] != b[4] || b[1] != b[5] || b[2] != b[6] || b[3] != b[7]) return None;
            if ((Tx8300Chk(b) ^ b[8]) != 0) return None;
            var temp = (b[2] & 0x0F) * 10 + ((b[3] & 0xF0) >> 4) + (b[3] & 0x0F) * 0.1f; var channel = (b[1] & 0x30) >> 4; var batteryLow = (b[1] & 0xC0) >> 6; var minus = (b[1] & 0x08) >> 3;
            var humidity = ((b[0] & 0xF0) >> 4) * 10 + (b[0] & 0x0F); var sensorId = ((b[1] & 0x07) << 4) | ((b[2] & 0xF0) >> 4); var tempC = minus == 1 ? temp * -1 : temp;
            if (((b[0] & 0xF0) >> 4) > 9 || (b[0] & 0x0F) > 9) humidity = -1;
            var m = Msg("AmbientWeather-TX8300").Add("id", sensorId).Add("channel", channel).Add("battery", batteryLow).Add("temperature_C", (double)tempC);
            if (humidity >= 0) m.Add("humidity", humidity);
            return One(m.Add("mic", "CHECKSUM"));
        }

        private static List<Rtl433Message> AmbientF007Decode(BitBuffer bb, int row, int bitpos)
        {
            var b = new byte[7]; bb.ExtractBytes(row, bitpos, b, 6 * 8);
            var expected = b[5]; var calculated = (byte)(BitUtil.LfsrDigest8(b, 5, 0x98, 0x3E) ^ 0x64);
            if (expected != calculated) return None;
            var deviceId = b[1]; var low = (b[2] & 0x80) != 0; var channel = ((b[2] & 0x70) >> 4) + 1; var tempRaw = ((b[2] & 0x0F) << 8) | b[3]; var tempF = (tempRaw - 400) * 0.1f; var humidity = b[4];
            if (humidity > 100) return None;
            if (tempF < -40.0f || tempF >= 344.0f) return None;
            return One(Msg("Ambientweather-F007TH").Add("id", (int)deviceId).Add("channel", channel).Add("battery_ok", low ? 0 : 1).Add("temperature_F", (double)tempF).Add("humidity", (int)humidity).Add("mic", "CRC"));
        }

        private static List<Rtl433Message> AmbientF007(BitBuffer bb)
        {
            var pre = new byte[] { 0x01, 0x45 }; var inv = new byte[] { 0xFD, 0x45 }; var ret = None;
            for (var row = 0; row < bb.NumRows; row++)
            {
                var bitpos = 0;
                while ((bitpos = bb.Search(row, bitpos, pre, 12)) + 8 + 6 * 8 <= bb.BitsPerRow[row]) { ret = AmbientF007Decode(bb, row, bitpos + 8); if (ret.Count > 0) return ret; bitpos += 16; }
                bitpos = 0;
                while ((bitpos = bb.Search(row, bitpos, inv, 12)) + 8 + 6 * 8 <= bb.BitsPerRow[row]) { ret = AmbientF007Decode(bb, row, bitpos + 8); if (ret.Count > 0) return ret; bitpos += 15; }
            }
            return ret;
        }

        private static bool Crc8Sum(byte[] b, int n) => BitUtil.Crc8(b, n, 0x31, 0x00) == 0 && (byte)(BitUtil.AddBytes(b, n) - b[n]) == 0;

        private static List<Rtl433Message> AmbientWhx(BitBuffer bb)
        {
            var o = new List<Rtl433Message>(); var pre = new byte[] { 0xAA, 0x2D, 0xD4 };
            for (var row = 0; row < bb.NumRows; row++)
            {
                var start = bb.Search(row, 0, pre, 24); if (start == bb.BitsPerRow[row]) continue;
                var b = new byte[20]; bb.ExtractBytes(row, start + 24, b, 18 * 8); var type = b[0];
                string Extra(int a, int c) { var s = ""; for (var i = a; i <= c; i++) s += b[i].ToString("x2"); return s; }
                if (type == 0x30 || type == 0x37)
                {
                    if (!Crc8Sum(b, 6)) continue;
                    var id = b[1]; var batt = (b[2] & 0x04) >> 2; var ch = ((b[2] & 0x70) >> 4) + 1; var raw = ((b[2] & 0x03) << 8) | b[3]; var tempC = (raw - 400) * 0.1f; var hum = b[4];
                    o.Add(Msg(type == 0x30 ? "AmbientWeather-WH31E" : "AmbientWeather-WH31B").Add("id", (int)id).Add("channel", ch).Add("battery_ok", batt == 0 ? 1 : 0).Add("temperature_C", (double)tempC).Add("humidity", (int)hum).Add("data", Extra(6, 10)).Add("mic", "CRC"));
                }
                else if (type == 0x52)
                {
                    if (!Crc8Sum(b, 10)) continue;
                    var id = b[1]; var unknown = b[2]; var year = ((b[3] & 0xF0) >> 4) * 10 + (b[3] & 0x0F) + 2000; var month = ((b[4] & 0x10) >> 4) * 10 + (b[4] & 0x0F); var day = ((b[5] & 0x30) >> 4) * 10 + (b[5] & 0x0F);
                    var h = ((b[6] & 0x30) >> 4) * 10 + (b[6] & 0x0F); var mi = ((b[7] & 0x70) >> 4) * 10 + (b[7] & 0x0F); var s = ((b[8] & 0x70) >> 4) * 10 + (b[8] & 0x0F);
                    o.Add(Msg("AmbientWeather-WH31E").Add("id", (int)id).Add("data", (int)unknown).Add("radio_clock", Clock(year, month, day, h, mi, s) + "Z").Add("mic", "CRC"));
                }
                else if (type == 0x40)
                {
                    if (!Crc8Sum(b, 8)) continue;
                    var id = ((b[1] & 0x0F) << 16) | (b[2] << 8) | b[3]; var bv = b[4] & 0x1F; var lvl = bv <= 9 ? 0 : 100 * (bv - 9) / 6; var rain = (b[5] << 8) | b[6]; if (lvl > 100) lvl = 100;
                    var m = Msg("EcoWitt-WH40").Add("id", id.ToString("x5"));
                    if (bv != 0) { m.Add("battery_V", (double)(bv * 0.1f)); m.Add("battery_ok", (double)(lvl * 0.01f)); }
                    o.Add(m.Add("rain_mm", rain * 0.1).Add("data", Extra(9, 13)).Add("mic", "CRC"));
                }
                else if (type == 0x20)
                {
                    if (!Crc8Sum(b, 9)) continue;
                    var id = (b[2] << 8) | b[3]; var raw = b[4]; var v = raw * 0.02f; var lvl = raw <= 90 ? 0 : 100 * (raw - 90) / 60; var rain = (b[5] << 8) | b[6]; if (lvl > 100) lvl = 100;
                    o.Add(Msg("EcoWitt-WN20").Add("id", id).Add("battery_V", (double)v).Add("battery_ok", lvl > 0 ? 1 : 0).Add("battery_pct", lvl).Add("rain_mm", rain * 0.1).Add("data", Extra(10, 14)).Add("mic", "CRC"));
                }
                else if (type == 0x68)
                {
                    if (!Crc8Sum(b, 15)) continue;
                    var id = (b[2] << 8) | b[3]; var lux = ((b[4] << 8) | b[5]) * 10; var batt = b[6]; var ok = batt > 0x20; var wspeed = ((b[7] & 0x10) << 4) | b[10]; var wdir = ((b[7] & 0x20) << 3) | b[11]; var wgust = ((b[7] & 0x40) << 2) | b[12]; var uvindex = (int)(b[13] * 0.1f);
                    o.Add(Msg("EcoWitt-WS68").Add("id", id).Add("battery_raw", (int)batt).Add("battery_ok", ok ? 1 : 0).Add("light_lux", lux).Add("wind_avg_m_s", (double)(wspeed * 0.1f)).Add("wind_max_m_s", (double)(wgust * 0.1f)).Add("uvi", (double)uvindex).Add("wind_dir_deg", wdir).Add("data", b[16].ToString("x2") + (b[17] >> 4).ToString("x1")).Add("mic", "CRC"));
                }
            }
            return o;
        }
    }
}
