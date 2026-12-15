using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of prologue.c and nexus.c of rtl_433 (Benjamin Larsson, Christian W. Zuckschwerdt and contributors, GPL-2.0-or-later).
    public static partial class Rtl433Devices
    {
        private static void AddPrologueNexus(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Prologue", Modulation = Modulation.OokPpm, Short = 2000, Long = 4000, Gap = 7000, Reset = 10000, Decode = Prologue });
            l.Add(new DeviceDef { Name = "Nexus", Modulation = Modulation.OokPpm, Short = 1000, Long = 2000, Gap = 3000, Reset = 5000, Decode = Nexus });
            l.Add(new DeviceDef { Name = "NexusSauna", Modulation = Modulation.OokPpm, Short = 1000, Long = 2000, Gap = 3000, Reset = 5000, Decode = NexusSauna });
        }

        private static List<Rtl433Message> Prologue(BitBuffer bb)
        {
            if (bb.BitsPerRow[0] <= 8 && bb.BitsPerRow[0] != 0) return None;
            var r = bb.FindRepeatedRow(4, 36); if (r < 0) return None;
            if (bb.BitsPerRow[r] > 37) return None;
            var b = bb.Bb[r];
            if ((b[0] & 0xF0) != 0x90 && (b[0] & 0xF0) != 0x50) return None;
            var type = b[0] >> 4; var id = ((b[0] & 0x0F) << 4) | ((b[1] & 0xF0) >> 4);
            var battery = b[1] & 0x08; var button = (b[1] & 0x04) >> 2; var channel = (b[1] & 0x03) + 1;
            var tempRaw = (short)((b[2] << 8) | (b[3] & 0xF0)) >> 4; var humidity = ((b[3] & 0x0F) << 4) | (b[4] >> 4);
            var m = Msg("Prologue-TH").Add("subtype", type).Add("id", id).Add("channel", channel).Add("battery_ok", battery != 0 ? 1 : 0).Add("temperature_C", tempRaw * 0.1);
            if (humidity != 0xCC) m.Add("humidity", humidity);
            m.Add("button", button);
            return One(m);
        }

        private static List<Rtl433Message> Nexus(BitBuffer bb)
        {
            var r = bb.FindRepeatedRow(3, 36); if (r < 0) return None;
            var b = bb.Bb[r];
            if (bb.BitsPerRow[r] > 37) return None;
            if ((b[3] & 0xF0) != 0xF0) return None;
            if ((b[0] == 0 && b[2] == 0 && b[3] == 0) || (b[0] == 0xFF && b[2] == 0xFF && b[3] == 0xFF)) return None;
            if ((b[1] & 0x30) == 0x30) return None;
            var crcIn = new byte[] { b[0], b[1], b[2], (byte)(b[3] & 0xF0), (byte)(((b[3] & 0x0F) << 4) | ((b[4] & 0xF0) >> 4)) };
            if (BitUtil.Crc8(crcIn, 5, 0x31, 0x6C) == 0) return None;           // it is a Rubicson/Solight TE44 frame
            var id = b[0]; var battery = b[1] & 0x80; var test = b[1] & 0x40; var channel = ((b[1] & 0x30) >> 4) + 1;
            var tempRaw = (short)((b[1] << 12) | (b[2] << 4)); var tempC = (tempRaw >> 4) * 0.1f;
            var humidity = ((b[3] & 0x0F) << 4) | (b[4] >> 4);
            if (humidity != 0 && humidity > 100) return None;
            var m = Msg(humidity == 0 ? "Nexus-T" : "Nexus-TH").Add("id", id).Add("channel", channel).Add("battery_ok", battery != 0 ? 1 : 0).Add("temperature_C", (double)tempC);
            if (humidity != 0) m.Add("humidity", humidity);
            if (test != 0) m.Add("test", 1);
            return One(m);
        }

        private static List<Rtl433Message> NexusSauna(BitBuffer bb)
        {
            var r = bb.FindRepeatedRow(3, 36); if (r < 0) return None;
            var b = bb.Bb[r];
            if (bb.BitsPerRow[r] > 37) return None;
            if ((b[1] & 0xF) != 0xF) return None;
            if (b[0] == 0 || (b[4] & 0x10) != 0x10 || (b[0] == 0xFF && b[2] == 0xFF && b[3] == 0xFF)) return None;
            if ((b[1] & 0x30) != 0x30) return None;
            var id = b[0]; var battery = b[1] & 0x80; var test = b[1] & 0x40; var channel = ((b[1] & 0x30) >> 4) + 1;
            var tempC = (short)((b[2] << 8) | b[3]) * 0.1f;
            var m = Msg("Nexus-Sauna").Add("id", id).Add("channel", channel).Add("battery_ok", battery != 0 ? 1 : 0).Add("temperature_C", (double)tempC);
            if (test != 0) m.Add("test", 1);
            return One(m);
        }
    }
}
