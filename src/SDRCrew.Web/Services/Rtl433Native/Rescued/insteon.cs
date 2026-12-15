// Hand port of rtl_433 src/devices/insteon.c (GPL-2.0-or-later).
using System;
using System.Collections.Generic;
using System.Text;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_insteon
    {
        private static readonly byte[] preamble = { 0xCE, 0xAA };
        private const int PACKET_MIN = 10, PACKET_MAX = 13, PACKET_MIN_EXT = 23, PACKET_MAX_EXT = 32, PREAMBLE_LEN = 16;
        private const int BITLEN_MIN = PACKET_MIN * 28 + 2;
        private static readonly string[] msgText = { "Direct Message", "ACK of Direct Message", "Group Cleanup Direct Message", "ACK of Group Cleanup Direct Message", "Broadcast Message", "NAK of Direct Message", "Group Broadcast Message", "NAK of Group Cleanup Direct Message" };

        private static byte gen_ext_crc(byte[] d) { byte r = 0; for (var i = 7; i < 22; i++) r += d[i]; r = (byte)~r; r = (byte)(r + 1); return r; }
        private static byte gen_crc(byte[] d) { byte r = 0; for (var i = 0; i < 9; i++) { r ^= d[i]; r ^= (byte)(((r ^ (r << 1)) & 0x0F) << 4); } return r; }

        private static int parse(BitBuffer bits, int row, int start_pos)
        {
            var results = new byte[40]; var len = 0;
            var i_bits = new BitBuffer(); var d_bits = new BitBuffer();
            start_pos += 7;
            var next = bits.ManchesterDecode(row, start_pos, i_bits, 5);
            int pkt_i = reverse8(i_bits.Bb[0][0]);
            next = bits.ManchesterDecode(row, next, d_bits, 8);
            int pkt_d = reverse8(d_bits.Bb[0][0]);
            results[len++] = (byte)pkt_d;
            if (pkt_i != 31) return DECODE_ABORT_EARLY;
            var two = new byte[4]; bits.ExtractBytes(row, start_pos + 26, two, 2);
            if (two[0] != 0xc0) return DECODE_FAIL_SANITY;
            var extended = 0; var maxLen = PACKET_MAX; var minLen = PACKET_MIN;
            if ((results[0] & 0x10) != 0) { extended = 1; maxLen = PACKET_MAX_EXT; minLen = PACKET_MIN_EXT; }
            var prev_i = 33;
            for (var j = 1; j < maxLen; j++)
            {
                start_pos += 28;
                i_bits.Clear(); d_bits.Clear();
                next = bits.ManchesterDecode(row, start_pos, i_bits, 5);
                next = bits.ManchesterDecode(row, next, d_bits, 8);
                if (next - start_pos != 26) break;
                pkt_i = reverse8(i_bits.Bb[0][0]); pkt_d = reverse8(d_bits.Bb[0][0]);
                results[len++] = (byte)pkt_d;
                if (pkt_i < prev_i) prev_i = pkt_i; else return DECODE_ABORT_EARLY;
            }
            if (len < minLen) return 0;
            var crc = extended != 0 ? gen_ext_crc(results) : gen_crc(results);
            if (results[minLen - 1] != crc) return DECODE_FAIL_MIC;

            var to = $"{results[3]:X2}{results[2]:X2}{results[1]:X2}";
            var from = $"{results[6]:X2}{results[5]:X2}{results[4]:X2}";
            var cmd = new StringBuilder(); var cmdArr = new List<int>();
            for (var j = 7; j < minLen - 1; j++) { cmd.Append($"{results[j]:X2} "); cmdArr.Add(results[j]); }
            var payload = new StringBuilder(); for (var j = 0; j < len; j++) payload.Append($"{results[j]:X2}");
            var formatted = $"{results[0]:X2} : {to} : {from} : {cmd} {results[minLen - 1]:X2}";
            var hopsmax = results[0] & 3; var hopsleft = (results[0] >> 2) & 3;
            var type = (results[0] >> 5) & 7;
            Emit(new Rtl433Message().A("model", "Insteon").A("from_id", from).A("to_id", to).A("msg_type", type).A("msg_str", msgText[type]).A("extended", extended)
                .A("hopsmax", hopsmax).A("hopsleft", hopsleft).A("formatted", formatted).A("mic", "CRC").A("payload", payload.ToString()).A("cmd_dat", string.Join(",", cmdArr)));
            return 1;
        }

        private static int callback(BitBuffer bb)
        {
            var ret_value = 0; var fail = 0;
            bb.Invert();
            for (var row = 0; row < bb.NumRows; row++)
            {
                var bit_index = 0;
                if (bb.BitsPerRow[row] < BITLEN_MIN) { fail = DECODE_ABORT_LENGTH; continue; }
                while (true)
                {
                    if (bb.BitsPerRow[row] - bit_index < BITLEN_MIN) break;
                    var s = bb.Search(row, bit_index, preamble, PREAMBLE_LEN);
                    if (s >= bb.BitsPerRow[row]) break;
                    var ret = parse(bb, row, s);
                    if (ret > 0) { ret_value += ret; bit_index = s + BITLEN_MIN; }
                    else { if (ret < 0) fail = ret; bit_index = s + PREAMBLE_LEN; }
                }
            }
            return ret_value > 0 ? 1 : fail;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Insteon", Modulation = Modulation.FskPcm, Short = 110, Long = 110, Gap = 500, Tolerance = 15, Reset = 1000, Decode = bb => Run(bb, callback) });
        }
    }
}
