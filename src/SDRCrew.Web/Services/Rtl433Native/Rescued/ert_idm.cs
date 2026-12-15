// Hand port of rtl_433 src/devices/ert_idm.c (ERT IDM and NetIDM, GPL-2.0-or-later).
using System;
using System.Collections.Generic;
using System.Text;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_ert_idm
    {
        private const int PACKET_BYTES = 92, PACKET_BITLEN = 720;
        private static readonly byte[] sync = { 0x16, 0xA3, 0x1C };

        private static string meterType(int t) => (t & 0x0f) switch { 4 or 5 or 7 or 8 => "Electric", 0 or 1 or 2 or 9 or 12 => "Gas", 3 or 11 or 13 => "Water", _ => "unknown" };
        private static string hex(byte[] b, int off, int n) { var sb = new StringBuilder("0x"); for (var j = 0; j < n; j++) sb.Append(b[off + j].ToString("X2")); return sb.ToString(); }

        // returns true when the frame is good; err gets the DECODE_* code otherwise (DECODE_ABORT_LENGTH is 0, so 0 cannot mean success)
        private static bool common(BitBuffer bb, byte[] b, out int syncIndex, out int err)
        {
            syncIndex = 0; err = 0;
            if (bb.BitsPerRow[0] < PACKET_BITLEN) { err = DECODE_ABORT_LENGTH; return false; }
            syncIndex = bb.Search(0, 0, sync, 24);
            if (syncIndex >= bb.BitsPerRow[0]) { err = DECODE_ABORT_EARLY; return false; }
            if (bb.BitsPerRow[0] - syncIndex < PACKET_BITLEN) { err = DECODE_ABORT_LENGTH; return false; }
            bb.ExtractBytes(0, syncIndex, b, PACKET_BITLEN);
            var crc = crc16(b.AsSpan(2), 86, 0x1021, 0xD895);
            if (crc != ((b[88] << 8) | b[89])) { err = DECODE_FAIL_MIC; return false; }
            return true;
        }

        private static int idm(BitBuffer bb)
        {
            var b = new byte[PACKET_BYTES + 2];
            if (!common(bb, b, out var si, out var err)) return err;
            var packetCrc = (b[88] << 8) | b[89];
            var serial = ((uint)b[7] << 24) | ((uint)b[8] << 16) | ((uint)b[9] << 8) | b[10];
            var last = ((uint)b[27] << 24) | ((uint)b[28] << 16) | ((uint)b[29] << 8) | b[30];
            var diffs = new int[47]; var pos = si + 31 * 8; var tmp = new byte[4];
            for (var j = 0; j < 47; j++) { Array.Clear(tmp); bb.ExtractBytes(0, pos, tmp, 9); diffs[j] = (tmp[0] << 1) | (tmp[1] >> 7); pos += 9; }
            Emit(new Rtl433Message().A("model", "IDM").A("id", (int)serial).A("PacketTypeID", "0x" + b[2].ToString("X2")).A("PacketLength", (int)b[3]).A("ApplicationVersion", (int)b[5])
                .A("ERTType", (int)b[6]).A("ERTSerialNumber", (int)serial).A("ConsumptionIntervalCount", (int)b[11]).A("ModuleProgrammingState", (int)b[12])
                .A("TamperCounters", hex(b, 13, 6)).A("AsynchronousCounters", (b[19] << 8) | b[20]).A("PowerOutageFlags", hex(b, 21, 6)).A("LastConsumptionCount", (int)last)
                .A("DifferentialConsumptionIntervals", string.Join(",", diffs)).A("TransmitTimeOffset", (b[84] << 8) | b[85]).A("MeterIdCRC", (b[86] << 8) | b[87])
                .A("PacketCRC", packetCrc).A("MeterType", meterType(b[6])).A("mic", "CRC"));
            return 1;
        }

        private static int netidm(BitBuffer bb)
        {
            var b = new byte[PACKET_BYTES + 2];
            if (!common(bb, b, out var si, out var err)) return err;
            var packetCrc = (b[88] << 8) | b[89];
            var serial = ((uint)b[7] << 24) | ((uint)b[8] << 16) | ((uint)b[9] << 8) | b[10];
            var lastGen = ((uint)(b[26] << 16)) | ((uint)b[27] << 8) | b[28];
            var last = ((uint)b[32] << 24) | ((uint)b[33] << 16) | ((uint)b[34] << 8) | b[35];
            var diffs = new int[27]; var pos = si + 36 * 8; var tmp = new byte[4];
            for (var j = 0; j < 27; j++) { Array.Clear(tmp); bb.ExtractBytes(0, pos, tmp, 14); diffs[j] = (tmp[0] << 6) | (tmp[1] >> 2); pos += 14; }
            Emit(new Rtl433Message().A("model", "NETIDM").A("id", (int)serial).A("PacketTypeID", "0x" + b[2].ToString("X2")).A("PacketLength", (int)b[3]).A("ApplicationVersion", (int)b[5])
                .A("ERTType", (int)b[6]).A("ERTSerialNumber", (int)serial).A("ConsumptionIntervalCount", (int)b[11]).A("ModuleProgrammingState", (int)b[12])
                .A("TamperCounters", hex(b, 13, 6)).A("Unknown_field_1", hex(b, 19, 7)).A("LastGenerationCount", (int)lastGen).A("Unknown_field_2", hex(b, 29, 3))
                .A("LastConsumptionCount", (int)last).A("DifferentialConsumptionIntervals", string.Join(",", diffs)).A("TransmitTimeOffset", (b[84] << 8) | b[85])
                .A("MeterIdCRC", (b[86] << 8) | b[87]).A("PacketCRC", packetCrc).A("MeterType", meterType(b[6])).A("mic", "CRC"));
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "ERT Interval Data Message (IDM)", Modulation = Modulation.OokManchesterZeroBit, Short = 30, Long = 0, Gap = 20000, Reset = 20000, Decode = bb => Run(bb, idm) });
            l.Add(new DeviceDef { Name = "ERT Interval Data Message (IDM) for Net Meters", Modulation = Modulation.OokManchesterZeroBit, Short = 30, Long = 0, Gap = 20000, Reset = 20000, Decode = bb => Run(bb, netidm) });
        }
    }
}
