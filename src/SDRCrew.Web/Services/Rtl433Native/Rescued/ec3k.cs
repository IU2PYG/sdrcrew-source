// Hand port of rtl_433 src/devices/ec3k.c (Voltcraft EnergyCount 3000, GPL-2.0-or-later).
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_ec3k
    {
        private const int PKT_LEN = 41, PKT_MIN_BITS = 90;

        private static int bit_at(byte[] b, int bit) => (b[bit >> 3] >> (7 - (bit & 7))) & 1;
        private static int symbol_at(byte[] b, int bit) { var b0 = bit > 0 ? bit_at(b, bit - 1) : 0; return b0 == bit_at(b, bit) ? 1 : 0; }
        private static int descrambled(byte[] b, int bit) { var o = symbol_at(b, bit); if (bit > 17) o ^= symbol_at(b, bit - 17); if (bit > 12) o ^= symbol_at(b, bit - 12); return o; }
        private static uint nibbles(byte[] buf, int start, int num) { uint v = 0; for (var i = 0; i < num; i++) v = (v << 4) | (uint)((buf[(start + i) / 2] >> ((1 - ((start + i) & 1)) * 4)) & 0x0F); return v; }

        private static int extract(byte[] p)
        {
            var id = (ushort)nibbles(p, 1, 4); var timeTotalLow = (ushort)nibbles(p, 5, 4); var pad1 = (ushort)nibbles(p, 9, 4); var timeOnLow = (ushort)nibbles(p, 13, 4);
            var pad2 = nibbles(p, 17, 7); var energyLow = nibbles(p, 24, 7); var powerCurrent = nibbles(p, 31, 4) / 10.0; var powerMax = nibbles(p, 35, 4) / 10.0;
            var energy2 = nibbles(p, 39, 6); var timeTotalHigh = (ushort)nibbles(p, 59, 3); var pad3 = nibbles(p, 62, 5);
            var energyHigh = (ulong)nibbles(p, 67, 4) << 28; var timeOnHigh = (ushort)nibbles(p, 71, 3); var resetCounter = (byte)nibbles(p, 74, 2);
            var flags = (byte)nibbles(p, 76, 1); var pad4 = (byte)nibbles(p, 77, 1);
            var receivedCrc = (ushort)(0xffff ^ (nibbles(p, 78, 2) | (nibbles(p, 80, 2) << 8)));
            var calc = crc16lsb(p, PKT_LEN - 2, 0x8408, 0xffff);
            var energyWs = energyHigh | energyLow;
            var energyKwh = energyWs / (1000.0 * 3600.0); var energy2Kwh = energy2 / (1000.0 * 3600.0);
            var timeTotal = (uint)timeTotalLow | ((uint)timeTotalHigh << 16); var timeOn = (uint)timeOnLow | ((uint)timeOnHigh << 16);
            if (pad1 != 0 || pad2 != 0 || pad3 != 0 || pad4 != 0) return DECODE_FAIL_SANITY;
            if (calc != receivedCrc) return DECODE_FAIL_MIC;
            Emit(new Rtl433Message().A("model", "Voltcraft-EC3k").A("id", id.ToString("x4")).A("power", powerCurrent).A("energy", energyKwh).A("energy2", energy2Kwh)
                .A("time_total", (long)timeTotal).A("time_on", (long)timeOn).A("power_max", powerMax).A("reset_counter", (int)resetCounter).A("flags", (int)flags).A("mic", "CRC"));
            return 1;
        }

        private static int decode(BitBuffer bb)
        {
            if (bb.NumRows != 1 || bb.BitsPerRow[0] < PKT_MIN_BITS) return DECODE_ABORT_LENGTH;
            var rc = DECODE_ABORT_EARLY; var pkt = new byte[PKT_LEN + 1];
            int packetpos = 0, onecount = 0, recpos = 0; byte recbyte = 0; var inPacket = false;
            void Resync() { packetpos = 0; inPacket = false; onecount = 0; recbyte = 0; recpos = 0; }
            Resync();
            var row = bb.Bb[0];
            for (var pos = 17; rc != 1 && pos < bb.BitsPerRow[0]; pos++)
            {
                var o = descrambled(row, pos);
                if (o != 0)
                {
                    if (onecount < 6 && packetpos < PKT_LEN)
                    {
                        onecount++; recbyte = (byte)((recbyte >> 1) | 0x80); recpos++;
                        if (recpos == 8 && inPacket) { recpos = 0; pkt[packetpos++] = recbyte; }
                    }
                    else Resync();
                }
                else
                {
                    if (onecount < 5 && packetpos < PKT_LEN)
                    {
                        recbyte = (byte)(recbyte >> 1); recpos++;
                        if (recpos == 8 && inPacket) { recpos = 0; pkt[packetpos++] = recbyte; }
                    }
                    else if (onecount == 5) { }
                    else if (onecount == 6) { inPacket = !inPacket; packetpos = 0; recpos = 0; }
                    else Resync();
                    onecount = 0;
                }
                if (packetpos >= PKT_LEN) { rc = extract(pkt); Resync(); }
            }
            return rc;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Voltcraft EnergyCount 3000 (ec3k)", Modulation = Modulation.FskPcm, Short = 50, Long = 50, Tolerance = 5, Gap = 3000, Reset = 5000, Decode = bb => Run(bb, decode) });
        }
    }
}
