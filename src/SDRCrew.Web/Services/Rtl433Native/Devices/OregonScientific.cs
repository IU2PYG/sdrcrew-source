using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Port of oregon_scientific.c of rtl_433 (Helge Weissig, Denis Bodor, Tommy Vestermark, Karl Lattimer, deennoo, pclov3r, onlinux, Pasquale Fiorillo; GPL-2.0-or-later).
    // Protocol notes: http://wmrx00.sourceforge.net/Arduino/OregonScientific-RF-Protocols.pdf
    public static partial class Rtl433Devices
    {
        private static void AddOregon(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Oregon Scientific Weather Sensor", Modulation = Modulation.OokManchesterZeroBit, Short = 440, Long = 0, Reset = 2400, Decode = OregonDecode });
        }

        private static byte ReflectNibbles(byte x) => (byte)((((x & 0x80) >> 3) | ((x & 0x40) >> 1) | ((x & 0x20) << 1) | ((x & 0x10) << 3)) | (((x & 0x08) >> 3) | ((x & 0x04) >> 1) | ((x & 0x02) << 1) | ((x & 0x01) << 3)));
        private static void ReflectNibbles(byte[] m, int n) { for (var i = 0; i < n; i++) m[i] = ReflectNibbles(m[i]); }

        private static float OsTemperature(byte[] m)
        {
            var t = (((m[5] >> 4) * 100) + ((m[4] & 0x0F) * 10) + ((m[4] >> 4) & 0x0F)) / 10.0f;
            t += (m[5] & 0x07) * 100.0f;
            if ((m[5] & 0x08) != 0) t = -t;
            return t;
        }
        private static float OsRainRate(byte[] m) => (((m[5] & 0x0F) * 1000) + ((m[5] >> 4) * 100) + ((m[4] & 0x0F) * 10) + (m[4] >> 4)) / 100.0f;
        private static float OsTotalRain(byte[] m) =>
            (m[8] & 0x0F) * 100.0f + ((m[8] >> 4) & 0x0F) * 10.0f + (m[7] & 0x0F) + ((m[7] >> 4) & 0x0F) / 10.0f + (m[6] & 0x0F) / 100.0f + ((m[6] >> 4) & 0x0F) / 1000.0f;
        private static int OsHumidity(byte[] m) => ((m[6] & 0x0F) * 10) + (m[6] >> 4);
        private static int OsUv(byte[] m) => ((m[4] & 0x0F) * 10) + (m[4] >> 4);

        private static bool OsChecksumOk(byte[] msg, int idx)
        {
            uint sum = 0, checksum;
            for (var i = 0; i < idx - 1; i += 2) { var v = msg[i >> 1]; sum += (uint)((v >> 4) + (v & 0x0F)); }
            if ((idx & 1) != 0) { sum += (uint)(msg[idx >> 1] >> 4); checksum = (uint)((msg[idx >> 1] & 0x0F) | (msg[(idx + 1) >> 1] & 0xF0)); }
            else checksum = (uint)((msg[idx >> 1] >> 4) | ((msg[idx >> 1] & 0x0F) << 4));
            sum &= 0xFF;
            return sum == checksum;
        }
        private static bool OsV2Valid(byte[] msg, int expected, int msgBits, int nibbles) => expected == msgBits && OsChecksumOk(msg, nibbles);

        private static List<Rtl433Message> OregonDecode(BitBuffer bb)
        {
            var r = OregonV21(bb);
            if (r.Count == 0) r = OregonV3(bb);
            return r;
        }

        private static List<Rtl433Message> OregonV21(BitBuffer bitbuffer)
        {
            var b = bitbuffer.Bb[0];
            if ((b[1] != 0x55 || b[2] != 0x55) && (b[1] != 0xAA || b[2] != 0xAA)) return None;
            var data = new BitBuffer(); var msg = data.Bb[0];
            var sync = ((uint)b[3] << 24) | ((uint)b[4] << 16) | ((uint)b[5] << 8) | b[6];
            for (var pi = 0; pi < 8; pi++)
            {
                var mask = 0xFFFF0000u >> pi; var pattern = 0x55990000u >> pi; var pattern2 = 0xAA990000u >> pi;
                if ((sync & mask) != pattern && (sync & mask) != pattern2) continue;
                bitbuffer.ManchesterDecode(0, pi + 40, data, 173);
                ReflectNibbles(data.Bb[0], (data.BitsPerRow[0] + 7) / 8);
                break;
            }
            var msgBits = data.BitsPerRow[0];
            var sensorId = (msg[0] << 8) | msg[1]; var channel = (msg[2] >> 4) & 0x0F; var deviceId = (msg[2] & 0x0F) | (msg[3] & 0xF0); var batteryLow = (msg[3] >> 2) & 0x01;
            Rtl433Message Base(string model) => Msg(model).Add("id", deviceId).Add("channel", channel).Add("battery_ok", batteryLow == 0 ? 1 : 0);
            Rtl433Message Mic(Rtl433Message m) => m.Add("mic", "CHECKSUM");

            if (sensorId == 0x1D20 || sensorId == 0x1D30)
            {
                if (!OsV2Valid(msg, 68, msgBits, 15) && !OsV2Valid(msg, 76, msgBits, 15)) return None;
                var model = sensorId == 0x1D30 ? "Oregon-THGR968" : msgBits == 76 ? "Oregon-THGR122N" : "Oregon-THGR228N";
                return One(Mic(Base(model).Add("temperature_C", (double)OsTemperature(msg)).Add("humidity", OsHumidity(msg))));
            }
            if (sensorId == 0x3D00)
            {
                if (!OsV2Valid(msg, 94, msgBits, 17)) return None;
                float quadrant = (msg[4] & 0x0F) * 10 + ((msg[4] >> 4) & 0x0F) * 1 + ((msg[5] >> 4) & 0x0F) * 100;
                var avg = ((msg[7] >> 4) & 0x0F) / 10.0f + (msg[7] & 0x0F) * 1.0f + ((msg[8] >> 4) & 0x0F) / 10.0f;
                var gust = (msg[5] & 0x0F) / 10.0f + ((msg[6] >> 4) & 0x0F) * 1.0f + (msg[6] & 0x0F) / 10.0f;
                return One(Mic(Base("Oregon-WGR968").Add("wind_max_m_s", (double)gust).Add("wind_avg_m_s", (double)avg).Add("wind_dir_deg", (double)quadrant)));
            }
            if (sensorId == 0x5D60)
            {
                if (!OsV2Valid(msg, 92, msgBits, 19)) return None;
                float pressure = ((msg[7] & 0x0F) | (msg[8] & 0xF0)) + 856;
                return One(Mic(Base("Oregon-BHTR968").Add("temperature_C", (double)OsTemperature(msg)).Add("humidity", OsHumidity(msg)).Add("pressure_hPa", (double)pressure)));
            }
            if (sensorId == 0x5D50)
            {
                if (!OsV2Valid(msg, 84, msgBits, 19)) return None;
                float pressure = ((msg[7] & 0x0F) | (msg[8] & 0xF0)) + 795;
                return One(Mic(Base("Oregon-BTHR918").Add("temperature_C", (double)OsTemperature(msg)).Add("humidity", OsHumidity(msg)).Add("pressure_hPa", (double)pressure)));
            }
            if (sensorId == 0x2D10)
            {
                if (!OsV2Valid(msg, 80, msgBits, 16)) return None;
                var rate = ((msg[4] & 0x0F) * 100 + (msg[4] >> 4) * 10 + ((msg[5] >> 4) & 0x0F)) / 10.0f;
                var total = ((msg[7] & 0xF) * 10000 + (msg[7] >> 4) * 1000 + (msg[6] & 0xF) * 100 + (msg[6] >> 4) * 10 + (msg[5] & 0xF)) / 10.0f;
                return One(Mic(Base("Oregon-RGR968").Add("rain_rate_mm_h", (double)rate).Add("rain_mm", (double)total)));
            }
            if ((sensorId == 0xEC40 || sensorId == 0xEC41) && msgBits == 76)
            {
                if (!OsV2Valid(msg, 76, msgBits, 12)) return None;
                return One(Mic(Base(sensorId == 0xEC40 ? "Oregon-THR228N" : "Oregon-AWR129").Add("temperature_C", (double)OsTemperature(msg))));
            }
            if (sensorId == 0xEC40 && msgBits == 64)
            {
                if (!OsV2Valid(msg, 64, msgBits, 12)) return None;
                if (((msg[5] >> 4) & 0x0F) > 9 || (msg[4] & 0x0F) > 9 || ((msg[4] >> 4) & 0x0F) > 9) return None;
                var t = OsTemperature(msg); if (t > 70 || t < -50) return None;
                return One(Mic(Base("Oregon-THN132N").Add("temperature_C", (double)t)));
            }
            if ((sensorId & 0x0FFF) == 0x0CC3 && msgBits == 80)
            {
                if (!OsV2Valid(msg, 80, msgBits, 15)) return None;
                return One(Mic(Base("Oregon-RTGN129").Add("temperature_C", (double)OsTemperature(msg)).Add("humidity", OsHumidity(msg))));
            }
            if ((sensorId == 0xDCC3 || sensorId == 0xCCC3 || sensorId == 0xBCC3 || sensorId == 0xACC3 || sensorId == 0x9CC3) && msgBits == 173)
            {
                if (!OsV2Valid(msg, 173, msgBits, 15)) return None;
                return One(Mic(Base("Oregon-RTGR328N").Add("temperature_C", (double)OsTemperature(msg)).Add("humidity", OsHumidity(msg))));
            }
            if (sensorId == 0x8CE3 || sensorId == 0x8AE3)
            {
                if (!OsV2Valid(msg, 100, msgBits, 21)) return None;
                var year = ((msg[9] & 0x0F) * 10) + ((msg[9] & 0xF0) >> 4) + 2000; var month = (msg[8] & 0xF0) >> 4;
                var day = ((msg[7] & 0x0F) * 10) + ((msg[7] & 0xF0) >> 4); var hours = ((msg[6] & 0x0F) * 10) + ((msg[6] & 0xF0) >> 4);
                var minutes = ((msg[5] & 0x0F) * 10) + ((msg[5] & 0xF0) >> 4); var seconds = ((msg[4] & 0x0F) * 10) + ((msg[4] & 0xF0) >> 4);
                var clock = $"{year:D4}-{month:D2}-{day:D2}T{hours:D2}:{minutes:D2}:{seconds:D2}";
                return One(Mic(Base("Oregon-RTGR328N").Add("radio_clock", clock)));
            }
            if ((sensorId & 0x0FFF) == 0x0CC3)
            {
                if (msgBits == 76 && OsV2Valid(msg, 76, msgBits, 15))
                    return One(Mic(Base("Oregon-RTGN318").Add("temperature_C", (double)OsTemperature(msg)).Add("humidity", OsHumidity(msg))));
                return None;
            }
            if (sensorId == 0xCC43 || (sensorId & 0x0FFF) == 0x0CD3)
            {
                if (OsV2Valid(msg, 68, msgBits, 12)) return One(Mic(Base(sensorId == 0xCC43 ? "Oregon-THN129" : "Oregon-RTHN129").Add("temperature_C", (double)OsTemperature(msg))));
                return None;
            }
            if (sensorId == 0x5D53)
            {
                if (!OsV2Valid(msg, 92, msgBits, 19)) return None;
                float pressure = ((msg[7] & 0x0F) | (msg[8] & 0xF0)) * 2 + (msg[8] & 0x01) + 600;
                return One(Mic(Base("Oregon-BTHGN129").Add("temperature_C", (double)OsTemperature(msg)).Add("humidity", OsHumidity(msg)).Add("pressure_hPa", (double)pressure)));
            }
            if (sensorId == 0xEC70 && msgBits == 148)
            {
                if (!OsV2Valid(msg, 148, msgBits, 12)) return None;
                if (((msg[4] >> 4) & 0x0F) > 9 || (msg[4] & 0x0F) > 9) return None;
                var uv = OsUv(msg); if (uv < 0 || uv > 25) return None;
                return One(Mic(Msg("Oregon-UVR128").Add("id", deviceId).Add("uvi", (double)uv).Add("battery_ok", batteryLow == 0 ? 1 : 0)));
            }
            if (sensorId == 0xCC23)
            {
                if (!OsV2Valid(msg, 173, msgBits, 15)) return None;
                return One(Mic(Base("Oregon-THGR328N").Add("temperature_C", (double)OsTemperature(msg)).Add("humidity", OsHumidity(msg))));
            }
            return None;
        }

        private static byte SwapNibbles(byte b) => (byte)(((b & 0xF) << 4) | (b >> 4));
        private static bool BcdOk(byte[] m, params int[] bytes) { foreach (var i in bytes) if ((m[i] & 0x0F) > 9 || ((m[i] >> 4) & 0x0F) > 9) return false; return true; }

        private static List<Rtl433Message> OregonV3(BitBuffer bitbuffer)
        {
            var b = bitbuffer.Bb[0];
            if ((((b[0] & 0xF) != 0x0F) || b[1] != 0xFF || (b[2] & 0xC0) != 0xC0) && (((b[0] & 0xF) != 0x00) || b[1] != 0x00 || (b[2] & 0xC0) != 0x00)) return None;
            const int Expected = 44; var msg = new byte[Expected + 2]; var msgPos = 0; var msgLen = 0;
            var rowBits = bitbuffer.BitsPerRow[0];
            var osPos = bitbuffer.Search(0, 0, new byte[] { 0x00, 0x05 }, 16) + 16;
            var cm180Pos = bitbuffer.Search(0, 0, new byte[] { 0x00, 0x46 }, 16) + 8;
            var cm180iPos = bitbuffer.Search(0, 0, new byte[] { 0x00, 0x4A }, 16) + 8;
            var cm130Pos = bitbuffer.Search(0, 0, new byte[] { 0x00, 0x00, 0x00, 0x60 }, 32) + 24;
            var altPos = bitbuffer.Search(0, 0, new byte[] { 0xFF, 0xF5 }, 16) + 16;
            if (rowBits - osPos >= 7 * 8) { msgPos = osPos; msgLen = rowBits - osPos; }
            else if (rowBits - cm180Pos >= 52) { msgPos = cm180Pos; msgLen = rowBits - cm180Pos; }
            else if (rowBits - cm180iPos >= 84) { msgPos = cm180iPos; msgLen = rowBits - cm180iPos; }
            else if (rowBits - cm130Pos >= 96) { msgPos = cm130Pos; msgLen = rowBits - cm130Pos; }
            else if (rowBits - altPos >= 7 * 8) { msgPos = altPos; msgLen = rowBits - altPos; }
            if (msgLen == 0 || msgLen > Expected * 8) return None;
            bitbuffer.ExtractBytes(0, msgPos, msg, msgLen);
            ReflectNibbles(msg, (msgLen + 7) / 8);
            var sensorId = (msg[0] << 8) | msg[1]; var channel = (msg[2] >> 4) & 0x0F; var deviceId = (msg[2] & 0x0F) | (msg[3] & 0xF0); var batteryLow = (msg[3] >> 2) & 0x01;
            Rtl433Message Base(string model) => Msg(model).Add("id", deviceId).Add("channel", channel).Add("battery_ok", batteryLow == 0 ? 1 : 0);

            if ((sensorId & 0xF0FF) == 0xF024 || sensorId == 0xF8B4)
            {
                if (!OsChecksumOk(msg, 15)) return None;
                if (((msg[5] >> 4) & 0x0F) > 9 || (msg[4] & 0x0F) > 9 || ((msg[4] >> 4) & 0x0F) > 9 || (msg[6] & 0x0F) > 9 || ((msg[6] >> 4) & 0x0F) > 9) return None;
                var t = OsTemperature(msg); var h = OsHumidity(msg); if (t > 70 || t < -50) return None;
                var button = msg[0] & 1;
                var m = Msg("Oregon-THGR810").Add("id", deviceId).Add("channel", channel);
                if (button != 0) m.Add("button", button);
                return One(m.Add("battery_ok", batteryLow == 0 ? 1 : 0).Add("temperature_C", (double)t).Add("humidity", h).Add("mic", "CHECKSUM"));
            }
            if (sensorId == 0xC844)
            {
                if (!OsChecksumOk(msg, 12)) return None;
                return One(Base("Oregon-THN802").Add("temperature_C", (double)OsTemperature(msg)).Add("mic", "CHECKSUM"));
            }
            if (sensorId == 0xD874)
            {
                if (!OsChecksumOk(msg, 13)) return None;
                return One(Base("Oregon-UV800").Add("uvi", (double)OsUv(msg)).Add("mic", "CHECKSUM"));
            }
            if (sensorId == 0x2914)
            {
                if (!OsChecksumOk(msg, 18)) return None;
                if (!BcdOk(msg, 8, 7, 6, 5, 4)) return None;
                return One(Base("Oregon-PCR800").Add("rain_rate_in_h", (double)OsRainRate(msg)).Add("rain_in", (double)OsTotalRain(msg)).Add("mic", "CHECKSUM"));
            }
            if (sensorId == 0x2D14)
            {
                if (!OsChecksumOk(msg, 18)) return None;
                return One(Base("Oregon-PCR800a").Add("rain_rate_in_h", (double)OsRainRate(msg)).Add("rain_in", (double)OsTotalRain(msg)).Add("mic", "CHECKSUM"));
            }
            if (sensorId == 0x1984 || sensorId == 0x1994)
            {
                if (!OsChecksumOk(msg, 17)) return None;
                if ((msg[5] & 0x0F) > 9 || ((msg[6] >> 4) & 0x0F) > 9 || (msg[6] & 0x0F) > 9 || ((msg[7] >> 4) & 0x0F) > 9 || (msg[7] & 0x0F) > 9 || ((msg[8] >> 4) & 0x0F) > 9) return None;
                var gust = (msg[5] & 0x0F) / 10.0f + ((msg[6] >> 4) & 0x0F) * 1.0f + (msg[6] & 0x0F) * 10.0f;
                var avg = ((msg[7] >> 4) & 0x0F) / 10.0f + (msg[7] & 0x0F) * 1.0f + ((msg[8] >> 4) & 0x0F) * 10.0f;
                var quadrant = ((msg[4] >> 4) & 0x0F) * 22.5f;
                if (gust < 0 || gust > 56 || avg < 0 || avg > 56) return None;
                return One(Base("Oregon-WGR800").Add("wind_max_m_s", (double)gust).Add("wind_avg_m_s", (double)avg).Add("wind_dir_deg", (double)quadrant).Add("mic", "CHECKSUM"));
            }
            if (msg[0] >= 0x20 && msg[0] <= 0x24)      // Owl CM160
            {
                msg[0] = (byte)(msg[0] & 0x0F);
                if (!OsChecksumOk(msg, 22)) return None;
                var id = msg[1] & 0x0F;
                var currentAmps = (uint)(SwapNibbles(msg[3]) | ((msg[4] >> 4) << 8)); var watts = currentAmps * 0.07 * 230;
                double totalAmps = ((ulong)SwapNibbles(msg[10]) << 36) | ((ulong)SwapNibbles(msg[9]) << 28) | ((ulong)SwapNibbles(msg[8]) << 20) | ((ulong)SwapNibbles(msg[7]) << 12) | ((ulong)SwapNibbles(msg[6]) << 4) | (uint)(msg[5] & 0xF);
                var kwh = totalAmps * 230.0 / 3600.0 / 1000.0 * 1.12;
                return One(Msg("Oregon-CM160").Add("id", id).Add("power_W", watts).Add("energy_kWh", kwh).Add("mic", "CHECKSUM"));
            }
            if (msg[0] == 0x26)                        // Owl CM180
            {
                msg[0] = (byte)(msg[0] & 0x0F);
                if (!OsChecksumOk(msg, 23)) return None;
                for (var k = 0; k < Expected; k++) msg[k] = (byte)(((msg[k] & 0xF0) >> 4) | ((msg[k] & 0x0F) << 4));
                var seq = msg[1] & 0x0F; var id = (msg[2] << 8) | (msg[1] & 0xF0); var batt = msg[3] & 1;
                var power = (uint)(((msg[4] << 8) | (msg[3] & 0xF0)) * 1.00625f);
                ulong total = 0; if ((msg[1] & 0x0F) == 0) total = ((ulong)msg[10] << 40) + ((ulong)msg[9] << 32) + ((ulong)msg[8] << 24) + ((ulong)msg[7] << 16) + ((ulong)msg[6] << 8) + msg[5];
                var m = Msg("Oregon-CM180").Add("id", id).Add("battery_ok", batt == 0 ? 1 : 0).Add("power_W", (int)power);
                if (total != 0) m.Add("energy_kWh", (double)(total / 3600.0f / 1000.0f));
                return One(m.Add("sequence", seq).Add("mic", "CHECKSUM"));
            }
            if (msg[0] == 0x25)                        // Owl CM180i
            {
                msg[0] = (byte)(msg[0] & 0x0F);
                for (var k = 0; k < Expected; k++) msg[k] = (byte)(((msg[k] & 0xF0) >> 4) | ((msg[k] & 0x0F) << 4));
                var seq = msg[1] & 0x0F; var id = (msg[2] << 8) | (msg[1] & 0xF0); var batt = (msg[3] & 0x40) != 0 ? 1 : 0;
                uint P(int o) => (uint)(((msg[4 + o * 2] << 8) | (msg[3 + o * 2] & 0xF0)) * 1.00625f);
                ulong total = 0;
                if (msgLen >= 140 && (msg[1] & 0x0F) == 0) total = ((ulong)msg[14] << 40) | ((ulong)msg[13] << 32) | ((ulong)msg[12] << 24) | ((ulong)msg[11] << 16) | ((ulong)msg[10] << 8) | msg[9];
                var m = Msg("Oregon-CM180i").Add("id", id).Add("battery_ok", batt == 0 ? 1 : 0).Add("power1_W", (int)P(0)).Add("power2_W", (int)P(1)).Add("power3_W", (int)P(2));
                if (total != 0) m.Add("energy_kWh", (double)(total / 3600.0f / 1000.0f));
                return One(m.Add("sequence", seq));
            }
            if (msg[0] == 0x60)                        // Owl CM130
            {
                var tmp = new byte[10]; Array.Copy(msg, 1, tmp, 0, 10);
                if (BitUtil.Crc8(tmp, 10, 0x07, 0x00) != SwapNibbles(msg[11])) return None;
                for (var k = 0; k < 12; k++) msg[k] = SwapNibbles(msg[k]);
                var id = msg[2]; var power = ((msg[4] << 8) | msg[3]) * 16;
                var cnt = (uint)msg[6] | ((uint)msg[7] << 8) | ((uint)msg[8] << 16) | ((uint)msg[9] << 24);
                return One(Msg("Oregon-CM130").Add("id", id).Add("power_W", power).Add("energy_kWh", (double)(cnt / 8192.0f)).Add("mic", "CRC"));
            }
            return None;
        }
    }
}
