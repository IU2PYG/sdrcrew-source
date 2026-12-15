// Hand port of fineoffset_WH5RB_decode of rtl_433 src/devices/fineoffset.c (Agimex Rosenborg 66796, GPL-2.0-or-later). Off by default like the original (it collides with the WH2/WH5 protocol).
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_fineoffset_wh5rb
    {
        private static int decode(BitBuffer bb)
        {
            if (bb.BitsPerRow[0] != 47 || bb.Bb[0][0] != 0xFE) return DECODE_ABORT_EARLY;
            var b = new byte[8]; bb.ExtractBytes(0, 7, b, 40);
            if (b[4] != crc8(b, 4, 0x31, 0)) return DECODE_FAIL_MIC;
            if ((b[0] >> 4) != 4) return DECODE_FAIL_SANITY;
            var id = ((b[0] & 0x0F) << 4) | ((b[1] & 0xF0) >> 4);
            var raw = ((b[1] & 0x0F) << 8) | b[2];
            if ((raw & 0x800) != 0) { raw &= 0x7FF; raw = -raw; }
            var m = new Rtl433Message().A("model", "Rosenborg-66796").A("id", id).A("temperature_C", raw * 0.1f);
            if (b[3] != 0xff) m.A("humidity", (int)b[3]);
            m.A("mic", "CRC");
            Emit(m);
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Agimex Rosenborg 66796 (collides with Fine Offset Electronics WH5) Temperature/Humidity Sensor", Modulation = Modulation.OokPwm, Short = 500, Long = 1500, Reset = 1200, Tolerance = 160, Disabled = true, Decode = bb => Run(bb, decode) });
        }
    }
}
