using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of fineoffset_wh1080.c, fineoffset_wh1050.c and fineoffset_wh52.c of rtl_433 (GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddFineOffset2(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Fine Offset WH1080/WH3080", Modulation = Modulation.OokPwm, Short = 544, Long = 1524, Reset = 2800, Decode = bb => Wh1080(bb, false) });
            l.Add(new DeviceDef { Name = "Fine Offset WH1080/WH3080 (FSK)", Modulation = Modulation.FskPcm, Short = 58, Long = 58, Reset = 5800, Decode = bb => Wh1080(bb, true) });
            l.Add(new DeviceDef { Name = "Fine Offset WH1050", Modulation = Modulation.OokPwm, Short = 544, Long = 1524, Reset = 10520, Decode = Wh1050 });
            l.Add(new DeviceDef { Name = "TFA 30.3151", Modulation = Modulation.FskPcm, Short = 60, Long = 60, Reset = 2500, Decode = Wh1050 });
            l.Add(new DeviceDef { Name = "Fine Offset WH52", Modulation = Modulation.FskPcm, Short = 58, Long = 58, Reset = 5000, Decode = Wh52 });
        }

        private static readonly int[] WindDirDegr = { 0, 23, 45, 68, 90, 113, 135, 158, 180, 203, 225, 248, 270, 293, 315, 338 };
        private static string Clock(int year, int month, int day, int h, int m, int s) => $"{year:D4}-{month:D2}-{day:D2}T{h:D2}:{m:D2}:{s:D2}";

        private static List<Rtl433Message> Wh1080(BitBuffer bb, bool fsk)
        {
            if (bb.NumRows != 1) return None;
            byte[] br; var bbuf = new byte[13]; int preamble; var sensMsg = 10; const int Epb = 8, Spb = 7;
            if (fsk)
            {
                var bitOffset = bb.Search(0, 0, FoPreamble, 24) + 24;
                if (bitOffset + 11 * 8 > bb.BitsPerRow[0]) return None;
                bb.ExtractBytes(0, bitOffset - 8, bbuf, 11 * 8); br = bbuf; br[0] = 0xFF; preamble = Epb;
            }
            else if (bb.BitsPerRow[0] >= 88 && bb.BitsPerRow[0] < 100) { preamble = Epb; sensMsg = 10; br = bb.Bb[0]; }
            else if (bb.BitsPerRow[0] == 87) { preamble = Spb; sensMsg = 10; var t = new byte[12]; bb.ExtractBytes(0, 7, t, 10 * 8); Array.Copy(t, 0, bbuf, 1, 10); bbuf[0] = (byte)((bb.Bb[0][0] >> 1) | 0x80); br = bbuf; }
            else if (bb.BitsPerRow[0] == 64) { preamble = Epb; sensMsg = 7; br = bb.Bb[0]; }
            else if (bb.BitsPerRow[0] == 63) { preamble = Spb; sensMsg = 7; var t = new byte[12]; bb.ExtractBytes(0, 7, t, 7 * 8); Array.Copy(t, 0, bbuf, 1, 7); bbuf[0] = (byte)((bb.Bb[0][0] >> 1) | 0x80); br = bbuf; }
            else return None;
            if (br[0] != 0xFF) return None;
            if (BitUtil.Crc8(br, sensMsg == 10 ? 11 : 8, 0x31, 0xFF) != 0) return None;
            int msgType;
            if ((br[1] >> 4) == 0x0A) msgType = 0; else if ((br[1] >> 4) == 0x0B) msgType = 1; else if ((br[1] >> 4) == 0x07) msgType = 2; else return None;
            float temperature;
            if (!fsk) { var raw = ((br[2] & 0x03) << 8) | br[3]; temperature = (raw - 400) * 0.1f; }
            else { var raw = ((br[2] & 0x0F) << 8) | br[3]; if ((raw & 0x800) != 0) { raw &= 0x7FF; raw = -raw; } temperature = raw * 0.1f; }
            var humidity = br[4]; var dir = WindDirDegr[br[9] & 0x0F]; var speed = (br[5] * 0.34f) * 3.6f; var gust = (br[6] * 0.34f) * 3.6f;
            var rainRaw = ((br[7] & 0x0F) << 8) | br[8]; var rain = rainRaw * 0.3f; var deviceId = ((br[1] << 4) & 0xF0) | (br[2] >> 4); var batteryLow = (br[9] >> 4) == 1;
            var uvSensorId = deviceId; var uvOk = br[3] == 85; var uvIndex = br[2] & 0x0F;
            var light = (br[4] << 16) | (br[5] << 8) | br[6]; var lux = light * 0.1; var wm = preamble == Spb ? light / 1265.8f : light / 6830.0f;
            var signalDcf = (br[2] & 0x0F) == 10;
            var hours = ((br[3] & 0x30) >> 4) * 10 + (br[3] & 0x0F); var minutes = ((br[4] & 0xF0) >> 4) * 10 + (br[4] & 0x0F); var seconds = ((br[5] & 0xF0) >> 4) * 10 + (br[5] & 0x0F);
            var year = ((br[6] & 0xF0) >> 4) * 10 + (br[6] & 0x0F) + 2000; var month = ((br[7] & 0x10) >> 4) * 10 + (br[7] & 0x0F); var day = ((br[8] & 0xF0) >> 4) * 10 + (br[8] & 0x0F);
            Rtl433Message m;
            if (msgType == 0) m = Msg("Fineoffset-WHx080").Add("subtype", msgType).Add("id", deviceId).Add("battery_ok", batteryLow ? 0 : 1).Add("temperature_C", (double)temperature).Add("humidity", (int)humidity).Add("wind_dir_deg", dir).Add("wind_avg_km_h", (double)speed).Add("wind_max_km_h", (double)gust).Add("rain_mm", (double)rain).Add("mic", "CRC");
            else if (msgType == 1) m = Msg("Fineoffset-WHx080").Add("subtype", msgType).Add("id", deviceId).Add("signal", signalDcf ? "DCF77" : "WWVB/MSF").Add("radio_clock", Clock(year, month, day, hours, minutes, seconds)).Add("mic", "CRC");
            else m = Msg("Fineoffset-WHx080").Add("subtype", msgType).Add("uv_sensor_id", uvSensorId).Add("uv_status", uvOk ? "OK" : "ERROR").Add("uv_index", uvIndex).Add("lux", lux).Add("wm", (double)wm).Add("mic", "CRC");
            return One(m);
        }

        private static List<Rtl433Message> Wh1050Decode(BitBuffer bb, int bitpos, bool fsk)
        {
            var br = new byte[10]; bb.ExtractBytes(0, bitpos, br, 9 * 8);
            if (BitUtil.Crc8(br, 9, 0x31, 0x00) != 0) return None;
            var msgType = br[0] >> 4; var model = fsk ? "TFA-303151" : "Fineoffset-WH1050";
            var deviceId = ((br[0] << 4) & 0xF0) | (br[1] >> 4); var batteryLow = br[1] & 0x04;
            if (msgType == 5)
            {
                var tempSign = (br[1] & 0x08) >> 3; var tempRaw = ((br[1] & 0x03) << 8) | br[2]; var rainRaw = (br[6] << 8) | br[7]; float temperature, rain;
                if (!fsk) { temperature = (tempRaw - 400) * 0.1f; rain = rainRaw * 0.3f; }
                else { temperature = tempRaw * 0.1f; rain = rainRaw * 0.5f; if (tempSign != 0) temperature = -temperature; }
                var humidity = br[3]; var speed = (br[4] * 0.34f) * 3.6f; var gust = (br[5] * 0.34f) * 3.6f;
                return One(Msg(model).Add("id", deviceId.ToString("X2")).Add("msg_type", msgType).Add("battery_ok", batteryLow != 0 ? 0 : 1).Add("temperature_C", (double)temperature).Add("humidity", (int)humidity).Add("wind_avg_km_h", (double)speed).Add("wind_max_km_h", (double)gust).Add("rain_mm", (double)rain).Add("mic", "CRC"));
            }
            if (msgType == 6)
            {
                var hours = ((br[2] & 0x30) >> 4) * 10 + (br[2] & 0x0F); var minutes = ((br[3] & 0xF0) >> 4) * 10 + (br[3] & 0x0F); var seconds = ((br[4] & 0xF0) >> 4) * 10 + (br[4] & 0x0F);
                var year = ((br[5] & 0xF0) >> 4) * 10 + (br[5] & 0x0F) + 2000; var month = ((br[6] & 0x10) >> 4) * 10 + (br[6] & 0x0F); var day = ((br[7] & 0xF0) >> 4) * 10 + (br[7] & 0x0F);
                return One(Msg(model).Add("id", deviceId.ToString("X2")).Add("msg_type", msgType).Add("battery_ok", batteryLow != 0 ? 0 : 1).Add("radio_clock", Clock(year, month, day, hours, minutes, seconds)).Add("mic", "CRC"));
            }
            return None;
        }

        private static List<Rtl433Message> Wh1050(BitBuffer bb)
        {
            var o = new List<Rtl433Message>();
            if (bb.NumRows != 1) return o;
            var bits = bb.BitsPerRow[0]; var pre = bb.Bb[0][0];
            if (bits == 79 && pre == 0xFE) o.AddRange(Wh1050Decode(bb, 7, false));
            else if (bits == 80 && pre == 0xFF) o.AddRange(Wh1050Decode(bb, 8, false));
            else if (bits > 112 && bits < 760)
            {
                var bitpos = 0;
                while ((bitpos = bb.Search(0, bitpos, FoPreamble, 24)) + 72 <= bb.BitsPerRow[0]) { o.AddRange(Wh1050Decode(bb, bitpos + 24, true)); bitpos += 123; }
            }
            return o;
        }

        private static List<Rtl433Message> Wh52(BitBuffer bb)
        {
            if (bb.BitsPerRow[0] < 200) return None;
            var bitOffset = bb.Search(0, 0, FoPreamble, 24) + 24;
            if (bitOffset + 24 * 8 > bb.BitsPerRow[0]) return None;
            var b = new byte[26]; bb.ExtractBytes(0, bitOffset, b, 24 * 8);
            if (b[0] != 0xA2) return None;
            if ((BitUtil.AddBytes(b, 23) & 0xFF) != b[23]) return None;
            if (BitUtil.Crc8(b, 22, 0x31, 0) != b[22]) return None;
            var id = $"{b[1]:x2}{b[2]:x2}{b[3]:x2}"; var boost = (b[4] & 0xE0) >> 5; var tempRaw = ((b[4] & 0x1F) << 8) | b[5]; var tempC = tempRaw * 0.1f - 40.0f;
            var moisture = b[6]; var ecRaw = ((b[8] & 0x0F) << 16) | (b[9] << 8) | b[10]; var ec = ecRaw / 25.6f; var mv = b[20] * 20;
            var lvl = (mv - 1300) * (1.0f / 300.0f); if (lvl < 0.0f) lvl = 0.0f; if (lvl > 1.0f) lvl = 1.0f;
            return One(Msg("Fineoffset-WH52").Add("id", id).Add("temperature_C", (double)tempC).Add("moisture", (int)moisture).Add("conductivity_uS_cm", (double)ec).Add("battery_ok", (double)lvl).Add("battery_mV", mv).Add("boost", boost).Add("mic", "CRC"));
        }
    }
}
