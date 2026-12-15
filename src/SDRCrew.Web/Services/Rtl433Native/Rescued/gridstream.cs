// Hand port of rtl_433 src/devices/gridstream.c (Landis & Gyr Gridstream, GPL-2.0-or-later).
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_gridstream
    {
        private static readonly (int value, string location, string provider)[] known =
        {
            (0xe623, "Kansas City MO", "Evergy-Missouri West"), (0x5fd6, "Dallas TX", "Oncor"), (0xD553, "Austin TX", "Austin Energy"), (0x45F8, "Dallas TX", "CoServ"),
            (0x62C1, "Quebec CAN", "Hydro-Quebec"), (0x23D1, "Seattle WA", "Seattle City Light"), (0x2C22, "Santa Barbara CA", "Southern California Edison"),
            (0x142A, "Washington", "Puget Sound Energy"), (0x47F7, "Pennsylvania", "PPL Electric"), (0x22c6, "Long Island NY", "PSEG Long Island"),
            (0x8819, "Alameda CA", "Alameda Municipal Power"), (0x4E2D, "Milwaukee WI", "We Energies"), (0x1D65, "Phoenix AZ", "APS"),
            (0xB9A9, "Mattoon IL", "Coles-Moultrie Electric Co-op"), (0xD1FF, "Newark NJ", "PSEG New Jersey"), (0xba1f, "Burleson TX", "United Cooperative Services"),
        };
        private static readonly byte[] preambleV4 = { 0xAA, 0xAA, 0x00, 0x5F, 0xF0 };
        private static readonly byte[] preambleV5 = { 0xAA, 0xAA, 0x00, 0x7F, 0xF8 };

        // like the original: returns the index of the matching CRC init, DECODE_ABORT_LENGTH (0, which the caller reads as index 0) or DECODE_FAIL_MIC
        private static int checksum(int fullLength, int length, byte[] b, int adjust)
        {
            if (fullLength - 4 + adjust < length) return DECODE_ABORT_LENGTH;
            var crc = (b[2 + length + adjust] << 8) | b[3 + length + adjust];
            for (var i = 0; i < known.Length; i++)
                if (crc16(b.AsSpan(4 + adjust), length - 2, 0x1021, known[i].value) == crc) return i;
            return DECODE_FAIL_MIC;
        }

        private static string h(params byte[] v) { var s = ""; foreach (var x in v) s += x.ToString("x2"); return s; }

        private static int decode(BitBuffer bb)
        {
            var b = new byte[272];
            int decodedLen, version;
            var offset = bb.Search(0, 0, preambleV4, 36) + 36;
            if (offset >= bb.BitsPerRow[0])
            {
                offset = bb.Search(0, 0, preambleV5, 37) + 37;
                if (offset >= bb.BitsPerRow[0]) return DECODE_FAIL_SANITY;
                var n = Math.Min(bb.BitsPerRow[0] - offset, 256 * 10);
                decodedLen = extract_bytes_uart_8n1(bb.Bb[0], offset, n, b); version = 5;
            }
            else
            {
                var n = Math.Min(bb.BitsPerRow[0] - offset, 256 * 10);
                decodedLen = extract_bytes_uart_8n1(bb.Bb[0], offset, n, b); version = 4;
            }
            if (decodedLen < 5) return DECODE_FAIL_SANITY;
            if (b[0] != 0x2A) return 0;
            int subtype = b[1], subMod = 0, streamLen;
            if (subtype == 0xD2) { streamLen = b[2]; subMod = -1; } else streamLen = (b[2] << 8) | b[3];
            int ci = b[4 + subMod];
            if (subtype == 0xD2 && ci == 0x52)
            {
                Emit(new Rtl433Message().A("model", "LandisGyr-GS").A("subtype", subtype).A("protoversion", version).A("ci", ci).A("encrypted", 1));
                return 1;
            }
            var idx = checksum(decodedLen, streamLen, b, subMod);
            if (idx < 0) return DECODE_FAIL_MIC;
            string destWan = "", srcWan = "", srcAddr = "", destAddr = ""; var hasSrcWan = false; uint uptime = 0; var clock = 0;
            if (subtype == 0x55)
            {
                destWan = h(b[5], b[6], b[7], b[8], b[9], b[10]); srcWan = h(b[11], b[12], b[13], b[14], b[15], b[16]); hasSrcWan = true;
                srcAddr = h(b[24], b[25], b[26], b[27]); uptime = ((uint)b[18] << 24) | ((uint)b[19] << 16) | ((uint)b[20] << 8) | b[21];
            }
            else if (subtype == 0xD5)
            {
                destAddr = h(b[5], b[6], b[7], b[8]); srcAddr = h(b[9], b[10], b[11], b[12]);
                if (streamLen == 0x47)
                {
                    clock = (int)(((uint)b[14] << 24) | ((uint)b[15] << 16) | ((uint)b[16] << 8) | b[17]);
                    uptime = ((uint)b[22] << 24) | ((uint)b[23] << 16) | ((uint)b[24] << 8) | b[25];
                    srcWan = h(b[30], b[31], b[32], b[33], b[34], b[35]); hasSrcWan = true;
                }
            }
            var m = new Rtl433Message().A("model", "LandisGyr-GS").A("networkID", known[idx].value.ToString("x4")).A("location", known[idx].location).A("provider", known[idx].provider)
                .A("subtype", subtype).A("protoversion", version).A("ci", ci).A("mic", "CRC");
            if (subtype != 0xD2) m.A("id", srcAddr);
            if (hasSrcWan) m.A("wanaddress", srcWan);
            if (subtype == 0x55) m.A("destaddress", destWan);
            if (subtype == 0xD5) m.A("destaddress", destAddr);
            if (subtype == 0xD5 && streamLen == 0x47) m.A("timestamp", clock);
            if (uptime > 0) m.A("uptime", (int)uptime);
            Emit(m);
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Landis & Gyr Gridstream Power Meters 9.6k", Modulation = Modulation.FskPcm, Short = 104, Long = 104, Reset = 20000, Decode = bb => Run(bb, decode) });
            l.Add(new DeviceDef { Name = "Landis & Gyr Gridstream Power Meters 19.2k", Modulation = Modulation.FskPcm, Short = 52, Long = 52, Reset = 20000, Decode = bb => Run(bb, decode) });
            l.Add(new DeviceDef { Name = "Landis & Gyr Gridstream Power Meters 38.4k", Modulation = Modulation.FskPcm, Short = 22, Long = 22, Reset = 20000, Decode = bb => Run(bb, decode) });
        }
    }
}
