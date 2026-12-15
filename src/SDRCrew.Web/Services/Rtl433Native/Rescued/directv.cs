// Hand port of rtl_433 src/devices/directv.c (GPL-2.0-or-later).
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_directv
    {
        private const int ROW_BITLEN_MIN = 44, ROW_BITLEN_MAX = 99, ROW_SYNC_SHORT_LEN = 5, DTV_BITLEN_MAX = 40;
        private static readonly Dictionary<int, string> labels = new()
        {
            { 0x01, "1" },
            { 0x02, "2" },
            { 0x03, "3" },
            { 0x04, "4" },
            { 0x05, "5" },
            { 0x06, "6" },
            { 0x07, "7" },
            { 0x08, "8" },
            { 0x09, "9" },
            { 0x0D, "CH UP" },
            { 0x0E, "CH DOWN" },
            { 0x0F, "CH PREV" },
            { 0x10, "PWR" },
            { 0x11, "0" },
            { 0x12, "DASH" },
            { 0x13, "ENTER" },
            { 0x14, "DASH REPEAT" },
            { 0x15, "ENTER REPEAT" },
            { 0x20, "MENU" },
            { 0x21, "UP" },
            { 0x22, "DOWN" },
            { 0x23, "LEFT" },
            { 0x24, "RIGHT" },
            { 0x25, "SELECT" },
            { 0x26, "EXIT" },
            { 0x27, "BACK" },
            { 0x28, "GUIDE" },
            { 0x29, "ACTIVE" },
            { 0x2A, "LIST" },
            { 0x2B, "LIST REPEAT" },
            { 0x2C, "INFO REPEAT" },
            { 0x2D, "GUIDE REPEAT" },
            { 0x2E, "INFO" },
            { 0x30, "VCR PLAY" },
            { 0x31, "VCR STOP" },
            { 0x32, "VCR PAUSE" },
            { 0x33, "VCR RWD" },
            { 0x34, "VCR FFD" },
            { 0x35, "VCR REC" },
            { 0x36, "VCR BACK" },
            { 0x37, "VCR SKIP" },
            { 0x38, "VCR SKIP REPEAT" },
            { 0x3A, "VCR PLAY REPEAT" },
            { 0x3B, "VCR PAUSE REPEAT" },
            { 0x3C, "VCR RWD REPEAT" },
            { 0x3D, "VCR FFD REPEAT" },
            { 0x3E, "VCR REC REPEAT" },
            { 0x3F, "VCR BACK REPEAT" },
            { 0x41, "RED" },
            { 0x42, "YELLOW" },
            { 0x43, "GREEN" },
            { 0x44, "BLUE" },
            { 0x45, "MENU REPEAT" },
            { 0x46, "ACTIVE REPEAT" },
            { 0x4A, "RED REPEAT" },
            { 0x4B, "YELLOW REPEAT" },
            { 0x4C, "GREEN REPEAT" },
            { 0x4D, "BLUE REPEAT" },
            { 0x51, "TV: VCR ALERT" },
            { 0x59, "VOLUME ALERT" },
            { 0x5A, "AV1/AV2/TV: IR ALERT 1" },
            { 0x5B, "DTV: IR ALERT" },
            { 0x5C, "AV1/AV2/TV: IR ALERT 2" },
            { 0x5D, "TV: DTV ALERT" },
            { 0x5E, "AV1: DTV ALERT" },
            { 0x5F, "AV2: DTV ALERT" },
            { 0x60, "0 REPEAT" },
            { 0x61, "1 REPEAT" },
            { 0x62, "2 REPEAT" },
            { 0x63, "3 REPEAT" },
            { 0x64, "4 REPEAT" },
            { 0x65, "5 REPEAT" },
            { 0x66, "6 REPEAT" },
            { 0x67, "7 REPEAT" },
            { 0x68, "8 REPEAT" },
            { 0x69, "9 REPEAT" },
            { 0x73, "FORMAT" },
            { 0x75, "FORMAT REPEAT" },
            { 0x80, "DTV: DTV&TV POWER ON" },
            { 0x81, "DTV: DTV&TV POWER OFF" },
            { 0xD6, "SELECT RELEASE" }
        };
        private static string label(int id) => labels.TryGetValue(id, out var s) ? s : "unknown";

        private static void set_bit(byte[] row, int idx, int val) { if (val == 0) row[idx >> 3] &= (byte)~(1 << (7 - (idx & 7))); else row[idx >> 3] |= (byte)(1 << (7 - (idx & 7))); }

        private static int dpwm_decode(byte[] bitrow, int bit_len, int start, byte[] buf, out int sync_pos, out int sync_len)
        {
            var pos = -1; var cur = -1; sync_pos = start; sync_len = 0; var inSync = true; var prev = 0xff;
            for (var p = start; p < bit_len; p++)
            {
                var b = (bitrow[p >> 3] >> (7 - (p & 7))) & 1;
                if (b == prev) { if (++cur > 1) inSync = true; }
                else
                {
                    if (inSync) { sync_len = cur + 1; sync_pos = p - cur - 1; pos = -1; inSync = false; }
                    else { if (pos >= 0) set_bit(buf, pos, cur); pos++; }
                    cur = 0;
                }
                prev = b;
            }
            if (inSync) pos -= 1;
            if (pos < 0) pos = 0;
            return pos;
        }

        private static int decode(BitBuffer bb)
        {
            var bit_len = bb.BitsPerRow[0];
            if (bit_len < ROW_BITLEN_MIN || bit_len > ROW_BITLEN_MAX) return DECODE_FAIL_SANITY;
            var bitrow = new byte[16]; bb.ExtractBytes(0, 0, bitrow, bit_len);
            var d = new byte[16];
            var n = dpwm_decode(bitrow, bit_len, 0, d, out _, out var sync_len);
            if (n != DTV_BITLEN_MAX) return DECODE_ABORT_LENGTH;
            if (d[0] != 0x10) return DECODE_FAIL_SANITY;
            var c1 = ((d[0] >> 4) + (d[0] & 0x0F) + (d[1] >> 4) + (d[1] & 0x0F) + (d[2] >> 4) + (d[2] & 0x0F) + (d[3] >> 4) + (d[3] & 0x0F) + (d[4] >> 4)) & 0x0F;
            if (c1 != (d[4] & 0x0F)) return DECODE_FAIL_MIC;
            var devId = d[1] << 12 | d[2] << 4 | d[3] >> 4;
            if (devId > 999999) return DECODE_FAIL_SANITY;
            var button = (d[3] << 4 | d[4] >> 4) & 0xFF;
            Emit(new Rtl433Message().A("model", "DirecTV-RC66RX").A("id", devId).A("button_id", button).A("button_name", label(button))
                .A("event", sync_len > ROW_SYNC_SHORT_LEN ? "INITIAL" : "REPEAT").A("mic", "CHECKSUM"));
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "DirecTV RC66RX Remote Control", Modulation = Modulation.FskPcm, Short = 600, Long = 600, Gap = 30000, Reset = 50000, Decode = bb => Run(bb, decode) });
        }
    }
}
