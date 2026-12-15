using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of esperanza_ews.c, digitech_xc0324.c, wt0124.c and tfa_pool_thermometer.c of rtl_433 (GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddSensors2(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Esperanza EWS", Modulation = Modulation.OokPpm, Short = 2000, Long = 4000, Gap = 4400, Reset = 9400, Decode = Esperanza });
            l.Add(new DeviceDef { Name = "Digitech XC-0324", Modulation = Modulation.OokPpm, Short = 520, Long = 1000, Reset = 3000, Decode = DigitechXc0324 });
            l.Add(new DeviceDef { Name = "WT0124 Pool Thermometer", Modulation = Modulation.OokPwm, Short = 680, Long = 1850, Reset = 30000, Gap = 4000, Sync = 10000, Decode = Wt0124 });
            l.Add(new DeviceDef { Name = "Fine Offset WH2, WH5, Telldus", Modulation = Modulation.OokPwm, Short = 500, Long = 1500, Reset = 1200, Tolerance = 160, Decode = FineOffsetWh2 });
            l.Add(new DeviceDef { Name = "TFA pool temperature sensor", Modulation = Modulation.OokPpm, Short = 2000, Long = 4600, Gap = 7800, Reset = 10000, Decode = TfaPool });
        }

        private static List<Rtl433Message> Esperanza(BitBuffer bb)
        {
            if (bb.BitsPerRow[0] != 0 || bb.BitsPerRow[1] != 0) return None;
            if (bb.NumRows != 14) return None;
            for (var row = 2; row < bb.NumRows - 3; row += 2)
            {
                for (var i = 0; i < BitBuffer.Cols; i++) if (bb.Bb[row][i] != bb.Bb[row + 2][i]) return None;
                if (bb.BitsPerRow[row] != 42) return None;
            }
            var b = new byte[6]; bb.ExtractBytes(2, 2, b, 40);
            var crc = BitUtil.Crc4(b, 4, 0x3, 0x0) ^ (b[4] >> 4);
            if (crc != (b[4] & 0xF)) return None;
            var id = b[0]; var channel = ((b[1] & 0x30) >> 4) + 1; var low = (b[4] & 0x40) == 0x40;
            var tempRaw = ((b[2] & 0x0F) << 8) | (b[2] & 0xF0) | (b[1] & 0x0F); var tempF = (tempRaw - 900) * 0.1f; var humidity = ((b[3] & 0x0F) << 4) | ((b[3] & 0xF0) >> 4);
            return One(Msg("Esperanza-EWS").Add("id", id).Add("channel", channel).Add("battery_ok", low ? 0 : 1).Add("temperature_F", (double)tempF).Add("humidity", humidity).Add("mic", "CRC"));
        }

        private static List<Rtl433Message> DigitechXc0324(BitBuffer bb)
        {
            const int Bits = 48; var events = 0; Rtl433Message? first = null; var pre = new byte[] { 0x5F };
            for (var r = 0; r < bb.NumRows; r++)
            {
                if (bb.BitsPerRow[r] < Bits) continue;
                var bitpos = 0;
                while ((bitpos = bb.Search(r, bitpos, pre, 8)) + Bits <= bb.BitsPerRow[r])
                {
                    var b = new byte[7]; bb.ExtractBytes(r, bitpos, b, Bits);
                    if (BitUtil.XorBytes(b, 6) == 0)
                    {
                        events++;
                        if (first == null)
                        {
                            var temp = ((BitUtil.Reverse8(b[3]) & 0x0F) << 8) | BitUtil.Reverse8(b[2]);
                            first = Msg("Digitech-XC0324").Add("id", b[1].ToString("X2")).Add("temperature_C", (double)((temp - 400) * 0.1f)).Add("humidity", (int)BitUtil.Reverse8(b[4])).Add("mic", "CHECKSUM");
                        }
                    }
                    bitpos += Bits;
                }
            }
            if (events > 0) return One(first!.Add("message_num", events));
            return None;
        }

        private static List<Rtl433Message> Wt0124(BitBuffer bb)
        {
            if (bb.BitsPerRow[1] != 49) return None;
            var b = bb.Bb[1];
            if (b[0] >> 4 != 0x5) return None;
            if (BitUtil.XorBytes(b, 4) != b[4]) return None;
            int sum = BitUtil.AddBytes(b, 4); sum += sum >> 8; sum += b[4]; sum &= 0xFF;
            if (sum != b[5]) return None;
            var rid = ((b[0] & 0x0F) << 4) | (b[1] & 0x0F); var tempC = ((((b[1] & 0xF) << 8) | b[2]) - 0x990) * 0.1f; var channel = (b[3] >> 4) & 0x3;
            return One(Msg("WT0124-Pool").Add("id", rid).Add("channel", channel).Add("temperature_C", (double)tempC).Add("mic", "CHECKSUM"));
        }

        private static List<Rtl433Message> TfaPool(BitBuffer bb)
        {
            var row = bb.FindRepeatedRow(7, 28); if (row < 0) return None;
            if (bb.BitsPerRow[row] != 28) return None;
            var b = bb.Bb[row];
            var rx = (b[0] & 0xF0) >> 4; var cs = (b[0] & 0x0F) + (b[1] >> 4) + (b[1] & 0x0F) + (b[2] >> 4) + (b[2] & 0x0F) + (b[3] >> 4) - 1;
            if (rx != (cs & 0x0F)) return None;
            var device = ((b[0] & 0x0F) << 4) | ((b[1] & 0xF0) >> 4); var raw = ((b[1] & 0x0F) << 8) | b[2];
            var tempF = (raw > 2048 ? raw - 4096 : raw) * 0.1f; var channel = (b[3] & 0xC0) >> 6; var battery = (b[3] & 0x20) >> 5;
            return One(Msg("TFA-Pool").Add("id", device).Add("channel", channel).Add("battery_ok", battery).Add("temperature_C", (double)tempF).Add("mic", "CHECKSUM"));
        }
    
        private static List<Rtl433Message> FineOffsetWh2(BitBuffer bb)
        {
            var bbr = bb.Bb; var b = new byte[7]; string model;
            if (bb.BitsPerRow[0] == 48 && bbr[0][0] == 0xFF) { bb.ExtractBytes(0, 8, b, 40); model = "Fineoffset-WH2"; }
            else if (bb.BitsPerRow[0] == 55 && bbr[0][0] == 0xFE) { bb.ExtractBytes(0, 7, b, 48); model = b[3] == 0xFF ? "TFA-303225" : "Fineoffset-WH2A"; }
            else if (bb.BitsPerRow[0] == 47 && bbr[0][0] == 0xFE) { bb.ExtractBytes(0, 7, b, 40); model = "Fineoffset-WH5"; }
            else if (bb.BitsPerRow[0] == 49 && bbr[0][0] == 0xFF && (bbr[0][1] & 0x80) == 0x80) { bb.ExtractBytes(0, 9, b, 40); model = "Fineoffset-TelldusProove"; }
            else return None;
            if (b[4] != BitUtil.Crc8(b, 4, 0x31, 0)) return None;
            if (model == "TFA-303225" && (BitUtil.AddBytes(b, 5) & 0xFF) != b[5]) return None;
            if ((b[0] >> 4) != 4) return None;
            var id = ((b[0] & 0x0F) << 4) | ((b[1] & 0xF0) >> 4); var temp = ((b[1] & 0x0F) << 8) | b[2]; var low = 0;
            if (model == "TFA-303225") { low = (temp & 0x800) != 0 ? 1 : 0; temp &= 0x7FF; temp -= 400; }
            else if (model == "Fineoffset-WH5") temp -= 400;
            else if ((temp & 0x800) != 0) { temp &= 0x7FF; temp = -temp; }
            var temperature = temp * 0.1f;
            if (model == "Fineoffset-WH5" && (temperature < -40.0f || temperature > 60.0f)) return None;
            var humidity = b[3];
            var m = Msg(model).Add("id", id);
            if (model == "TFA-303225") m.Add("battery_ok", low == 0 ? 1 : 0);
            m.Add("temperature_C", (double)temperature);
            if (humidity != 0xFF) m.Add("humidity", (int)humidity);
            return One(m.Add("mic", "CRC"));
        }
    }
}
