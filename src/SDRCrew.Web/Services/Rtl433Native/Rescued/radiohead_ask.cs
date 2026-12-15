// Hand port of rtl_433 src/devices/radiohead_ask.c (GPL-2.0-or-later): RadioHead ASK and Sensible Living Mini-Plant Moisture Sensor.
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_radiohead_ask
    {
        private const int MAX_PAYLOAD = 67, HEADER_LEN = 4, MAX_MESSAGE = MAX_PAYLOAD - HEADER_LEN - 3;
        private static readonly byte[] symbols = { 0x0d, 0x0e, 0x13, 0x15, 0x16, 0x19, 0x1a, 0x1c, 0x23, 0x25, 0x26, 0x29, 0x2a, 0x2c, 0x32, 0x34 };
        private static readonly byte[] initPattern = { 0x55, 0x55, 0x55, 0x51, 0xcd };

        private static int symbol_6to4(int symbol)
        {
            for (var i = (symbol >> 2) & 8; i < 16; i++) if (symbol == symbols[i]) return i;
            return 0xFF;
        }

        private static int extract(BitBuffer bb, int row, byte[] payload)
        {
            var len = bb.BitsPerRow[row]; var msgLen = MAX_MESSAGE;
            var pos = bb.Search(row, 0, initPattern, 40);
            if (pos == len) return DECODE_ABORT_EARLY;
            var nb = 0; pos += 40; var rx = new byte[4];
            for (; pos < len && nb < msgLen; pos += 12)
            {
                bb.ExtractBytes(row, pos, rx, 16);
                rx[0] = reverse8(rx[0]); rx[1] = reverse8(rx[1]);
                rx[1] = (byte)(((rx[1] & 0x0F) << 2) + (rx[0] >> 6));
                rx[0] &= 0x3F;
                var hi = symbol_6to4(rx[0]); if (hi > 0xF) return DECODE_FAIL_SANITY;
                var lo = symbol_6to4(rx[1]); if (lo > 0xF) return DECODE_FAIL_SANITY;
                var by = (byte)(hi << 4 | lo);
                payload[nb] = by;
                if (nb == 0) { msgLen = by; if (msgLen < 2 || msgLen > MAX_MESSAGE) break; }
                nb++;
            }
            if (msgLen < 2) return DECODE_ABORT_LENGTH;
            if (msgLen > MAX_MESSAGE) return DECODE_ABORT_LENGTH;
            var crc = (payload[msgLen - 1] << 8) | payload[msgLen - 2];
            var re = (ushort)~crc16lsb(payload, msgLen - 2, 0x8408, 0xFFFF);
            if (re != crc) return DECODE_FAIL_MIC;
            return msgLen;
        }

        private static int radiohead(BitBuffer bb)
        {
            var p = new byte[MAX_PAYLOAD + 1];
            var msgLen = extract(bb, 0, p);
            if (msgLen <= 0) return msgLen;
            var dataLen = msgLen - HEADER_LEN - 3;
            if (dataLen <= 0) return DECODE_FAIL_SANITY;
            var arr = new int[dataLen]; for (var j = 0; j < dataLen; j++) arr[j] = p[5 + j];
            Emit(new Rtl433Message().A("model", "RadioHead-ASK").A("len", dataLen).A("to", (int)p[1]).A("from", (int)p[2]).A("id", (int)p[3]).A("flags", (int)p[4])
                .A("payload", string.Join(",", arr)).A("mic", "CRC"));
            return 1;
        }

        private static int sensible(BitBuffer bb)
        {
            var p = new byte[MAX_PAYLOAD + 1];
            var msgLen = extract(bb, 0, p);
            if (msgLen <= 0) return msgLen;
            Emit(new Rtl433Message().A("model", "SensibleLiving-Moisture").A("house_id", (int)p[1]).A("module_id", (p[2] << 8) | p[3]).A("sensor_type", (int)p[4])
                .A("sensor_count", (int)p[5]).A("alarms", (int)p[6]).A("sensor_value", (p[7] << 8) | p[8]).A("battery_mV", ((p[9] << 8) | p[10]) * 10).A("mic", "CRC"));
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Radiohead ASK", Modulation = Modulation.OokPcm, Short = 500, Long = 500, Reset = 2500, Decode = bb => Run(bb, radiohead) });
            l.Add(new DeviceDef { Name = "Sensible Living Mini-Plant Moisture Sensor", Modulation = Modulation.OokPcm, Short = 1000, Long = 1000, Reset = 5000, Decode = bb => Run(bb, sensible) });
        }
    }
}
