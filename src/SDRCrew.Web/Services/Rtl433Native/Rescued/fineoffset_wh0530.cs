// Hand port of the Fine Offset WH0530 / Alecto WS-1200 v1 / v2 / v2-DCF decoders of rtl_433 src/devices/fineoffset.c (GPL-2.0-or-later).
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_fineoffset_wh0530
    {
        private static int ws1200v1(BitBuffer bb)
        {
            var r0 = bb.Bb[0];
            if (bb.BitsPerRow[0] != 63 || (r0[0] >> 1) != 0x7F || (r0[1] >> 5) != 0x3) return DECODE_ABORT_LENGTH;
            var b = new byte[8]; bb.ExtractBytes(0, 7, b, 56);
            if (crc8(b, 7, 0x31, 0) != 0) return DECODE_FAIL_MIC;
            var id = ((b[0] & 0x0f) << 4) | (b[1] >> 4); var low = (b[1] >> 3) & 1;
            var tempRaw = (b[1] & 7) << 8 | b[2]; var t = (tempRaw - 400) * 0.1f;
            var rain = (b[4] << 8 | b[3]) * 0.3f;
            Emit(new Rtl433Message().A("model", "Alecto-WS1200v1").A("id", id).A("battery_ok", low == 0 ? 1 : 0).A("temperature_C", t).A("rain_mm", rain).A("mic", "CRC"));
            return 1;
        }

        private static int ws1200v2_dcf(BitBuffer bb)
        {
            var r0 = bb.Bb[0];
            if (bb.BitsPerRow[0] != 95 || (r0[0] >> 1) != 0x7F || (r0[1] >> 1) != 0x52) return DECODE_ABORT_LENGTH;
            var b = new byte[12]; bb.ExtractBytes(0, 7, b, 88);
            if (crc8(b, 10, 0x31, 0) != 0) return DECODE_FAIL_MIC;
            if (((add_bytes(b, 10) - b[10]) & 0xff) != 0) return DECODE_FAIL_MIC;
            int id = b[1], low = (b[2] >> 7) & 1, y = b[4] + 0x2000;
            var clock = $"{y:x4}-{b[5]:x2}-{b[6]:x2}T{b[7]:x2}:{b[8]:x2}:{b[9]:x2}";
            Emit(new Rtl433Message().A("model", "Alecto-WS1200v2").A("id", id).A("battery_ok", low == 0 ? 1 : 0).A("radio_clock", clock).A("mic", "CRC"));
            return 1;
        }

        private static int ws1200v2(BitBuffer bb)
        {
            var r0 = bb.Bb[0];
            if (bb.BitsPerRow[0] != 95 || (r0[0] >> 1) != 0x7F || (r0[1] >> 5) != 0x3) return ws1200v2_dcf(bb);
            var b = new byte[12]; bb.ExtractBytes(0, 7, b, 88);
            if (crc8(b, 7, 0x31, 0) != 0) return DECODE_FAIL_MIC;
            if (((add_bytes(b, 7) - b[7]) & 0xff) != 0) return DECODE_FAIL_MIC;
            var id = ((b[0] & 0x0f) << 4) | (b[1] >> 4); var low = (b[1] >> 3) & 1;
            var tempRaw = (b[1] & 7) << 8 | b[2]; var t = (tempRaw - 400) * 0.1f;
            var rain = (b[4] << 8 | b[3]) * 0.3f;
            Emit(new Rtl433Message().A("model", "Alecto-WS1200v2").A("id", id).A("battery_ok", low == 0 ? 1 : 0).A("temperature_C", t).A("rain_mm", rain).A("mic", "CRC"));
            return 1;
        }

        private static int wh0530(BitBuffer bb)
        {
            if (bb.BitsPerRow[0] == 63) return ws1200v1(bb);
            if (bb.BitsPerRow[0] == 95) return ws1200v2(bb);
            if (bb.BitsPerRow[0] != 71) return DECODE_ABORT_LENGTH;
            var r0 = bb.Bb[0];
            if ((r0[0] >> 1) != 0x7F || (r0[1] >> 5) != 0x3) return DECODE_ABORT_EARLY;
            var b = new byte[9]; bb.ExtractBytes(0, 7, b, 64);
            if (crc8(b, 7, 0x31, 0) != 0 || ((add_bytes(b, 7) & 0xff) - b[7]) != 0) return DECODE_FAIL_MIC;
            var id = ((b[0] & 0x0f) << 4) | (b[1] >> 4); var low = (b[1] >> 3) & 1;
            var tempRaw = (b[1] & 7) << 8 | b[2]; var t = (tempRaw - 400) * 0.1f;
            var rain = (b[4] << 8 | b[3]) * 0.3f;
            Emit(new Rtl433Message().A("model", "Fineoffset-WH0530").A("id", id).A("battery_ok", low == 0 ? 1 : 0).A("temperature_C", t).A("rain_mm", rain).A("mic", "CRC"));
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Fine Offset Electronics, WH0530 Temperature/Rain Sensor", Modulation = Modulation.OokPwm, Short = 504, Long = 1480, Reset = 1200, Decode = bb => Run(bb, wh0530) });
        }
    }
}
