using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of efth800.c, vauno_en8822c.c, gt_wt_03.c, gt_wt_02.c, thermopro_tp11.c and thermopro_tp12.c of rtl_433 (GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddSensors6(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Eurochron EFTH-800", Modulation = Modulation.OokPwm, Short = 250, Long = 500, Sync = 750, Gap = 900, Reset = 5500, Decode = Efth800 });
            l.Add(new DeviceDef { Name = "Vauno EN8822C", Modulation = Modulation.OokPpm, Short = 2000, Long = 4000, Tolerance = 500, Gap = 5000, Reset = 9500, Decode = VaunoEn8822c });
            l.Add(new DeviceDef { Name = "Globaltronics GT-WT-03", Modulation = Modulation.OokPwm, Short = 256, Long = 625, Sync = 855, Gap = 1000, Reset = 61000, Decode = GtWt03 });
            l.Add(new DeviceDef { Name = "Globaltronics GT-WT-02", Modulation = Modulation.OokPpm, Short = 2500, Long = 5000, Gap = 8000, Reset = 12000, Decode = GtWt02 });
            l.Add(new DeviceDef { Name = "Thermopro TP11", Modulation = Modulation.OokPpm, Short = 500, Long = 1500, Gap = 2000, Reset = 4000, Decode = ThermoproTp11 });
            l.Add(new DeviceDef { Name = "ThermoPro TP12", Modulation = Modulation.OokPpm, Short = 500, Long = 1500, Gap = 2000, Reset = 4000, Decode = ThermoproTp12 });
        }

        private static List<Rtl433Message> Efth800(BitBuffer bb)
        {
            bb.Invert(); var dcf = "";
            var row = bb.FindRepeatedRow(2, 65);
            if (row > 0)
            {
                var b0 = bb.Bb[row]; var hour = b0[2] & 0x1F; var min = b0[3] & 0x3F; var sec = b0[4] & 0x3F; var year = b0[5] >> 1; var day = ((b0[5] & 0x01) << 4) | ((b0[6] & 0xF0) >> 4); var mth = b0[6] & 0x0F;
                if (BitUtil.Crc8(b0, 8, 0x31, 0x00) == 0) dcf = (year + 2000).ToString().PadLeft(4) + $"-{mth:D2}-{day:D2}T{hour:D2}:{min:D2}:{sec:D2}";
            }
            for (row = 0; row < bb.NumRows; row++) if (bb.BitsPerRow[row] > 49) bb.BitsPerRow[row] = 0;
            row = bb.FindRepeatedRow(2, 48); if (row < 0) return None;
            if (bb.BitsPerRow[row] > 49) return None;
            var b = bb.Bb[row];
            if (b[0] == 0 && b[1] == 0 && b[2] == 0 && b[4] == 0) return None;
            if (BitUtil.Crc8(b, 6, 0x31, 0x00) != 0) return None;
            var channel = (b[0] & 0x70) >> 4; var id = ((b[0] & 0x0F) << 8) | b[1]; var low = b[2] >> 7; var tempRaw = (short)(((b[2] & 0x3F) << 10) | ((b[3] & 0xF0) << 2)); var tempC = (tempRaw >> 6) * 0.1f; var humidity = (b[4] >> 4) * 10 + (b[4] & 0xF);
            var m = Msg("Eurochron-EFTH800").Add("id", id).Add("channel", channel + 1).Add("battery_ok", low == 0 ? 1 : 0).Add("temperature_C", (double)tempC).Add("humidity", humidity).Add("mic", "CRC");
            if (dcf.Length > 0) m.Add("radio_clock", dcf);
            return One(m);
        }

        private static List<Rtl433Message> VaunoEn8822c(BitBuffer bb)
        {
            var row = bb.FindRepeatedPrefix(4, 42); if (row < 0) return None;
            var b = bb.Bb[row]; var chk = ((b[4] & 0x0F) << 2) | (b[5] >> 6); var sum = BitUtil.AddNibbles(b, 4) + (b[4] >> 4);
            if (sum == 0) return None; if ((sum & 0x3F) != chk) return None;
            var id = b[0]; var channel = ((b[1] & 0x30) >> 4) + 1; var low = (b[4] & 0x10) >> 4; var tempRaw = (short)(((b[1] & 0x0F) << 12) | ((b[2] & 0xFF) << 4)); var tempC = (tempRaw >> 4) * 0.1f; var humidity = b[3] >> 1;
            return One(Msg("Vauno-EN8822C").Add("id", (int)id).Add("channel", channel).Add("battery_ok", low == 0 ? 1 : 0).Add("temperature_C", (double)tempC).Add("humidity", humidity).Add("mic", "CHECKSUM"));
        }

        private static byte ChkRollbyte(byte[] m, int bytes, int gen)
        {
            byte sum = 0;
            for (var k = 0; k < bytes; k++) { var data = m[k]; var key = gen; for (var i = 7; i >= 0; i--) { if (((data >> i) & 1) != 0) sum ^= (byte)(key & 0xFF); key >>= 1; } }
            return sum;
        }

        private static List<Rtl433Message> GtWt03(BitBuffer bb)
        {
            var row = 0; if (bb.NumRows > 1) row = bb.FindRepeatedRow(bb.NumRows / 2 + 1, 41);
            if (row < 0) return None; if (bb.BitsPerRow[row] != 41) return None;
            bb.Invert(); var b = bb.Bb[row];
            if ((b[0] | b[1] | b[2] | b[3] | b[4]) == 0) return None;
            if ((ChkRollbyte(b, 4, 0x3100) ^ b[4] ^ 0x2D) != 0) return None;
            var id = b[0]; var low = (b[2] >> 7) & 1; var button = (b[2] >> 6) & 1; var channel = (b[2] >> 4) & 3; var tempRaw = (short)(((b[2] & 0x0F) << 12) | (b[3] << 4)); var tempC = (tempRaw >> 4) * 0.1f;
            if (tempC <= -50.2f || tempC >= 70.2f) return None;
            int hr = b[1]; if (hr != 10 && hr != 110 && (hr < 20 || hr > 95)) return None;
            var humidity = hr; if (hr == 10) humidity = 0; else if (hr == 110) humidity = 100;
            return One(Msg("GT-WT03").Add("id", (int)id).Add("channel", channel + 1).Add("battery_ok", low == 0 ? 1 : 0).Add("temperature_C", (double)tempC).Add("humidity", (double)humidity).Add("button", button).Add("mic", "CRC"));
        }

        private static List<Rtl433Message> GtWt02(BitBuffer bb)
        {
            if (bb.NumRows < 2) return None;
            for (var row = 0; row < bb.NumRows; row++)
            {
                var b = bb.Bb[row]; var shifted = new byte[6];
                if (bb.BitsPerRow[row] == 39) { bb.ExtractBytes(row, 2, shifted, 37); b = shifted; } else if (bb.BitsPerRow[row] != 37) continue;
                if ((b[0] | b[1] | b[2] | b[3] | b[4]) == 0) continue;
                var sumN = (b[0] >> 4) + (b[0] & 0xF) + (b[1] >> 4) + (b[1] & 0xF) + (b[2] >> 4) + (b[2] & 0xF) + (b[3] >> 4) + (b[3] & 0xE);
                var checksum = ((b[3] & 1) << 5) + (b[4] >> 3);
                if ((sumN & 0x3F) != checksum) continue;
                var id = b[0]; var low = (b[1] >> 7) & 1; var button = (b[1] >> 6) & 1; var channel = (b[1] >> 4) & 3; var tempRaw = (short)(((b[1] & 0x0F) << 12) | (b[2] << 4)); var tempC = (tempRaw >> 4) * 0.1f;
                if (channel > 2) continue; if (tempC < -20.0f || tempC > 60.0f) continue;
                var hr = b[3] >> 1; if (hr != 10 && hr != 110 && (hr < 20 || hr > 90)) continue;
                var humidity = hr; if (hr == 10) humidity = 0; else if (hr == 110) humidity = 100;
                return One(Msg("GT-WT02").Add("id", (int)id).Add("channel", channel + 1).Add("battery_ok", low == 0 ? 1 : 0).Add("temperature_C", (double)tempC).Add("humidity", (double)humidity).Add("button", button).Add("mic", "CHECKSUM"));
            }
            return None;
        }

        private static List<Rtl433Message> ThermoproTp11(BitBuffer bb)
        {
            var row = bb.FindRepeatedRow(2, 32); if (row < 0) return None;
            var b = bb.Bb[row]; if (bb.BitsPerRow[row] > 33) return None;
            if (BitUtil.LfsrDigest8Reflect(b, 3, 0x51, 0x04) != b[3]) return None;
            if ((b[0] == 0 && b[1] == 0 && b[2] == 0 && b[3] == 0) || (b[0] == 0xFF && b[1] == 0xFF && b[2] == 0xFF && b[3] == 0xFF)) return None;
            var device = (b[0] << 4) | (b[1] >> 4); var tempRaw = ((b[1] & 0x0F) << 8) | b[2];
            return One(Msg("Thermopro-TP11").Add("id", device).Add("temperature_C", (double)((tempRaw - 200) * 0.1f)).Add("mic", "CRC"));
        }

        private static List<Rtl433Message> ThermoproTp12(BitBuffer bb)
        {
            var row = bb.FindRepeatedPrefix(bb.NumRows > 5 ? 5 : 2, 40); if (row < 0) return None;
            var bytes = bb.Bb[row]; if (bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] == 0) return None;
            if (bb.BitsPerRow[row] != 41) return None;
            if (BitUtil.LfsrDigest8Reflect(bytes, 4, 0x51, 0x04) != bytes[4]) return None;
            var device = bytes[0]; var t1 = ((bytes[2] & 0xF0) << 4) | bytes[1]; var t2 = ((bytes[2] & 0x0F) << 8) | bytes[3];
            return One(Msg("Thermopro-TP12").Add("id", (int)device).Add("temperature_1_C", (double)((t1 - 200) * 0.1f)).Add("temperature_2_C", (double)((t2 - 200) * 0.1f)).Add("mic", "CRC"));
        }
    }
}
