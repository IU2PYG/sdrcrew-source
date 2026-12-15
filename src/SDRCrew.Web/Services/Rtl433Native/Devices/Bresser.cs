using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of bresser_3ch.c, bresser_5in1.c and bresser_6in1.c of rtl_433 (GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddBresser(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Bresser 3CH", Modulation = Modulation.OokPwm, Short = 250, Long = 500, Sync = 750, Gap = 625, Reset = 1250, Decode = Bresser3ch });
            l.Add(new DeviceDef { Name = "Bresser 5-in-1", Modulation = Modulation.FskPcm, Short = 124, Long = 124, Reset = 25000, Decode = Bresser5in1 });
            l.Add(new DeviceDef { Name = "Bresser 6-in-1", Modulation = Modulation.FskPcm, Short = 124, Long = 124, Reset = 25000, Decode = Bresser6in1 });
        }

        private static List<Rtl433Message> Bresser3ch(BitBuffer bb)
        {
            var r = bb.FindRepeatedRow(3, 40); if (r < 0 || bb.BitsPerRow[r] > 42) return None;
            var b = bb.Bb[r]; for (var i = 0; i < 5; i++) b[i] = (byte)~b[i];
            if (((b[0] + b[1] + b[2] + b[3] - b[4]) & 0xFF) != 0) return None;
            var id = b[0]; var low = (b[1] & 0x80) >> 7; var channel = (b[1] & 0x30) >> 4; var tempRaw = ((b[1] & 0x0F) << 8) + b[2]; var tempF = (tempRaw - 900) * 0.1f; var humidity = b[3];
            if (channel == 0 || humidity > 100 || tempF < -20.0 || tempF > 160.0) return None;
            return One(Msg("Bresser-3CH").Add("id", (int)id).Add("channel", channel).Add("battery_ok", low == 0 ? 1 : 0).Add("temperature_F", (double)tempF).Add("humidity", (int)humidity).Add("mic", "CHECKSUM"));
        }

        private static List<Rtl433Message> Bresser5in1(BitBuffer bb)
        {
            var pre = new byte[] { 0xAA, 0xAA, 0xAA, 0x2D, 0xD4 }; var msg = new byte[28];
            if (bb.NumRows != 1 || bb.BitsPerRow[0] < 248 || bb.BitsPerRow[0] > 440) return None;
            var start = bb.Search(0, 0, pre, 40); if (start == bb.BitsPerRow[0]) return None;
            start += 40; var len = bb.BitsPerRow[0] - start; if ((len + 7) / 8 < 26) return None;
            len = Math.Min(len, 26 * 8); bb.ExtractBytes(0, start, msg, len);
            for (var col = 0; col < 13; col++) if ((msg[col] ^ msg[col + 13]) != 0xFF) return None;
            int sensorId = msg[14]; var tempOk = (msg[20] & 0x0F) <= 9; var tempRaw = (msg[20] & 0x0F) + ((msg[20] & 0xF0) >> 4) * 10 + (msg[21] & 0x0F) * 100; if ((msg[25] & 0x0F) != 0) tempRaw = -tempRaw;
            var temperature = tempRaw * 0.1f; var humOk = (msg[22] & 0x0F) <= 9; var humidity = (msg[22] & 0x0F) + ((msg[22] & 0xF0) >> 4) * 10;
            var dir = ((msg[17] & 0xF0) >> 4) * 22.5f; var gustRaw = ((msg[17] & 0x0F) << 8) + msg[16]; var gust = gustRaw * 0.1f;
            var windRaw = (msg[18] & 0x0F) + ((msg[18] & 0xF0) >> 4) * 10 + (msg[19] & 0x0F) * 100; var wind = windRaw * 0.1f;
            var rainRaw = (msg[23] & 0x0F) + ((msg[23] & 0xF0) >> 4) * 10 + (msg[24] & 0x0F) * 100 + ((msg[24] & 0xF0) >> 4) * 1000; var rain = rainRaw * 0.1f;
            var low = (msg[25] & 0x80) != 0; var type = msg[15] & 0x7F;
            Rtl433Message m;
            if (type >= 0x39 && type <= 0x3B)
            {
                rain *= 2.5f; m = Msg("Bresser-ProRainGauge").Add("id", sensorId).Add("battery_ok", low ? 0 : 1);
                if (tempOk) m.Add("temperature_C", (double)temperature);
                m.Add("rain_mm", (double)rain).Add("mic", "CHECKSUM");
            }
            else
            {
                m = Msg("Bresser-5in1").Add("id", sensorId).Add("battery_ok", low ? 0 : 1);
                if (tempOk) m.Add("temperature_C", (double)temperature);
                if (humOk) m.Add("humidity", humidity);
                m.Add("wind_max_m_s", (double)gust).Add("wind_avg_m_s", (double)wind).Add("wind_dir_deg", (double)dir).Add("rain_mm", (double)rain).Add("mic", "CHECKSUM");
            }
            return One(m);
        }

        private static List<Rtl433Message> Bresser6in1(BitBuffer bb)
        {
            var pre = new byte[] { 0xAA, 0xAA, 0x2D, 0xD4 }; int[] moistureMap = { 0, 7, 13, 20, 27, 33, 40, 47, 53, 60, 67, 73, 80, 87, 93, 99 }; var msg = new byte[20];
            if (bb.NumRows != 1 || bb.BitsPerRow[0] < 160 || bb.BitsPerRow[0] > 440) return None;
            var start = bb.Search(0, 0, pre, 32) + 32; if (start >= bb.BitsPerRow[0]) return None;
            var len = bb.BitsPerRow[0] - start; if (len < 18 * 8) return None;
            bb.ExtractBytes(0, start, msg, 18 * 8);
            var chk = (msg[0] << 8) | msg[1]; var tmp = new byte[15]; Array.Copy(msg, 2, tmp, 0, 15); var digest = BitUtil.LfsrDigest16(tmp, 15, 0x8810, 0x5412);
            if (chk != digest) return None;
            var tmp2 = new byte[16]; Array.Copy(msg, 2, tmp2, 0, 16); if ((BitUtil.AddBytes(tmp2, 16) & 0xFF) != 0xFF) return None;
            var id = ((uint)msg[2] << 24) | ((uint)msg[3] << 16) | ((uint)msg[4] << 8) | msg[5]; var sType = msg[6] >> 4; var startup = (msg[6] >> 3) & 1; var chan = msg[6] & 0x7; var battery = (msg[13] >> 1) & 1;
            var tempOk = msg[12] <= 0x99 && (msg[13] & 0xF0) <= 0x90; var tempRaw = (msg[12] >> 4) * 100 + (msg[12] & 0x0F) * 10 + (msg[13] >> 4); var tempSign = (msg[13] >> 3) & 1;
            var tempC = tempRaw * 0.1f; if (tempSign != 0) tempC = (tempRaw - 1000) * 0.1f; if (tempC < -50.0) tempC = -tempRaw * 0.1f;
            var humidity = (msg[14] >> 4) * 10 + (msg[14] & 0x0F);
            var uvOk = (msg[16] & 0x0F) == 0 && (~msg[15] & 0xFF) <= 0x99 && (~msg[16] & 0xF0) <= 0x90;
            var uvRaw = ((~msg[15] & 0xF0) >> 4) * 100 + (~msg[15] & 0x0F) * 10 + ((~msg[16] & 0xF0) >> 4); var uvi = uvRaw * 0.1f; var flags = msg[16] & 0x0F;
            msg[7] ^= 0xFF; msg[8] ^= 0xFF; msg[9] ^= 0xFF;
            var windOk = msg[7] <= 0x99 && msg[8] <= 0x99 && msg[9] <= 0x99;
            var gustRaw = (msg[7] >> 4) * 100 + (msg[7] & 0x0F) * 10 + (msg[8] >> 4); var gust = gustRaw * 0.1f;
            var wavg = (msg[9] >> 4) * 100 + (msg[9] & 0x0F) * 10 + (msg[8] & 0x0F); var wavgF = wavg * 0.1f;
            var windDir = ((msg[10] & 0xF0) >> 4) * 100 + (msg[10] & 0x0F) * 10 + ((msg[11] & 0xF0) >> 4);
            msg[12] ^= 0xFF; msg[13] ^= 0xFF; msg[14] ^= 0xFF;
            var rainOk = (msg[16] & 1) != 0;
            var rainRaw = (msg[12] >> 4) * 100000 + (msg[12] & 0x0F) * 10000 + (msg[13] >> 4) * 1000 + (msg[13] & 0x0F) * 100 + (msg[14] >> 4) * 10 + (msg[14] & 0x0F); var rain = rainRaw * 0.1f;
            if (sType == 2 || sType == 4) { windOk = false; uvOk = false; }
            var moisture = -1; if (sType == 4 && tempOk && humidity >= 1 && humidity <= 16) moisture = moistureMap[humidity - 1];
            var m = Msg("Bresser-6in1").Add("id", id.ToString("x8")).Add("channel", chan);
            if (!rainOk) m.Add("battery_ok", battery);
            if (tempOk) m.Add("temperature_C", (double)tempC);
            if (tempOk && moisture < 0) m.Add("humidity", humidity);
            m.Add("sensor_type", sType);
            if (moisture >= 0) m.Add("moisture", moisture);
            if (windOk) { m.Add("wind_max_m_s", (double)gust).Add("wind_avg_m_s", (double)wavgF).Add("wind_dir_deg", windDir); }
            if (rainOk) m.Add("rain_mm", (double)rain);
            if (uvOk) m.Add("uvi", (double)uvi);
            if (startup != 0) m.Add("startup", startup);
            return One(m.Add("flags", flags).Add("mic", "CRC"));
        }
    }
}
