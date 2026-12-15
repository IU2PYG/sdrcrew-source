// Hand port of rtl_433 src/devices/funkbus.c (GPL-2.0-or-later).
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_funkbus
    {
        private static uint get_bits_reflect(byte[] row, int start, int len)
        {
            var end = start + len - 1; uint result = 0, mask = 1;
            for (; start <= end; mask <<= 1) if (bitrow_get_bit(row, start++) != 0) result |= mask;
            return result;
        }

        private static byte calc_checksum(byte[] row, int len)
        {
            var full = len / 8; var left = len % 8;
            var x = xor_bytes(row, full);
            var mask = (byte)(0xff << (8 - left));
            x ^= (byte)(row[full] & mask);
            var nib = ((x & 0xF0) >> 4) ^ (x & 0x0F);
            var result = 0;
            if ((nib & 8) != 0) result ^= 0x8C;
            if ((nib & 4) != 0) result ^= 0x32;
            if ((nib & 2) != 0) result ^= 0xC8;
            if ((nib & 1) != 0) result ^= 0x23;
            result &= 0xF;
            result |= parity8(x) << 4;
            return (byte)result;
        }

        private static int decode(BitBuffer bb)
        {
            var events = 0;
            for (var row = 0; row < bb.NumRows; row++)
            {
                if (bb.BitsPerRow[row] < 48) return DECODE_ABORT_LENGTH;
                var b = bb.Bb[row];
                var typ = get_bits_reflect(b, 0, 4); var sub = get_bits_reflect(b, 4, 4);
                if (typ != 4 || sub != 3) return DECODE_ABORT_EARLY;
                var sn = (int)get_bits_reflect(b, 8, 20); var bat = get_bits_reflect(b, 30, 1); var command = (int)get_bits_reflect(b, 33, 3);
                var group = (int)get_bits_reflect(b, 36, 2); var action = (int)get_bits_reflect(b, 39, 2); var repeat = (int)get_bits_reflect(b, 41, 1);
                var longpress = (int)get_bits_reflect(b, 42, 1); var parity = (int)get_bits_reflect(b, 43, 1); var check = (int)get_bits_reflect(b, 44, 4);
                var cs = calc_checksum(b, 43);
                if (check != reflect4(cs & 0xF) || parity != (cs >> 4)) return DECODE_FAIL_MIC;
                Emit(new Rtl433Message().A("model", "Funkbus-Remote").A("id", sn).A("battery_ok", bat != 0 ? 0 : 1).A("command", command).A("group", group).A("action", action)
                    .A("repeat", repeat).A("longpress", longpress).A("mic", "CHECKSUM"));
                events++;
            }
            return events;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Funkbus / Instafunk (Berker, Gira, Jung)", Modulation = Modulation.OokDmc, Short = 500, Long = 1000, Reset = 2000, Gap = 1500, Sync = 4000, Tolerance = 300, Decode = bb => Run(bb, decode) });
        }
    }
}
