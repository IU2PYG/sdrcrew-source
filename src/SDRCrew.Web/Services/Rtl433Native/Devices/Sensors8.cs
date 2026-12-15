using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of alecto.c (AlectoV1) and lacrosse_ws7000.c of rtl_433 (GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddSensors8(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "AlectoV1 Weather Sensor", Modulation = Modulation.OokPpm, Short = 2000, Long = 4000, Gap = 7000, Reset = 10000, Decode = AlectoV1 });
            l.Add(new DeviceDef { Name = "LaCrosse/ELV/Conrad WS7000/WS2500", Modulation = Modulation.OokPwm, Short = 400, Long = 800, Reset = 1100, Decode = LaCrosseWs7000 });
        }

        private static bool AlectoChecksum(byte[] b)
        {
            var csum = 0;
            for (var i = 0; i < 4; i++) { var tmp = BitUtil.Reverse8(b[i]); csum += (tmp & 0xF) + ((tmp & 0xF0) >> 4); }
            csum = (b[1] & 0x7F) == 0x6C ? csum + 0x7 : 0xF - csum;
            csum = BitUtil.Reverse8((csum & 0xF) << 4);
            return csum == (b[4] >> 4);
        }

        private static int BcdDecode8(int x) => ((x & 0xF0) >> 4) * 10 + (x & 0x0F);

        private static List<Rtl433Message> AlectoV1(BitBuffer bitbuffer)
        {
            var bb = bitbuffer.Bb; var b = bb[1]; var bits = bitbuffer.BitsPerRow[1];
            if (bits != 36) return None;
            if (bb[1][0] != bb[5][0] || bb[2][0] != bb[6][0] || (bb[1][4] & 0xF) != 0 || (bb[5][4] & 0xF) != 0 || bb[5][0] == 0 || bb[5][1] == 0) return None;
            if (!AlectoChecksum(bb[1]) || !AlectoChecksum(bb[5])) return None;
            var low = (b[1] & 0x80) >> 7; var msgType = (b[1] & 0x60) >> 5; var msgRain = (b[1] & 0x0F) == 0x0C; var channel = (b[0] & 0xC) >> 2; int sensorId = BitUtil.Reverse8(b[0]);
            if (msgType == 0x3 && !msgRain)
            {
                var skip = -1;
                if ((b[1] & 0xE) == 0x8 && b[2] == 0) skip = 0; else if ((b[1] & 0xE) == 0xE) skip = 4;
                if (skip >= 0)
                {
                    double speed = BitUtil.Reverse8(bb[1 + skip][3]); double gust = BitUtil.Reverse8(bb[5 + skip][3]);
                    var direction = (BitUtil.Reverse8(bb[5 + skip][2]) << 1) | (bb[5 + skip][1] & 0x1);
                    return One(Msg("AlectoV1-Wind").Add("id", sensorId).Add("channel", channel).Add("battery_ok", low == 0 ? 1 : 0).Add("wind_avg_m_s", speed * 0.2f).Add("wind_max_m_s", gust * 0.2f).Add("wind_dir_deg", direction).Add("mic", "CHECKSUM"));
                }
            }
            else if (msgType == 0x3 && msgRain)
            {
                double rain = ((BitUtil.Reverse8(b[3]) << 8) | BitUtil.Reverse8(b[2])) * 0.25f;
                return One(Msg("AlectoV1-Rain").Add("id", sensorId).Add("channel", channel).Add("battery_ok", low == 0 ? 1 : 0).Add("rain_mm", rain).Add("mic", "CHECKSUM"));
            }
            else if (msgType != 0x3 && bb[2][0] == bb[3][0] && bb[3][0] == bb[4][0] && bb[4][0] == bb[5][0] && bb[5][0] == bb[6][0] && (bb[3][4] & 0xF) == 0 && (bb[5][4] & 0xF) == 0)
            {
                var tempRaw = (short)((BitUtil.Reverse8(b[1]) & 0xF0) | (BitUtil.Reverse8(b[2]) << 8)); var tempC = (tempRaw >> 4) * 0.1f; var humidity = BcdDecode8(BitUtil.Reverse8(b[3]));
                if (humidity > 100) return None;
                return One(Msg("AlectoV1-Temperature").Add("id", sensorId).Add("channel", channel).Add("battery_ok", low == 0 ? 1 : 0).Add("temperature_C", (double)tempC).Add("humidity", humidity).Add("mic", "CHECKSUM"));
            }
            return None;
        }

        private static List<Rtl433Message> LaCrosseWs7000(BitBuffer bb)
        {
            var pre = new byte[] { 0x01 }; int[] dataSize = { 3, 6, 3, 6, 10, 7 }; var b = new byte[16];
            var start = bb.Search(0, 0, pre, 8) + 8;
            if (start >= bb.BitsPerRow[0]) return None;
            var maxBits = Math.Min(14 * 5, bb.BitsPerRow[0] - start);
            // nibbles with a stuffing bit (4b1s): every 5 bits are 4 data bits and a 1
            var len = 0; var off = start; var nb = maxBits;
            while (nb >= 5)
            {
                var bits = (bb.Bb[0][off / 8] << 8) | bb.Bb[0][off / 8 + 1]; bits >>= 11 - (off % 8);
                if ((bits & 1) != 1) break;
                b[len++] = (byte)((bits >> 1) & 0xF); off += 5; nb -= 5;
            }
            if (len < 7) return None;
            ReflectNibbles(b, len);
            int type = b[0]; var addr = b[1] & 0x7; var id = (type << 4) | addr;
            if (type > 5) return None;
            if (len < dataSize[type]) return None;
            if (BitUtil.XorBytes(b, len - 1) != 0) return None;
            if (((BitUtil.AddBytes(b, len - 1) + 5) & 0xF) != b[len - 1]) return None;
            Rtl433Message M(string model) => Msg(model).Add("id", id).Add("channel", addr);
            if (type == 0) { var sign = (b[1] & 0x8) != 0 ? -1 : 1; var t = ((b[4] * 10) + b[3] + (b[2] * 0.1f)) * sign; return One(M("LaCrosse-WS700027").Add("temperature_C", (double)t).Add("mic", "CHECKSUM")); }
            if (type == 1) { var sign = (b[1] & 0x8) != 0 ? -1 : 1; var t = ((b[4] * 10) + b[3] + (b[2] * 0.1f)) * sign; var h = (int)((b[7] * 10) + b[6] + (b[5] * 0.1f)); return One(M("LaCrosse-WS700022").Add("temperature_C", (double)t).Add("humidity", h).Add("mic", "CHECKSUM")); }
            if (type == 2) { var rain = (b[4] << 8) | (b[3] << 4) | b[2]; return One(M("LaCrosse-WS700016").Add("rain_mm", rain * 0.3).Add("mic", "CHECKSUM")); }
            if (type == 3)
            {
                var speed = (b[4] * 10) + b[3] + (b[2] * 0.1f); var dir = ((b[7] >> 2) * 100) + (b[6] * 10) + b[5]; var dev = (b[7] & 0x3) * 22.5f;
                return One(M("LaCrosse-WS700015").Add("wind_avg_km_h", (double)speed).Add("wind_dir_deg", (double)dir).Add("wind_dev_deg", (double)dev).Add("mic", "CHECKSUM"));
            }
            if (type == 4)
            {
                var sign = (b[1] & 0x8) != 0 ? -1 : 1; var t = ((b[4] * 10) + b[3] + (b[2] * 0.1f)) * sign; var h = (int)((b[7] * 10) + b[6] + (b[5] * 0.1f)); var p = (b[10] * 100) + (b[9] * 10) + b[8] + 200;
                return One(M("LaCrosse-WS700020").Add("temperature_C", (double)t).Add("humidity", h).Add("pressure_hPa", p).Add("mic", "CHECKSUM"));
            }
            var brightness = (uint)((b[4] * 100) + (b[3] * 10) + b[2]); int exp = b[5]; var expo = (b[8] * 100) + (b[7] * 10) + b[6];
            for (var i = exp; i > 0; --i) brightness *= 10;
            return One(M("LaCrosse-WS250019").Add("light_lux", (long)brightness).Add("exposure_mins", expo).Add("mic", "CHECKSUM"));
        }
    }
}
