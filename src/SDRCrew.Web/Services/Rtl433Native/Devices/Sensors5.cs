using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of oil_watchman.c and hideki.c of rtl_433 (GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddSensors5(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Watchman Sonic / Apollo Ultrasonic / Beckett Rocket oil tank monitor", Modulation = Modulation.FskPcm, Short = 1000, Long = 1000, Reset = 4000, Decode = OilWatchman });
            l.Add(new DeviceDef { Name = "HIDEKI TS04", Modulation = Modulation.OokDmc, Short = 520, Long = 1040, Reset = 4000, Tolerance = 240, Decode = HidekiTs04 });
        }

        private static List<Rtl433Message> OilWatchman(BitBuffer bb)
        {
            var o = new List<Rtl433Message>(); var pre = new byte[] { 0xE0 }; var post = new byte[] { 0x00, 0xC0 }; var bitpos = 0;
            while ((bitpos = bb.Search(0, bitpos, pre, 6)) + 136 <= bb.BitsPerRow[0])
            {
                bitpos += 6;
                var data = new BitBuffer(); bitpos = bb.ManchesterDecode(0, bitpos, data, 64);
                if (data.BitsPerRow[0] != 64) continue;
                var b = data.Bb[0];
                if (bb.Search(0, bitpos, new[] { post[b[7] & 1] }, 2) != bitpos) continue;
                if (b[7] != BitUtil.Crc8le(b, 7, 0x31, 0)) continue;
                var unit = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3]; var flags = b[4]; var maybetemp = b[5] >> 2; var temperature = (145.0 - 5.0 * maybetemp) / 3.0;
                var depth = 0; var countdown = 0; if ((flags & 1) != 0) countdown = b[6]; else depth = ((b[5] & 3) << 8) | b[6];
                o.Add(Msg("Oil-SonicSmart").Add("id", unit.ToString("x6")).Add("flags", flags.ToString("x2")).Add("maybetemp", maybetemp).Add("temperature_C", temperature).Add("binding_countdown", countdown).Add("depth_cm", depth));
            }
            return o;
        }

        private static List<Rtl433Message> HidekiTs04(BitBuffer bb)
        {
            for (var row = 0; row < bb.NumRows; row++)
            {
                string type; var unstuffed = (bb.BitsPerRow[row] + 4) / 9;
                if (unstuffed == 14) type = "wind"; else if (unstuffed == 10) type = "ts04"; else if (unstuffed == 9) type = "rain"; else if (unstuffed == 8) type = "temp"; else continue;
                unstuffed -= 1;
                var b = bb.Bb[row]; var sync = (b[0] << 1) | (b[1] >> 7); var start = -1;
                for (var i = 0; i < 4; i++) { if (sync == 0x0D) { start = 9 - i; break; } sync >>= 1; }
                if (start < 0) continue;
                bb.Invert();
                var packet = new byte[32]; var err = false;
                for (var i = 0; i < unstuffed; i++)
                {
                    var offset = start + i * 9;
                    packet[i] = (byte)((b[offset / 8] << (offset % 8)) | (b[offset / 8 + 1] >> (8 - offset % 8)));
                    var parity = (b[offset / 8 + 1] >> (7 - offset % 8)) & 1;
                    if (parity != BitUtil.Parity8(packet[i])) { err = true; break; }
                }
                if (err) continue;
                if (BitUtil.XorBytes(packet, unstuffed - 1) != 0) continue;
                if (BitUtil.Crc8(packet, unstuffed, 0x07, 0x00) != 0) continue;
                BitUtil.ReverseBytes(packet, unstuffed);
                var pktLen = (packet[1] >> 1) & 0x1F; if (pktLen + 2 != unstuffed) continue;
                var channel = (packet[0] >> 5) & 0x0F; if (channel >= 5) channel -= 1;
                var rc = packet[0] & 0x0F;
                var temp = (packet[4] & 0x0F) * 100 + ((packet[3] & 0xF0) >> 4) * 10 + (packet[3] & 0x0F); if (((packet[4] >> 7) & 1) == 0) temp = -temp;
                var battery = (packet[4] >> 6) & 1;
                if (type == "ts04") { var humidity = ((packet[5] & 0xF0) >> 4) * 10 + (packet[5] & 0x0F); return One(Msg("Hideki-TS04").Add("id", rc).Add("channel", channel).Add("battery_ok", battery).Add("temperature_C", (double)(temp / 10.0f)).Add("humidity", humidity).Add("mic", "CRC")); }
                if (type == "wind")
                {
                    int[] wd = { 0, 15, 13, 14, 9, 10, 12, 11, 1, 2, 4, 3, 8, 7, 5, 6 }; var dir = wd[(packet[10] & 0xF0) >> 4] * 225;
                    var speed = (packet[8] & 0x0F) * 100 + (packet[7] >> 4) * 10 + (packet[7] & 0x0F); var gust = (packet[9] >> 4) * 100 + (packet[9] & 0x0F) * 10 + (packet[8] >> 4);
                    int[] ad = { 0, 1, -1, 2 }; var approach = ad[(packet[10] >> 2) & 0x03];
                    return One(Msg("Hideki-Wind").Add("id", rc).Add("channel", channel).Add("battery_ok", battery).Add("temperature_C", (double)(temp * 0.1f)).Add("wind_avg_mi_h", (double)(speed * 0.1f)).Add("wind_max_mi_h", (double)(gust * 0.1f)).Add("wind_approach", approach).Add("wind_dir_deg", (double)(dir * 0.1f)).Add("mic", "CRC"));
                }
                if (type == "temp") return One(Msg("Hideki-Temperature").Add("id", rc).Add("channel", channel).Add("battery_ok", battery).Add("temperature_C", (double)(temp * 0.1f)).Add("mic", "CRC"));
                var units = (packet[4] << 8) | packet[3]; battery = (packet[1] >> 6) & 1;
                return One(Msg("Hideki-Rain").Add("id", rc).Add("channel", channel).Add("battery_ok", battery).Add("rain_mm", (double)(units * 0.7f)).Add("mic", "CRC"));
            }
            return None;
        }
    }
}
