// Hand port of rtl_433 src/devices/arad_ms_meter.c (Arad / Master Meter Dialog3G water meters, GPL-2.0-or-later). The optional serial filter, gear and
// unit overrides of the original (decoder arguments) are not offered: the meter is identified from its own flags, as the original does without them.
using System;
using System.Collections.Generic;
using System.Globalization;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_arad_ms_meter
    {
        private const ulong MASK = 0xffffffffffUL, KEY = 0x3037889dd8UL, GEN39 = 0x00014013f8UL, GEN31 = 0x201080d890UL, GEN23 = 0x00018f36c8UL;
        private static readonly byte[] sync4 = { 0xf5, 0x13, 0x85, 0x37 };
        private static readonly ulong[] keys = Build();

        private static ulong Roll(ulong key)
        {
            var next = (key << 1) & MASK;
            if ((key & (1UL << 39)) != 0) next ^= GEN39;
            if ((key & (1UL << 31)) != 0) next ^= GEN31;
            if ((key & (1UL << 23)) != 0) next ^= GEN23;
            return next;
        }

        private static ulong[] Build() { var k = new ulong[88]; var key = KEY; for (var j = 87; j >= 0; --j) { k[j] = key; key = Roll(key); } return k; }

        private static ulong Checksum(byte[] b)
        {
            ulong sum = 0;
            for (var n = 0; n < 11; n++) for (var i = 0; i < 8; i++) if (((b[n] >> (7 - i)) & 1) != 0) sum ^= keys[n * 8 + i];
            return sum;
        }

        private static void Flip(byte[] b, int bit) => b[bit / 8] ^= (byte)(1u << (7 - bit % 8));

        // 1..3 flipped payload bits are located by matching the checksum difference against the XOR of 1, 2 or 3 keys; -1 if hopeless
        private static int Correct(byte[] b, ulong syndrome)
        {
            for (var i = 0; i < 88; i++) if (keys[i] == syndrome) { Flip(b, i); return 1; }
            for (var i = 0; i < 88; i++) for (var j = i + 1; j < 88; j++) if ((keys[i] ^ keys[j]) == syndrome) { Flip(b, i); Flip(b, j); return 2; }
            for (var i = 0; i < 88; i++) for (var j = i + 1; j < 88; j++) { var x = keys[i] ^ keys[j]; for (var k = j + 1; k < 88; k++) if ((x ^ keys[k]) == syndrome) { Flip(b, i); Flip(b, j); Flip(b, k); return 3; } }
            return -1;
        }

        private static int decode(BitBuffer bb)
        {
            if (bb.NumRows > 1) return DECODE_FAIL_SANITY;
            var bits = bb.BitsPerRow[0];
            if (bits < 18 * 8) return DECODE_ABORT_LENGTH;
            var matchPos = bb.Search(0, 0, sync4, 32);
            if (matchPos + 32 > bits) return DECODE_ABORT_LENGTH;
            var uidStart = matchPos - 16; if (uidStart < 0) uidStart = 0;
            var payloadStart = matchPos + 32;
            if (payloadStart + 128 > bits) return DECODE_ABORT_LENGTH;
            var uidBits = payloadStart - uidStart; if (uidBits > 56) uidBits = 56;
            bb.Invert();
            var u = new byte[8]; bb.ExtractBytes(0, uidStart, u, uidBits);
            var uidStr = Convert.ToHexString(u, 0, (uidBits + 7) / 8).ToLowerInvariant();
            var b = new byte[18]; bb.ExtractBytes(0, payloadStart, b, 128);
            var xorRaw = ((ulong)b[11] << 32) | ((ulong)b[12] << 24) | ((ulong)b[13] << 16) | ((ulong)b[14] << 8) | b[15];
            var xorCal = Checksum(b); var corrections = 0;
            if (xorRaw != xorCal) { corrections = Correct(b, xorRaw ^ xorCal); if (corrections < 0) return DECODE_FAIL_MIC; }
            var leaking = (b[0] & 0x20) >> 5;
            var serno = (uint)b[1] | ((uint)b[2] << 8) | ((uint)b[3] << 16);
            int suffix = b[4], flags1 = b[5], flags2 = b[10];
            var wread = (uint)b[6] | ((uint)b[7] << 8) | ((uint)b[8] << 16);
            var scale = 0.1f; var unit = "m3";
            if (suffix == 0x00 && (flags1 == 0x00 || flags1 == 0x40)) { scale = 0.01f; unit = "m3"; }
            else if (suffix == 0x27 && flags1 == 0x00) { scale = 0.1f; unit = "gal"; }
            var volume = wread * scale;
            Emit(new Rtl433Message().A("model", "AradMsMeter-Dialog3G").A("id", serno.ToString("D8") + "-" + suffix.ToString("x2")).A("uid", uidStr).A("leaking", leaking)
                .A("flags1", flags1).A("gear", (double)scale).A("volume", volume).A("unit", unit).A("flags2", flags2).A("corrections", corrections).A("mic", "CHECKSUM"));
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Arad/Master Meter Dialog3G water utility meter", Modulation = Modulation.FskManchesterZeroBit, Short = 8.4f, Long = 8.4f, Reset = 100, Decode = bb => Run(bb, decode) });
        }
    }
}
