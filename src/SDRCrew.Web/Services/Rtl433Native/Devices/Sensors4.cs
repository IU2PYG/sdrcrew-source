using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of oil_standard.c, oil_smart.c, oregon_scientific_sl109h.c, brennenstuhl_rcs_2044.c and emontx.c of rtl_433 (GPL-2.0-or-later; authors in the Credits tab).
    public static partial class Rtl433Devices
    {
        private static void AddSensors4(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Oil Ultrasonic STANDARD FSK", Modulation = Modulation.FskPcm, Short = 500, Long = 500, Reset = 2000, Decode = OilStandard });
            l.Add(new DeviceDef { Name = "Oil Ultrasonic STANDARD ASK", Modulation = Modulation.OokPcm, Short = 500, Long = 500, Reset = 2000, Decode = OilStandard });
            l.Add(new DeviceDef { Name = "Oil Ultrasonic SMART FSK", Modulation = Modulation.FskPcm, Short = 500, Long = 500, Gap = 2000, Reset = 9000, Decode = OilSmart });
            l.Add(new DeviceDef { Name = "Oregon Scientific SL109H", Modulation = Modulation.OokPpm, Short = 2000, Long = 4000, Gap = 5000, Reset = 10000, Decode = OregonSl109h });
            l.Add(new DeviceDef { Name = "Brennenstuhl RCS 2044", Modulation = Modulation.OokPwm, Short = 320, Long = 968, Gap = 1500, Reset = 4000, Decode = Brennenstuhl, Disabled = true });
            l.Add(new DeviceDef { Name = "emonTx OpenEnergyMonitor", Modulation = Modulation.FskPcm, Short = 2000000.0f / (49230 + 49261), Long = 2000000.0f / (49230 + 49261), Reset = 1200, Decode = EmonTx });
        }

        private static int OilStandardDecode(BitBuffer bb, int row, int bitpos, List<Rtl433Message> o)
        {
            var smart = new byte[] { 0x55, 0x55, 0x58 };
            if (bitpos >= 24 && bb.Search(row, bitpos - 24, smart, 24) == bitpos - 24) return 0;
            var data = new BitBuffer(); bb.ManchesterDecode(row, bitpos, data, 41);
            if (data.BitsPerRow[0] < 32 || data.BitsPerRow[0] > 40 || (data.Bb[0][4] & 0xFE) != 0) return 0;
            var b = data.Bb[0]; var unitId = (b[0] << 8) | b[1]; var flags = b[2] & ~0x0A; var alarm = (b[2] & 0x08) >> 3; var depth = 0; var countdown = 0;
            if ((flags & 1) != 0) countdown = b[3];
            else { depth = ((b[2] & 0x02) << 7) | b[3]; if (depth > 305) return 0; }
            o.Add(Msg("Oil-SonicStd").Add("id", unitId.ToString("x4")).Add("flags", flags.ToString("x2")).Add("alarm", alarm).Add("binding_countdown", countdown).Add("depth_cm", depth));
            return 1;
        }

        private static List<Rtl433Message> OilStandard(BitBuffer bb)
        {
            var o = new List<Rtl433Message>(); var p0 = new byte[] { 0x55, 0x5D }; var p1 = new byte[] { 0x55, 0x62 };
            var bitpos = 0;
            while ((bitpos = bb.Search(0, bitpos, p0, 16)) + 78 <= bb.BitsPerRow[0]) { OilStandardDecode(bb, 0, bitpos + 14, o); bitpos += 2; }
            bitpos = 0;
            while ((bitpos = bb.Search(0, bitpos, p1, 16)) + 78 <= bb.BitsPerRow[0]) { OilStandardDecode(bb, 0, bitpos + 14, o); bitpos += 2; }
            return o;
        }

        private static List<Rtl433Message> OilSmart(BitBuffer bb)
        {
            var o = new List<Rtl433Message>(); var pre = new byte[] { 0x55, 0x58 }; var bitpos = 0;
            while ((bitpos = bb.Search(0, bitpos, pre, 16)) + 128 <= bb.BitsPerRow[0])
            {
                var data = new BitBuffer(); bb.ManchesterDecode(0, bitpos + 16, data, 64);
                if (data.BitsPerRow[0] >= 64)
                {
                    var b = data.Bb[0];
                    if (BitUtil.Crc8le(b, 8, 0x31, 0x00) == 0)
                    {
                        var unit = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
                        var tx = (b[4] & 0x40) != 0 ? "Rapid" : "Normal"; var tempOk = (b[4] & 0x10) == (b[4] & 0x20) ? 0 : 1; var battery = (b[4] & 0x04) >> 2; var sensor = b[4] & 0x03;
                        var counter = (b[5] & 0xF0) >> 4; var unknown = (b[5] & 0x0D) >> 1; var depth = ((b[5] & 0x01) << 8) + b[6];
                        o.Add(Msg("Oil-Ultrasonic").Add("id", unit.ToString("x8")).Add("depth_cm", depth).Add("txstatus", tx).Add("temp_ok", tempOk).Add("battery_ok", battery).Add("sensor", sensor).Add("counter", counter).Add("unknown", unknown).Add("mic", "CRC"));
                    }
                }
                bitpos += 2;
            }
            return o;
        }

        private static List<Rtl433Message> OregonSl109h(BitBuffer bb)
        {
            var row = bb.FindRepeatedRow(2, 38); if (row < 0 || bb.BitsPerRow[row] != 38) return None;
            var msg = bb.Bb[row]; var b = new byte[6];
            if (msg[0] == 0 && msg[1] == 0 && msg[2] == 0 && msg[3] == 0) return None;
            var chk = msg[0] >> 4; bb.ExtractBytes(row, 2, b, 36); b[0] &= 0x3F;
            if (chk == 0 && b[0] == 0 && b[1] == 0 && b[2] == 0) return None;
            var sum = BitUtil.AddNibbles(b, 5) & 0xF; if (sum != chk) return None;
            var channelCode = b[0] >> 4; if (channelCode == 3) return None; var channel = channelCode != 0 ? channelCode : 3;
            var tens = b[0] & 0x0F; var ones = b[1] >> 4; if (tens > 9 || ones > 9) return None; var humidity = 10 * tens + ones;
            var tempRaw = (short)(((b[1] & 0x0F) << 12) | (b[2] << 4)); var tempC = (tempRaw >> 4) * 0.1f; if (tempC < -20 || tempC > 60) return None;
            var status = b[3] >> 4; var id = ((b[3] & 0x0F) << 4) | (b[4] >> 4);
            return One(Msg("Oregon-SL109H").Add("id", id).Add("channel", channel).Add("temperature_C", (double)tempC).Add("humidity", humidity).Add("status", status).Add("mic", "CHECKSUM"));
        }

        private static List<Rtl433Message> Brennenstuhl(BitBuffer bb)
        {
            var o = new List<Rtl433Message>();
            for (var row = 0; row < bb.NumRows; row++)
            {
                var b = bb.Bb[row]; var length = bb.BitsPerRow[row];
                if (length != 25 || (b[0] & 0xAA) != 0xAA || (b[1] & 0xAA) != 0xAA || (b[2] & 0xAA) != 0xAA || b[3] != 0x80) continue;
                var system = ((b[0] & 0x40) >> 2) | ((b[0] & 0x10) >> 1) | (b[0] & 0x04) | ((b[0] & 0x01) << 1) | ((b[1] & 0x40) >> 6);
                var control = (b[1] & 0x10) | ((b[1] & 0x04) << 1) | ((b[1] & 0x01) << 2) | ((b[2] & 0x40) >> 5) | ((b[2] & 0x10) >> 4);
                string? key = control == 0x10 ? "A" : control == 0x08 ? "B" : control == 0x04 ? "C" : control == 0x02 ? "D" : control == 0x01 ? "E" : null;
                if (key == null) continue;
                var onOff = ((b[2] & 0x04) >> 1) | (b[2] & 0x01); if (onOff != 2 && onOff != 1) continue;
                o.Add(Msg("Brennenstuhl-RCS2044").Add("id", system).Add("key", key).Add("state", onOff == 2 ? "ON" : "OFF"));
            }
            return o;
        }

        private static List<Rtl433Message> EmonTx(BitBuffer bb)
        {
            var o = new List<Rtl433Message>(); var preamble = new byte[] { 0xAA, 0xAA, 0xAA }; var hdr = new byte[] { 0x2D, 0xD2, 0x00 }; var hdrInv = new byte[] { 0xD2, 0x2D, 0xC0 };
            const int Size = 33; var bitpos = 0;
            while ((bitpos = bb.Search(0, bitpos, preamble, 22)) < bb.BitsPerRow[0])
            {
                var inverted = false; bitpos += 22;
                while (bb.Search(0, bitpos, preamble, 2) == bitpos) bitpos += 2;
                bitpos--;
                var pktPos = bb.Search(0, bitpos, hdr, 11);
                if (pktPos > bitpos + 5)
                {
                    pktPos = bb.Search(0, bitpos, hdrInv, 11);
                    if (pktPos > bitpos + 5) continue;
                    inverted = true;
                }
                if (pktPos + Size * 8 > bb.BitsPerRow[0]) break;
                var p = new byte[Size + 2]; bb.ExtractBytes(0, pktPos, p, Size * 8);
                if (inverted) for (var i = 0; i < Size; i++) p[i] ^= 0xFF;
                if (p[3] != 0x1A || p[Size - 1] != 0xAA) continue;
                var tmp = new byte[29]; Array.Copy(p, 1, tmp, 0, 29);
                var crc = BitUtil.Crc16lsb(tmp, 29, 0xA001, 0xFFFF);
                var w = new int[14]; for (var i = 0; i < 14; i++) w[i] = p[4 + i * 2] | (p[5 + i * 2] << 8);
                if (crc != w[13]) continue;
                var m = Msg("emonTx-Energy").Add("node", (p[2] & 0x1F).ToString("x2")).Add("ct1", (int)(short)w[0]).Add("ct2", (int)(short)w[1]).Add("ct3", (int)(short)w[2]).Add("ct4", (int)(short)w[3]).Add("batt_Vrms", (double)(w[4] / 100.0f)).Add("pulse", (long)(w[11] | ((uint)w[12] << 16)));
                for (var t = 0; t < 6; t++) if (w[5 + t] != 3000) m.Add($"temp{t + 1}_C", (double)(w[5 + t] * 0.1f));
                o.Add(m.Add("mic", "CRC"));
            }
            return o;
        }
    }
}
