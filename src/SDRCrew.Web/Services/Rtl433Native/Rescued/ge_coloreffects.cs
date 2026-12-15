// Hand port of rtl_433 src/devices/ge_coloreffects.c (GPL-2.0-or-later).
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_ge_coloreffects
    {
        private static readonly byte[] pre1 = { 0xcc, 0xff, 0x00 };
        private static readonly byte[] pre2 = { 0xcc, 0xfe, 0x00 };

        // 10 = 0, 1100 = 1
        private static void ge_decode(BitBuffer inb, int row, int start, BitBuffer outb)
        {
            var len = inb.BitsPerRow[row]; var ipos = start;
            while (ipos < len)
            {
                var b1 = inb.Bit(row, ipos++); var b2 = ipos < len ? inb.Bit(row, ipos++) : 0;
                if (b1 == 1 && b2 == 0) outb.AddBit(0);
                else if (b1 == 1 && b2 == 1)
                {
                    b1 = ipos < len ? inb.Bit(row, ipos++) : 1; b2 = ipos < len ? inb.Bit(row, ipos++) : 1;
                    if (b1 == 0 && b2 == 0) outb.AddBit(1); else break;
                }
                else break;
            }
        }

        private static int decode(BitBuffer bb, int row, int start)
        {
            var pk = new BitBuffer();
            ge_decode(bb, row, start, pk);
            if (pk.BitsPerRow[0] != 17) return DECODE_ABORT_LENGTH;
            var b = pk.Bb[0];
            if ((b[0] & 0xc0) != 0) return DECODE_FAIL_SANITY;
            if ((b[2] & 0x80) != 0) return DECODE_FAIL_SANITY;
            int device_id = b[0]; var command = b[1];
            var cmd = command == 0x5a ? "change" : command == 0xaa ? "on" : command == 0x55 ? "off" : "0x" + command.ToString("x");
            Emit(new Rtl433Message().A("model", "GE-ColorEffects").A("id", device_id).A("command", cmd));
            return 1;
        }

        private static int callback(BitBuffer bb)
        {
            var bitpos = 0; var events = 0; var ret = 0; var len = bb.BitsPerRow[0];
            while (true)
            {
                int found;
                if ((found = bb.Search(0, bitpos, pre1, 24) + 24) + 33 <= len) { }
                else if ((found = bb.Search(0, bitpos, pre1, 23) + 23) + 33 <= len) { }
                else if ((found = bb.Search(0, bitpos, pre2, 23) + 23) + 33 <= len) { }
                else if ((found = bb.Search(0, bitpos, pre2, 22) + 22) + 33 <= len) { }
                else break;
                bitpos = found;
                ret = decode(bb, 0, bitpos);
                if (ret > 0) events += ret;
                bitpos++;
            }
            return events > 0 ? events : ret;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "GE Color Effects", Modulation = Modulation.FskPcm, Short = 52, Long = 52, Reset = 450, Decode = bb => Run(bb, callback) });
        }
    }
}
