// Hand port of bresser_3ch_v0 of rtl_433 src/devices/bresser_3ch.c (GPL-2.0-or-later). No integrity check, so off by default like the original.
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_bresser_3ch_v0
    {
        private static int decode(BitBuffer bb)
        {
            var r = bb.FindRepeatedRow(2, 52);
            if (r < 0 || bb.BitsPerRow[r] != 52) return DECODE_ABORT_LENGTH;
            var b = bb.Bb[r];
            if ((b[3] >> 4) != 0xf || (b[4] & 0x0f) != 0 || b[5] != 0 || (b[6] & 0xf0) != 0) return DECODE_FAIL_SANITY;
            int id = b[0], flags = b[1] >> 4;
            var channel = ((flags >> 3) & 1) | (((flags >> 2) & 1) << 1);
            var batteryLow = flags & 1;
            var tempRaw = (short)((((b[1] & 0x0f) << 8) | b[2]) << 4) >> 4;
            var humidity = ((b[3] & 0x0f) << 4) | (b[4] >> 4);
            if (id == 0x00 || id == 0xff || channel == 0 || humidity > 100) return DECODE_FAIL_SANITY;
            Emit(new Rtl433Message().A("model", "Bresser-3CHv0").A("id", id).A("channel", channel).A("battery_ok", batteryLow == 0 ? 1 : 0).A("temperature_C", tempRaw * 0.1f).A("humidity", humidity));
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Bresser Thermo-/Hygro-Sensor 3CH, V0 format", Modulation = Modulation.OokPpm, Short = 990, Long = 1980, Gap = 3000, Reset = 6000, Tolerance = 300, Disabled = true, Decode = bb => Run(bb, decode) });
        }
    }
}
