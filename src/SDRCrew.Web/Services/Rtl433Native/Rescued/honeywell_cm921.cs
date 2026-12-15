// Hand port of rtl_433 src/devices/honeywell_cm921.c (Honeywell CM921, subset of Evohome, GPL-2.0-or-later).
using System;
using System.Collections.Generic;
using System.Globalization;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_honeywell_cm921
    {
        private static readonly byte[] preamble = { 0x55, 0x5F, 0xF0, 0x04 };

        private sealed class Msg { public int Header, NumIds, Command, PayloadLength; public byte[][] Ids = new byte[4][]; public byte[] Payload = new byte[256]; }

        private static int parseMsg(BitBuffer bm, Msg msg)
        {
            if (bm.NumRows < 1 || bm.BitsPerRow[0] < 8) return DECODE_ABORT_LENGTH;
            var numBytes = bm.BitsPerRow[0] / 8; var ipos = 0; var bb = bm.Bb[0];
            if ((add_bytes(bb, numBytes) & 0xff) != 0) return DECODE_FAIL_MIC;
            msg.Header = bb[ipos++];
            msg.NumIds = msg.Header == 0x14 ? 1 : msg.Header == 0x18 ? 2 : msg.Header == 0x1c ? 2 : msg.Header == 0x10 ? 2 : msg.Header == 0x3c ? 2 : (msg.Header >> 2) & 3;
            for (var i = 0; i < msg.NumIds; i++) { msg.Ids[i] = new byte[3]; for (var j = 0; j < 3; j++) msg.Ids[i][j] = bb[ipos++]; }
            msg.Command = (bb[ipos] << 8) | bb[ipos + 1]; ipos += 2;
            msg.PayloadLength = bb[ipos++];
            if (ipos + msg.PayloadLength + 1 > numBytes) return DECODE_ABORT_LENGTH;
            for (var i = 0; i < msg.PayloadLength; i++) msg.Payload[i] = bb[ipos++];
            return ipos;
        }

        private static int decode(BitBuffer bb)
        {
            if (bb.NumRows != 1 || bb.BitsPerRow[0] < 60) return DECODE_ABORT_LENGTH;
            var rowBits = bb.BitsPerRow[0];
            var preStart = bb.Search(0, 0, preamble, 30); var start = preStart + 30; var len = rowBits - start;
            if (len < 8) return DECODE_ABORT_LENGTH;
            var end = start + len; var bytes = new BitBuffer(); var pos = start; var row = bb.Bb[0];
            while (pos < end)
            {
                if (pos + 10 > end) break;
                if (bitrow_get_bit(row, pos) != 0) break;
                if (bitrow_get_bit(row, pos + 9) != 1) break;
                var b8 = bitrow_get_byte(row, pos + 1);
                for (var i = 0; i < 8; i++) bytes.AddBit((b8 >> i) & 1);
                pos += 10;
            }
            var br = bytes.Bb[0];
            if (bytes.BitsPerRow[0] < 32 || bitrow_get_byte(br, 0) != 0x33 || bitrow_get_byte(br, 8) != 0x55 || bitrow_get_byte(br, 16) != 0x53) return DECODE_FAIL_SANITY;
            var fi = bytes.BitsPerRow[0] - 8; var seen = false;
            while (fi >= 0 && bitrow_get_byte(br, fi) == 0x55) { seen = true; fi -= 8; }
            if (!seen || fi < 0 || bitrow_get_byte(br, fi) != 0x35) return DECODE_FAIL_SANITY;
            var first = 24; var numBits = fi - first;
            if (numBits <= 0) return DECODE_FAIL_SANITY;
            var packet = new BitBuffer();
            var fpos = bytes.ManchesterDecode(0, first, packet, numBits);
            var manErrors = numBits - (fpos - first - 2);
            if (manErrors != 0) return DECODE_FAIL_SANITY;

            var msg = new Msg(); var pr = parseMsg(packet, msg);
            if (pr <= 0) return pr;
            var m = new Rtl433Message().A("model", "Honeywell-CM921");
            var ids = new List<string>();
            for (var i = 0; i < msg.NumIds; i++) ids.Add(msg.Ids[i][0].ToString("x2") + msg.Ids[i][1].ToString("x2") + msg.Ids[i][2].ToString("x2"));
            m.A("ids", string.Join(" ", ids));
            var p = msg.Payload; var pl = msg.PayloadLength;
            switch (msg.Command)
            {
                case 0x1030:
                    if (pl != 16) { m.A("unknown", msg.Command); break; }
                    m.A("zone_idx", (int)p[0]);
                    for (var i = 0; i < 5; i++)
                    {
                        var o = 1 + 3 * i; int value = p[o + 2];
                        switch (p[o])
                        {
                            case 0xC8: m.A("max_flow_temp", value); break;
                            case 0xC9: m.A("pump_run_time", value); break;
                            case 0xCA: m.A("actuator_run_time", value); break;
                            case 0xCB: m.A("min_flow_temp", value); break;
                        }
                    }
                    break;
                case 0x313F:
                    if (pl != 1 && pl != 9) { m.A("unknown", msg.Command); break; }
                    if (pl == 1) m.A("time_request", (int)p[0]);
                    else
                    {
                        int second = p[2], minute = p[3], hour = p[4] & 0x1F, day = p[5], month = p[6]; var year = (p[7] << 8) | p[8];
                        m.A("datetime", string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00} {3:00}-{4:00}-{5:0000}", hour, minute, second, day, month, year));
                    }
                    break;
                case 0x0008:
                    if (pl != 2) { m.A("unknown", msg.Command); break; }
                    m.A("domain_id", (int)p[0]).A("demand", p[1] * (1 / 200.0f));
                    break;
                case 0x3ef0:
                    if (pl != 3 && pl != 6) { m.A("unknown", msg.Command); break; }
                    if (pl == 3) m.A("status", p[1] * (1 / 200.0f)); else m.A("boiler_modulation_level", p[1] * (1 / 200.0f)).A("flame_status", (int)p[3]);
                    break;
                case 0x2309:
                    if (pl != 3) { m.A("unknown", msg.Command); break; }
                    m.A("zone", (int)p[0]).A("setpoint", ((p[1] << 8) | p[2]) * (1 / 100.0f));
                    break;
                case 0x1100:
                    if (pl != 5 && pl != 8) { m.A("unknown", msg.Command); break; }
                    m.A("domain_id", (int)p[0]).A("cycle_rate", p[1] * (1 / 4.0f)).A("minimum_on_time", p[2] * (1 / 4.0f)).A("minimum_off_time", p[3] * (1 / 4.0f));
                    if (pl == 8) m.A("proportional_band_width", ((p[5] << 8) | p[6]) * (1 / 100.0f));
                    break;
                case 0x0009:
                    if (pl != 3) { m.A("unknown", msg.Command); break; }
                    m.A("device_number", (int)p[0]).A("failsafe_mode", p[1] == 0 ? "off" : p[1] == 1 ? "20-80" : "unknown");
                    break;
                case 0x3B00:
                    if (pl != 2) { m.A("unknown", msg.Command); break; }
                    m.A("domain_id", (int)p[0]).A("state", p[1] * (1 / 200.0f));
                    break;
                case 0x30C9:
                    for (var i = 0; i < pl / 3; i++) { var temp = (short)((p[3 * i + 1] << 8) | p[3 * i + 2]); m.A("temperature (zone " + p[3 * i] + ")", temp * (1 / 100.0f)); }
                    break;
                case 0x1fd4: m.A("ticker", (p[1] << 8) | p[2]); break;
                case 0x3150: m.A("zone", (int)p[0]).A("heat_demand", (int)p[1]); break;
                default: m.A("unknown", msg.Command); break;
            }
            m.A("mic", "CHECKSUM");
            Emit(m);
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Honeywell CM921 Wireless Programmable Room Thermostat", Modulation = Modulation.FskPcm, Short = 26, Long = 26, Sync = 0, Tolerance = 5, Reset = 2000, Decode = bb => Run(bb, decode) });
        }
    }
}
