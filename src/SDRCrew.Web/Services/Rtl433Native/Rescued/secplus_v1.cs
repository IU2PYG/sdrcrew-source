// Hand port of rtl_433 src/devices/secplus_v1.c (GPL-2.0-or-later). The two halves of a Security+ 1.0 press arrive as separate
// bursts; the first one is cached for 0.8 s (wall clock, like the original) and merged with the second.
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_secplus_v1
    {
        private const long CACHE_MAX_AGE_MS = 800;
        private static readonly byte[] preamble_1 = { 0x02 };
        private static readonly byte[] preamble_2 = { 0x07 };
        [ThreadStatic] private static byte[]? _cached;
        [ThreadStatic] private static long _cachedAt;   // Environment.TickCount64 + 1 (0 = nothing cached)

        // returns the first trinary digit (0, 1 or 2 = which half), or -1 on an invalid group
        private static int decode_half(byte[] bits, byte[] result)
        {
            var r = 0; var x = 0;
            for (var i = 0; i < 11; i++)
                for (var j = 0; j < 8; j++)
                {
                    if (((bits[i] << j) & 0x80) != 0) x++;
                    else
                    {
                        if (x == 0) continue;
                        if (x == 1) result[r++] = 0; else if (x == 2) result[r++] = 1; else if (x == 3) result[r++] = 2; else return -1;
                        x = 0;
                    }
                }
            return result[0];
        }

        private static int find_next(BitBuffer bb, int cur)
        {
            if (cur == 0 && ((bb.Bb[0][0] & 0xf0) == 0x10 || (bb.Bb[0][0] & 0xf0) == 0x70)) return 0;
            if (cur == 0 && ((bb.Bb[0][0] & 0xE0) == 0xe0 || (bb.Bb[0][0] & 0xc0) == 0x80)) return 0;
            var s1 = bb.Search(0, cur, preamble_1, 8) + 3;
            var s2 = bb.Search(0, cur, preamble_2, 8) + 3;
            return s1 < s2 ? s1 : s2;
        }

        private static int callback(BitBuffer bb)
        {
            var result_1 = new byte[24]; var result_2 = new byte[24]; var status = 0;
            if (bb.BitsPerRow[0] < 84 || bb.BitsPerRow[0] > 130) return DECODE_ABORT_LENGTH;
            var search = 0;
            while (search < bb.BitsPerRow[0] && status == 0)
            {
                var buffy = new byte[44]; var buffi = new byte[12];
                search = find_next(bb, search);
                if (search == -1 || search + 84 > bb.BitsPerRow[0]) break;
                bb.ExtractBytes(0, search, buffi, 84);
                var dr = decode_half(buffi, buffy);
                if (dr < 0 || dr == 1) { search += 4; continue; }
                else if (dr == 0) { Array.Copy(buffy, result_1, 22); status ^= 1; search += 88; }
                else if (dr == 2) { Array.Copy(buffy, result_2, 22); status ^= 2; search += 88; }
                if (status == 3) break;
            }
            if (status == 0) return -1;

            var now = Environment.TickCount64 + 1;
            if (_cachedAt != 0)
            {
                if (now - _cachedAt < CACHE_MAX_AGE_MS && _cached != null)
                {
                    if (status == 2 && _cached[0] == 0) { Array.Copy(_cached, result_1, 21); status = 3; }
                    else if (status == 1 && _cached[0] == 2) { Array.Copy(_cached, result_2, 21); status = 3; }
                }
                _cached = null; _cachedAt = 0;
            }
            if (status == 1) { _cachedAt = now; _cached = (byte[])result_1.Clone(); return -2; }
            if (status == 2) { _cachedAt = now; _cached = (byte[])result_2.Clone(); return -2; }
            if (status != 3) return -1;

            uint rolling_temp = 0, fixedv = 0, acc = 0;
            for (var half = 0; half < 2; half++)
            {
                var res = half == 0 ? result_1 : result_2; acc = 0;
                for (var i = 0; i < 20; i += 2)
                {
                    uint digit = res[1 + i];
                    rolling_temp = rolling_temp * 3 + digit; acc += digit;
                    digit = (uint)((60 + res[1 + i + 1] - acc) % 3);
                    fixedv = fixedv * 3 + digit; acc += digit;
                }
            }
            var rolling = reverse32(rolling_temp);

            var switch_id = (int)(fixedv % 3);
            var id0 = (int)((fixedv / 3) % 3);
            var id1 = (int)(fixedv / 9) % 3;
            int id, pad_id = 0, pin = 0, remote_id = 0; var pin_s = ""; var button = "";
            if (id1 == 0)
            {
                pad_id = (int)((fixedv / 27) % 2187); id = pad_id;
                pin = (int)((fixedv / 59049) % 19683);
                if (pin >= 0 && pin <= 9999) pin_s = pin.ToString("D4");
                else if (pin >= 10000 && pin <= 11029) pin_s = "enter";
                var suffix = (fixedv / 1162261467u) % 3;
                if (suffix == 1) pin_s += "#"; else if (suffix == 2) pin_s += "*";
            }
            else
            {
                remote_id = (int)fixedv / 27; id = remote_id;
                button = switch_id == 1 ? "left" : switch_id == 0 ? "middle" : "right";
            }
            var m = new Rtl433Message().A("model", "Secplus-v1").A("id", id).A("id0", id0).A("id1", id1).A("switch_id", switch_id)
                .AC(pad_id != 0, "pad_id", pad_id).AC(pin != 0, "pin", pin_s)
                .AC(remote_id != 0, "remote_id", remote_id).AC(remote_id != 0, "button_id", button)
                .A("fixed", fixedv.ToString()).A("rolling", rolling.ToString());
            Emit(m);
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Security+ (Keyfob)", Modulation = Modulation.OokPcm, Short = 500, Long = 500, Reset = 80000, Gap = 15000, Tolerance = 20, Decode = bb => Run(bb, callback) });
        }
    }
}
