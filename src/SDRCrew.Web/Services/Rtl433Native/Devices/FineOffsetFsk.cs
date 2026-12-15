using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of the FSK decoders of fineoffset.c of rtl_433: WH24, WH65, WS69, WH25, WH32, WH32B, WH0290/WH41 and WH51 (GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddFineOffsetFsk(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Fine Offset WH25/WH32/WH24/WH65/WH0290", Modulation = Modulation.FskPcm, Short = 58, Long = 58, Reset = 20000, Decode = FineOffsetWh25 });
            l.Add(new DeviceDef { Name = "Fine Offset WH51", Modulation = Modulation.FskPcm, Short = 58, Long = 58, Reset = 5000, Decode = FineOffsetWh51 });
        }

        private static readonly byte[] FoPreamble = { 0xAA, 0x2D, 0xD4 };

        private static List<Rtl433Message> FineOffsetWh25(BitBuffer bb)
        {
            var type = 25; var b = new byte[9];
            if (bb.BitsPerRow[0] < 160) return FineOffsetWh0290(bb);
            else if (bb.BitsPerRow[0] < 190) type = 32;
            else if (bb.BitsPerRow[0] < 440) return FineOffsetWh24(bb);
            if (bb.BitsPerRow[0] > 510) type = 32;
            var bitOffset = bb.Search(0, 0, FoPreamble, 24) + 24;
            if (bitOffset + 64 > bb.BitsPerRow[0]) return None;
            bb.ExtractBytes(0, bitOffset, b, 64);
            var msgType = b[0] & 0xF0;
            if (type == 32 && msgType == 0xD0) type = 31;
            else if (msgType != 0xE0) { if (b[0] == 0x41) return FineOffsetWh0290(bb); return None; }
            var sum = (BitUtil.AddBytes(b, 6) & 0xFF) - b[6]; if (sum != 0) return None;
            int bitsum = BitUtil.XorBytes(b, 6); bitsum = ((bitsum & 0x0F) << 4) | (bitsum >> 4);
            if (type == 25 && bitsum != b[7]) return None;
            var id = ((b[0] & 0x0F) << 4) | (b[1] >> 4); var low = (b[1] & 0x08) >> 3; var tempRaw = ((b[1] & 0x03) << 8) | b[2]; var temperature = (tempRaw - 400) * 0.1f;
            var humidity = b[3]; var pressureRaw = (b[4] << 8) | b[5]; var pressure = pressureRaw * 0.1f;
            var m = Msg(type == 31 ? "Fineoffset-WH32" : type == 32 ? "Fineoffset-WH32B" : "Fineoffset-WH25").Add("id", id).Add("battery_ok", low == 0 ? 1 : 0).Add("temperature_C", (double)temperature).Add("humidity", (int)humidity);
            if (pressureRaw != 0xFFFF) m.Add("pressure_hPa", (double)pressure);
            return One(m.Add("mic", "CRC"));
        }

        private static List<Rtl433Message> FineOffsetWh24(BitBuffer bb)
        {
            if (bb.BitsPerRow[0] < 190 || bb.BitsPerRow[0] > 268) return None;
            var bitOffset = bb.Search(0, 0, FoPreamble, 24) + 24;
            if (bitOffset + 17 * 8 > bb.BitsPerRow[0]) return None;
            string type;
            if (bb.BitsPerRow[0] - bitOffset - 17 * 8 < 8) type = bitOffset < 61 ? "WH24" : "WH65"; else type = "WH65";
            if (bb.BitsPerRow[0] > 215) type = "WS69";
            var b = new byte[27]; bb.ExtractBytes(0, bitOffset, b, 25 * 8);
            if (b[0] != 0x24) return None;
            var crc = BitUtil.Crc8(b, 16, 0x31, 0x00); var sum = (byte)BitUtil.AddBytes(b, 16);
            if (crc != 0 || sum != b[16]) return None;
            var pressure = -1.0f;
            if (type == "WS69")
            {
                var raw = (b[17] << 16) | (b[18] << 8) | b[19];
                var pcrc = BitUtil.Crc8(b, 24, 0x31, 0x00); var psum = (byte)BitUtil.AddBytes(b, 24);
                if (!(pcrc != 0 || psum != b[24]) && raw < 0x01FFFF) pressure = raw * 0.01f;
            }
            var id = b[1]; var windDir = b[2] | ((b[3] & 0x80) << 1); var low = (b[3] & 0x08) >> 3; var tempRaw = ((b[3] & 0x07) << 8) | b[4]; var temperature = (tempRaw - 400) * 0.1f;
            var humidity = b[5]; var windRaw = b[6] | ((b[3] & 0x10) << 4);
            float factor, cup; if (type == "WH24") { factor = 1.12f; cup = 0.3f; } else { factor = 0.51f; cup = 0.254f; }
            var windMs = windRaw * 0.125f * factor; var gustRaw = b[7]; var gustMs = gustRaw * factor;
            var rainRaw = (b[8] << 8) | b[9]; var rain = rainRaw * cup; var uvRaw = (b[10] << 8) | b[11]; var lightRaw = (b[12] << 16) | (b[13] << 8) | b[14]; var lux = lightRaw * 0.1;
            int[] upper = { 432, 851, 1210, 1570, 2017, 2450, 2761, 3100, 3512, 3918, 4277, 4650, 5029 }; var uvi = 0; while (uvi < 13 && upper[uvi] < uvRaw) ++uvi;
            var m = Msg(type == "WH24" ? "Fineoffset-WH24" : type == "WH65" ? "Fineoffset-WH65B" : "Fineoffset-WS69").Add("id", (int)id).Add("battery_ok", low == 0 ? 1 : 0);
            if (tempRaw != 0x7FF) m.Add("temperature_C", (double)temperature);
            if (humidity != 0xFF) m.Add("humidity", (int)humidity);
            if (pressure >= 0) m.Add("pressure_hPa", (double)pressure);
            if (windDir != 0x1FF) m.Add("wind_dir_deg", windDir);
            if (windRaw != 0x1FF) m.Add("wind_avg_m_s", (double)windMs);
            if (gustRaw != 0xFF) m.Add("wind_max_m_s", (double)gustMs);
            m.Add("rain_mm", (double)rain);
            if (uvRaw != 0xFFFF) { m.Add("uv", uvRaw); m.Add("uvi", (double)uvi); }
            if (lightRaw != 0xFFFFFF) m.Add("light_lux", lux);
            return One(m.Add("mic", "CRC"));
        }

        private static List<Rtl433Message> FineOffsetWh0290(BitBuffer bb)
        {
            var b = new byte[9];
            var bitOffset = bb.Search(0, 0, FoPreamble, 24) + 24;
            if (bitOffset + 64 > bb.BitsPerRow[0]) return None;
            bb.ExtractBytes(0, bitOffset, b, 64);
            var crc = BitUtil.Crc8(b, 6, 0x31, 0x00); byte checksum = 0; for (var n = 0; n < 7; n++) checksum += b[n];
            if (crc != b[6] || checksum != b[7]) return None;
            var family = b[0]; var id = b[1]; var unknown1 = (b[2] & 0x80) != 0 ? 1 : 0; var pm25 = ((b[2] & 0x3F) << 8) | b[3]; var pm100 = ((b[4] & 0x3F) << 8) | b[5];
            var bars = ((b[2] & 0x40) >> 4) | ((b[4] & 0xC0) >> 6); var batteryOk = bars * 0.2f;
            return One(Msg("Fineoffset-WH0290").Add("id", (int)id).Add("battery_ok", (double)batteryOk).Add("pm2_5_ug_m3", pm25 / 10).Add("estimated_pm10_0_ug_m3", pm100 / 10).Add("family", (int)family).Add("unknown1", unknown1).Add("mic", "CRC"));
        }

        private static List<Rtl433Message> FineOffsetWh51(BitBuffer bb)
        {
            var b = new byte[15];
            if (bb.BitsPerRow[0] < 120) return None;
            var bitOffset = bb.Search(0, 0, FoPreamble, 24) + 24;
            if (bitOffset + 14 * 8 > bb.BitsPerRow[0]) return None;
            bb.ExtractBytes(0, bitOffset, b, 14 * 8);
            if (b[0] != 0x51) return None;
            if ((BitUtil.AddBytes(b, 13) & 0xFF) != b[13]) return None;
            if (BitUtil.Crc8(b, 12, 0x31, 0) != b[12]) return None;
            var id = $"{b[1]:x2}{b[2]:x2}{b[3]:x2}"; var boost = (b[4] & 0xE0) >> 5; var bits = b[4] & 0x1F; var mv = bits * 100; var ad = ((b[7] & 0x01) << 8) | b[8]; var moisture = b[6];
            var level = bits >= 16 ? 1.0 : bits == 15 ? 0.9 : bits == 14 ? 0.5 : bits == 13 ? 0.1 : 0.0;
            return One(Msg("Fineoffset-WH51").Add("id", id).Add("battery_ok", level).Add("battery_mV", mv).Add("moisture", (int)moisture).Add("boost", boost).Add("ad_raw", ad).Add("mic", "CRC"));
        }
    }
}
