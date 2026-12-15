using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of lacrosse.c, rubicson.c, solight_te44.c, kedsum.c and thermopro_tx2.c of rtl_433 (GPL-2.0-or-later; see the Credits tab for the authors).
    public static partial class Rtl433Devices
    {
        private static void AddSimpleSensors(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "LaCrosse TX", Modulation = Modulation.OokPwm, Short = 550, Long = 1400, Gap = 3000, Reset = 8000, Decode = LaCrosseTx });
            l.Add(new DeviceDef { Name = "Rubicson", Modulation = Modulation.OokPpm, Short = 1000, Long = 2000, Gap = 3000, Reset = 4800, Decode = Rubicson });
            l.Add(new DeviceDef { Name = "Solight TE44", Modulation = Modulation.OokPpm, Short = 972, Long = 1932, Gap = 3000, Reset = 6000, Decode = SolightTe44 });
            l.Add(new DeviceDef { Name = "Kedsum", Modulation = Modulation.OokPpm, Short = 2000, Long = 4000, Gap = 4400, Reset = 9400, Decode = Kedsum });
            l.Add(new DeviceDef { Name = "ThermoPro TX2", Modulation = Modulation.OokPpm, Short = 2000, Long = 4000, Gap = 7000, Reset = 10000, Decode = ThermoProTx2 });
        }

        private static List<Rtl433Message> LaCrosseTx(BitBuffer bb)
        {
            var o = new List<Rtl433Message>();
            for (var row = 0; row < bb.NumRows; row++)
            {
                var p = bb.Bb[row];
                if (bb.BitsPerRow[row] != 44) continue;
                if (p[0] != 0x0A) continue;
                var n = new byte[11]; var parity = 0;
                for (var i = 0; i < 44; i++)
                {
                    var bit = (p[i / 8] & (1 << (7 - i % 8))) != 0 ? 1 : 0; var nn = i / 4;
                    n[nn] |= (byte)(bit << (3 - i % 4));
                    if (nn > 4 && nn < 8) parity += bit;
                }
                parity += n[4] & 1;
                var checksum = 0; for (var i = 0; i < 10; i++) checksum = (checksum + n[i]) & 0x0F;
                if (checksum != n[10] || parity % 2 != 0) continue;
                var type = n[2]; var sensorId = (n[3] << 3) + (n[4] >> 1);
                var raw = (n[5] << 8) | (n[6] << 4) | n[7]; var value = n[5] * 10 + n[6] + n[7] * 0.1f; var valueInt = n[8] * 10 + n[9];
                if (n[5] != n[8] || n[6] != n[9]) continue;
                if (type == 0x00) o.Add(Msg("LaCrosse-TX").Add("id", sensorId).Add("temperature_C", (double)(value - 50.0f)).Add("mic", "PARITY"));
                else if (type == 0x0E) { var m = Msg("LaCrosse-TX").Add("id", sensorId); if (raw != 0xFF) m.Add("humidity", (double)value); o.Add(m.Add("mic", "PARITY")); }
                else if (type == 0x0A) o.Add(Msg("LaCrosse-TX5U").Add("id", sensorId).Add("rain_in", (double)(raw * 0.0105f)).Add("rain_raw", raw).Add("mic", "PARITY"));
                _ = valueInt;
            }
            return o;
        }

        private static byte[] Rubicson36(byte[] b) => new byte[] { b[0], b[1], b[2], (byte)(b[3] & 0xF0), (byte)(((b[3] & 0x0F) << 4) | ((b[4] & 0xF0) >> 4)) };

        private static List<Rtl433Message> Rubicson(BitBuffer bb)
        {
            var r = bb.FindRepeatedRow(3, 36); if (r < 0) return None;
            var b = bb.Bb[r];
            if (bb.BitsPerRow[r] < 36 || bb.BitsPerRow[r] > 38) return None;
            if ((b[3] & 0xF0) != 0xF0) return None;
            if (BitUtil.Crc8(Rubicson36(b), 5, 0x31, 0x6C) != 0) return None;
            var id = b[0]; var battery = b[1] & 0x80; var channel = ((b[1] & 0x30) >> 4) + 1;
            var tempRaw = (short)((b[1] << 12) | (b[2] << 4)); var tempC = (tempRaw >> 4) * 0.1f;
            return One(Msg("Rubicson-Temperature").Add("id", id).Add("channel", channel).Add("battery_ok", battery != 0 ? 1 : 0).Add("temperature_C", (double)tempC).Add("mic", "CRC"));
        }

        private static List<Rtl433Message> SolightTe44(BitBuffer bb)
        {
            var r = bb.FindRepeatedRow(3, 36); if (r < 0) return None;
            var b = bb.Bb[r];
            if (bb.BitsPerRow[r] != 37) return None;
            if ((b[3] & 0xF0) != 0xF0) return None;
            if (BitUtil.Crc8(Rubicson36(b), 5, 0x31, 0x6C) != 0) return None;
            var id = b[0]; var channel = (b[1] & 0x30) >> 4; var tempRaw = (short)((b[1] << 12) | (b[2] << 4)); var tempC = (tempRaw >> 4) * 0.1f;
            return One(Msg("Solight-TE44").Add("id", id).Add("channel", channel + 1).Add("temperature_C", (double)tempC).Add("mic", "CRC"));
        }

        private static List<Rtl433Message> Kedsum(BitBuffer bb)
        {
            if (bb.NumRows < 5 || bb.BitsPerRow[0] != 0 || bb.BitsPerRow[1] != 0 || bb.BitsPerRow[2] != 0 || bb.BitsPerRow[3] != 0 || bb.BitsPerRow[4] != 0) return None;
            var r = bb.FindRepeatedRow(4, 42); if (r < 0 || bb.BitsPerRow[r] != 42) return None;
            var b = new byte[6]; bb.ExtractBytes(r, 2, b, 40);
            var crc = BitUtil.Crc4(b, 4, 0x3, 0x0) ^ (b[4] >> 4);
            if (crc != (b[4] & 0xF)) return None;
            var id = b[0]; var battery = b[1] >> 6; var channel = ((b[1] & 0x30) >> 4) + 1;
            var tempRaw = ((b[2] & 0x0F) << 8) | (b[2] & 0xF0) | (b[1] & 0x0F); var humidity = ((b[3] & 0x0F) << 4) | ((b[3] & 0xF0) >> 4);
            var tempF = (tempRaw - 900) * 0.1f; var flags = (b[1] & 0xC0) | (b[4] >> 4);
            battery = battery == 2 ? 100 : battery * 10;
            return One(Msg("Kedsum-TH").Add("id", id).Add("channel", channel).Add("battery_ok", (double)(battery * 0.01f)).Add("flags", flags).Add("temperature_F", (double)tempF).Add("humidity", humidity).Add("mic", "CRC"));
        }

        private static List<Rtl433Message> ThermoProTx2(BitBuffer bb)
        {
            if (bb.BitsPerRow[0] <= 8 && bb.BitsPerRow[0] != 0) return None;
            var r = bb.FindRepeatedRow(4, 36); if (r < 0) return None;
            if (bb.BitsPerRow[r] > 37) return None;
            var b = bb.Bb[r];
            if ((b[0] & 0xF0) != 0x90 && (b[0] & 0xF0) != 0x50) return None;
            var type = b[0] >> 4; var id = ((b[0] & 0x0F) << 4) | ((b[1] & 0xF0) >> 4); var battery = b[1] & 0x08; var button = (b[1] & 0x04) >> 2; var channel = (b[1] & 0x03) + 1;
            var tempRaw = (short)((b[2] << 8) | (b[3] & 0xF0)) >> 4; var humidity = ((b[3] & 0x0F) << 4) | (b[4] >> 4);
            var m = Msg("Thermopro-TX2").Add("subtype", type).Add("id", id).Add("channel", channel).Add("battery_ok", battery == 0 ? 1 : 0).Add("temperature_C", tempRaw * 0.1);
            if (humidity != 0xCC) m.Add("humidity", humidity);
            return One(m.Add("button", button));
        }
    }
}
