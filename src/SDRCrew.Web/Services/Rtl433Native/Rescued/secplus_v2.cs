// Hand port of rtl_433 src/devices/secplus_v2.c (GPL-2.0-or-later). The two halves of a Security+ 2.0 press arrive as separate
// bursts; a lone half is cached for 0.8 s (wall clock, like the original) and merged with the other one.
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_secplus_v2
    {
        private const long CACHE_TIMEOUT_MS = 800;
        private static readonly byte[] _preamble = { 0xaa, 0xaa, 0x95, 0x60 };
        private const int _preamble_len = 28;
        [ThreadStatic] private static BitBuffer? _cf1, _cf2;
        [ThreadStatic] private static byte[]? _cr1, _cr2;
        [ThreadStatic] private static bool _have1, _have2;
        [ThreadStatic] private static long _cachedAt;

        private static int decode_half(BitBuffer bits, byte[] roll, BitBuffer fixed_p)
        {
            var buffy = new byte[12];
            bits.ExtractBytes(0, 2, buffy, 2);
            bits.ExtractBytes(0, 4, buffy, 8);
            var order = buffy[0] >> 4; var invert = buffy[0] & 0x0f;
            bits.ExtractBytes(0, 12, buffy, 30);
            var x = ((uint)buffy[0] << 24) | ((uint)buffy[1] << 16) | ((uint)buffy[2] << 8) | buffy[3];
            x >>= 2;
            uint p0 = 0, p1 = 0, p2 = 0;
            for (var i = 0; i < 10; i++)
            {
                p2 ^= (x & 1) << i; x >>= 1;
                p1 ^= (x & 1) << i; x >>= 1;
                p0 ^= (x & 1) << i; x >>= 1;
            }
            switch (invert)
            {
                case 0x00: p0 = ~p0 & 0x3FF; p1 = ~p1 & 0x3FF; break;
                case 0x01: p1 = ~p1 & 0x3FF; break;
                case 0x02: p2 = ~p2 & 0x3FF; break;
                case 0x04: p0 = ~p0 & 0x3FF; p1 = ~p1 & 0x3FF; p2 = ~p2 & 0x3FF; break;
                case 0x05: case 0x0a: p0 = ~p0 & 0x3FF; p2 = ~p2 & 0x3FF; break;
                case 0x06: p1 = ~p1 & 0x3FF; p2 = ~p2 & 0x3FF; break;
                case 0x08: p0 = ~p0 & 0x3FF; break;
                case 0x09: break;
                default: return 1;
            }
            uint a = p0, b = p1, c = p2;
            switch (order)
            {
                case 0x06: case 0x09: p2 = a; p1 = b; p0 = c; break;
                case 0x08: case 0x04: p1 = a; p2 = b; p0 = c; break;
                case 0x01: p2 = a; p0 = b; p1 = c; break;
                case 0x00: p0 = a; p2 = b; p1 = c; break;
                case 0x05: p1 = a; p0 = b; p2 = c; break;
                case 0x02: case 0x0A: p0 = a; p1 = b; p2 = c; break;
                default: return 2;
            }
            bits.ExtractBytes(0, 4, buffy, 8);
            x = buffy[0]; var k = 0;
            for (var i = 6; i >= 0; i -= 2) roll[k++] = (byte)((x >> i) & 3);
            x = p2;
            for (var i = 8; i >= 0; i -= 2) roll[k++] = (byte)((x >> i) & 3);
            for (var i = 0; i < 9; i++) if (roll[i] == 3) return 1;
            for (var i = 9; i >= 0; i--) fixed_p.AddBit((int)((p0 >> i) & 1));
            for (var i = 9; i >= 0; i--) fixed_p.AddBit((int)((p1 >> i) & 1));
            return 0;
        }

        private static int callback(BitBuffer bb)
        {
            var bits = new BitBuffer();
            var fixed_1 = new BitBuffer(); var rolling_1 = new byte[16];
            var fixed_2 = new BitBuffer(); var rolling_2 = new byte[16];
            for (var row = 0; row < bb.NumRows; row++)
            {
                if (bb.BitsPerRow[row] < 110) continue;
                var search = bb.Search(row, 0, _preamble, _preamble_len);
                if (search >= bb.BitsPerRow[row]) break;
                bits.Clear();
                bb.ManchesterDecode(row, search + 26, bits, 80);
                if (bits.BitsPerRow[0] < 42) continue;
                if ((bits.Bb[0][0] & 0xB0) != 0) continue;
                if ((bits.Bb[0][0] & 0xC0) != 0) decode_half(bits, rolling_2, fixed_2);
                else decode_half(bits, rolling_1, fixed_1);
                if (fixed_1.BitsPerRow[0] > 1 && fixed_2.BitsPerRow[0] > 1) break;
            }

            if (fixed_1.BitsPerRow[0] > 1 && fixed_2.BitsPerRow[0] > 1) { _have1 = _have2 = false; _cachedAt = 0; }
            else
            {
                var now = Environment.TickCount64 + 1;
                if (fixed_1.BitsPerRow[0] > 1) { _cf1 = fixed_1; _cr1 = rolling_1; _have1 = true; _cachedAt = now; }
                if (fixed_2.BitsPerRow[0] > 1) { _cf2 = fixed_2; _cr2 = rolling_2; _have2 = true; _cachedAt = now; }
                if (_have1 && _have2)
                {
                    var fresh = now - _cachedAt < CACHE_TIMEOUT_MS;
                    var f1 = _cf1!; var f2 = _cf2!; var r1 = _cr1!; var r2 = _cr2!;
                    _have1 = _have2 = false; _cachedAt = 0;
                    if (!fresh) return DECODE_FAIL_SANITY;
                    fixed_1 = f1; fixed_2 = f2; rolling_1 = r1; rolling_2 = r2;
                }
                else return DECODE_FAIL_SANITY;
            }
            if (fixed_1.BitsPerRow[0] == 0 || fixed_2.BitsPerRow[0] == 0) return DECODE_FAIL_SANITY;

            var digits = new byte[24]; var d = 0;
            digits[d++] = rolling_2[8]; digits[d++] = rolling_1[8];
            for (var i = 4; i < 8; i++) digits[d++] = rolling_2[i];
            for (var i = 4; i < 8; i++) digits[d++] = rolling_1[i];
            for (var i = 0; i < 4; i++) digits[d++] = rolling_2[i];
            for (var i = 0; i < 4; i++) digits[d++] = rolling_1[i];
            uint rolling_temp = 0;
            for (var i = 0; i < 18; i++) rolling_temp = rolling_temp * 3 + digits[i];
            if (rolling_temp >= 0x10000000) return DECODE_FAIL_SANITY;
            var rolling_total = reverse32(rolling_temp) >> 4;

            ulong fixed_total = 0;
            var b1 = fixed_1.Bb[0];
            fixed_total ^= (ulong)b1[0] << 32; fixed_total ^= (ulong)b1[1] << 24; fixed_total ^= (ulong)b1[2] << 16;
            var b2 = fixed_2.Bb[0];
            fixed_total ^= (ulong)b2[0] << 12; fixed_total ^= (ulong)b2[1] << 4; fixed_total ^= (ulong)((b2[2] >> 4) & 0x0f);

            var rid = (long)(fixed_total & 0xffffffff);
            Emit(new Rtl433Message().A("model", "Secplus-v2").A("id", rid).A("button_id", (int)(fixed_total >> 32)).A("remote_id", rid)
                .A("fixed", fixed_total.ToString()).A("rolling", rolling_total.ToString()));
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Security+ 2.0 (Keyfob)", Modulation = Modulation.OokPcm, Short = 250, Long = 250, Reset = 9000, Gap = 1500, Tolerance = 50, Decode = bb => Run(bb, callback) });
        }
    }
}
