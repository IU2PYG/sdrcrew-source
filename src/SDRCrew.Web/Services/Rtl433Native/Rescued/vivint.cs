// Hand port of rtl_433 src/devices/vivint.c (GPL-2.0-or-later), including the Rabbit-based keystream that hides the status byte of the door/window sensors.
// The per-sensor 16-bit seed is not transmitted: like in rtl_433 (where it is the argument of -R 342:0019-0507610=05c9) it has to be supplied, here as a text
// "0019-0507610=05c9, 0019-0507743=dda9" (Dev_vivint.SetSeeds, kept in the settings of the 433 tab). Without a seed the frame is reported with the raw payload.
using System;
using System.Collections.Generic;
using System.Globalization;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_vivint
    {
        private const int MSG_BIT_LEN = 80, ENTRY_COUNTER = 0x17, MAX_SEEDS = 8;
        private static readonly byte[] preamble = { 0xff, 0xe0 };
        private static readonly uint[] RabbitA = { 0x4D34D34D, 0xD34D34D3, 0x34D34D34, 0x4D34D34D, 0xD34D34D3, 0x34D34D34, 0x4D34D34D, 0xD34D34D3 };

        // ---------------------------------------------------------------- Rabbit-derived generator (a flat byte window, as in the original)
        private sealed class Rabbit
        {
            public readonly byte[] M = new byte[0x300];
            public ushort R16(int a) => (ushort)(M[a] | (M[a + 1] << 8));
            public void W16(int a, ushort v) { M[a] = (byte)v; M[a + 1] = (byte)(v >> 8); }
            public uint R32(int a) => (uint)R16(a) | ((uint)R16(a + 2) << 16);
            public void W32(int a, uint v) { W16(a, (ushort)(v & 0xffff)); W16(a + 2, (ushort)(v >> 16)); }
        }

        private static uint Rotl(uint x, int n) => (x << n) | (x >> (32 - n));

        private static void Expand(ushort seed, ushort[] o)
        {
            var b = (ushort)(seed ^ 0x0008);
            o[0] = b; o[1] = (ushort)(b + 0x25); o[2] = (ushort)(b - 0x04); o[3] = (ushort)(b + 0x2c); o[4] = (ushort)(b - 0x09); o[5] = (ushort)(b - 0x1d); o[6] = (ushort)(b ^ 0x00f9); o[7] = (ushort)(b ^ 0x0022);
        }

        private static void KeySetup(Rabbit g)
        {
            var counter = g.R16(0x206); var m = counter % 7;
            g.W16(0x27a + m * 2, (ushort)(g.R16(0x27a + m * 2) + counter + m));
            g.W16(0x288, (ushort)(g.R16(0x288) ^ (ushort)m));
            var e = new ushort[8]; for (var i = 0; i < 8; i++) e[i] = g.R16(0x27a + 2 * i);
            var xw = new ushort[16]; var cw = new ushort[16];
            for (var r = 0; r < 8; r++)
            {
                if (r % 2 == 0) { xw[2 * r] = e[r]; xw[2 * r + 1] = e[(r + 1) % 8]; cw[2 * r] = e[(r + 5) % 8]; cw[2 * r + 1] = e[(r + 4) % 8]; }
                else { xw[2 * r] = e[(r + 4) % 8]; xw[2 * r + 1] = e[(r + 5) % 8]; cw[2 * r] = e[(r + 1) % 8]; cw[2 * r + 1] = e[r]; }
            }
            for (var i = 0; i < 16; i++) { g.W16(0x232 + 2 * i, xw[i]); g.W16(0x252 + 2 * i, cw[i]); }
        }

        private static void NextState(Rabbit g)
        {
            const int scratch = 0x294;
            for (var r8 = 0; r8 < 8; r8++) { g.W16(scratch + r8 * 4, g.R16(0x252 + r8 * 4)); g.W16(scratch + 2 + r8 * 4, g.R16(0x254 + r8 * 4)); }
            var lcg = g.R32(0x272) + RabbitA[0];
            g.W32(0x252, g.R32(0x252) + lcg);
            for (var r8 = 1; r8 < 8; r8++)
            {
                var a = g.R32(0x252 + r8 * 4); var b = g.R32(0x24e + r8 * 4); var sub = g.R32(scratch - 4 + r8 * 4);
                uint borrow = b < sub ? 1u : 0u;
                g.W32(0x252 + r8 * 4, a + RabbitA[r8] + borrow);
            }
            uint bw = g.R32(0x26e) < g.R32(0x2b0) ? 1u : 0u;
            g.W16(0x272, (ushort)bw); g.W16(0x274, 0);
            for (var r8 = 0; r8 < 8; r8++)
            {
                var x = g.R32(0x232 + r8 * 4) + g.R32(0x252 + r8 * 4);
                var lo = x & 0xffff; var hi = x >> 16; var xsq = x * x;
                var acc = (lo * lo >> 16) >> 1;
                acc += lo * hi; acc >>= 15; acc += hi * hi; acc ^= xsq;
                g.W32(scratch + r8 * 4, acc);
            }
            int r11 = 7, r10 = 6; var r8s = new[] { 0, 2, 4, 6 };
            for (var i = 0; i < 4; i++)
            {
                var r8 = r8s[i];
                var t1 = Rotl(g.R32(scratch + r11 * 4), 16); var t2 = Rotl(g.R32(scratch + r10 * 4), 16);
                g.W32(0x232 + r8 * 4, t1 + g.R32(scratch + r8 * 4) + t2);
                r11 = (r11 + 1) % 8; r10 = (r10 + 1) % 8;
                var t3 = Rotl(g.R32(scratch + r11 * 4), 8);
                g.W32(0x236 + r8 * 4, t3 + g.R32(scratch + 4 + r8 * 4) + g.R32(scratch + r10 * 4));
                r11 = (r11 + 1) % 8; r10 = (r10 + 1) % 8;
            }
        }

        private static void CounterRemix(Rabbit g)
        {
            for (var r10 = 0; r10 < 8; r10++)
            {
                var r11 = r10 * 4; var r14 = ((r10 + 4) % 8) * 4;
                g.W16(0x252 + r11, (ushort)(g.R16(0x252 + r11) ^ g.R16(0x232 + r14)));
                g.W16(0x254 + r11, (ushort)(g.R16(0x254 + r11) ^ g.R16(0x234 + r14)));
            }
        }

        private static void Extract(Rabbit g)
        {
            var k = g.R16(0x206) & 3; ushort r14, r12, r13;
            switch (k)
            {
                case 0: r14 = g.R16(0x23e); r12 = (ushort)(g.R16(0x248) ^ g.R16(0x232)); r13 = g.R16(0x234); break;
                case 1: r14 = g.R16(0x246); r12 = (ushort)(g.R16(0x250) ^ g.R16(0x23a)); r13 = g.R16(0x23c); break;
                case 2: r14 = g.R16(0x24e); r12 = (ushort)(g.R16(0x238) ^ g.R16(0x242)); r13 = g.R16(0x244); break;
                default: r14 = g.R16(0x236); r12 = (ushort)(g.R16(0x240) ^ g.R16(0x24a)); r13 = g.R16(0x24c); break;
            }
            r13 ^= r14;
            g.M[0x2c1] = (byte)r12; g.M[0x2c2] = (byte)(r12 >> 8); g.M[0x2c3] = (byte)r13; g.M[0x2c4] = (byte)(r13 >> 8);
        }

        private static void Reseed(Rabbit g) { g.W16(0x272, 0); g.W16(0x274, 0); KeySetup(g); for (var i = 0; i < 4; i++) NextState(g); CounterRemix(g); NextState(g); Extract(g); }

        private static void Begin(Rabbit g, ushort seed)
        {
            Array.Clear(g.M); var init = new ushort[8]; Expand(seed, init);
            for (var i = 0; i < 8; i++) g.W16(0x27a + 2 * i, init[i]);
        }

        private static ushort Tick(Rabbit g, ushort counter, out byte c1)
        {
            counter = counter == 0xfff7 ? (ushort)0 : (ushort)(counter + 1);
            g.W16(0x206, counter);
            if (counter % 12 == 0) Reseed(g); else if (counter % 4 == 0) { NextState(g); Extract(g); } else Extract(g);
            c1 = g.M[0x2c1];
            return counter;
        }

        private sealed class SeedState
        {
            public uint Id; public ushort Seed; public Rabbit Gen = new(); public ushort Counter; public byte LastC1; public bool HasLast;
            public void Reset() { Begin(Gen, Seed); Counter = ENTRY_COUNTER; HasLast = false; }
            public int C1At(ushort target)
            {
                if (HasLast && target == Counter) return LastC1;
                if (target < Counter) Reset();
                var steps = 0;
                while (Counter != target)
                {
                    Counter = Tick(Gen, Counter, out var c1); LastC1 = c1; HasLast = true;
                    if (Counter == target) return c1;
                    if (++steps > 0x10000) return -1;
                }
                return -1;
            }
        }

        private static readonly object SeedLock = new();
        private static List<SeedState> _seeds = new();

        /// <summary>Sets the sensor seeds from text like "0019-0507610=05c9, 0019-0507743=dda9" (at most 8, as in rtl_433). Returns how many were understood.</summary>
        public static int SetSeeds(string text)
        {
            var list = new List<SeedState>();
            foreach (var tok in (text ?? "").Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var m = System.Text.RegularExpressions.Regex.Match(tok, @"^(\d+)-(\d+)=([0-9a-fA-F]+)$");
                if (!m.Success || list.Count >= MAX_SEEDS) continue;
                var p1 = uint.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); var p2 = uint.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                var s = new SeedState { Id = ((p1 & 0xfff) << 20) | (p2 & 0xfffff), Seed = (ushort)uint.Parse(m.Groups[3].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) };
                s.Reset(); list.Add(s);
            }
            lock (SeedLock) _seeds = list;
            return list.Count;
        }

        private static int decode(BitBuffer bb)
        {
            if (bb.NumRows != 1) return DECODE_ABORT_EARLY;
            bb.Invert();
            var pos = bb.Search(0, 0, preamble, 12) + 12;
            var len = bb.BitsPerRow[0] - pos;
            if (len < MSG_BIT_LEN) return DECODE_ABORT_LENGTH;
            var b = new byte[12]; bb.ExtractBytes(0, pos, b, MSG_BIT_LEN);
            int eventType = b[0], counter = (b[1] << 8) | b[2], flags = b[3];
            var id = ((uint)b[4] << 24) | ((uint)b[5] << 16) | ((uint)b[6] << 8) | b[7];
            var crc = (b[8] << 8) | b[9];
            if (id == 0 || id == 0xffffffff) return DECODE_FAIL_SANITY;
            bool ok;
            if (eventType == 0xd0) ok = crc == crc16(b, 8, 0x8050, 0);
            else
            {
                var full = b[8]; b[8] &= 0xF0;
                var crcFull = crc16(b, 9, 0x8050, 0); b[8] = full;
                ok = (crcFull >> 4) == (((full & 0x0F) << 8) | b[9]);
            }
            if (!ok) return DECODE_FAIL_MIC;
            var idStr = ((id >> 20) & 0xfff).ToString("D4") + "-" + (id & 0xfffff).ToString("D7");

            var hasContact = false; int contact = 0, tamper = 0, reed = 0, alarm = 0, battery = 0, heartbeat = 0;
            if (eventType == 0x7a)
            {
                lock (SeedLock)
                {
                    var s = _seeds.Find(x => x.Id == id);
                    if (s != null)
                    {
                        var c1 = s.C1At((ushort)counter);
                        if (c1 >= 0)
                        {
                            hasContact = true; var x = flags ^ c1;
                            contact = (x & 0x80) != 0 ? 1 : 0; tamper = (x & 0x40) != 0 ? 1 : 0; reed = (x & 0x20) != 0 ? 1 : 0; alarm = (x & 0x10) != 0 ? 1 : 0; battery = (x & 0x08) != 0 ? 1 : 0; heartbeat = (x & 0x04) != 0 ? 1 : 0;
                        }
                    }
                }
            }
            var m = new Rtl433Message().A("model", "Vivint-Security").A("id", idStr).A("counter", counter).A("flags", flags).A("event_type", eventType);
            if (hasContact) m.A("state", contact != 0 ? "open" : "closed").A("contact_open", contact).A("tamper", tamper).A("reed", reed).A("alarm", alarm).A("battery_low", battery).A("heartbeat", heartbeat);
            else m.A("data", Convert.ToHexString(b, 0, 10).ToLowerInvariant());
            m.A("mic", "CRC");
            Emit(m);
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Vivint Door/Window Sensor, V-DW21R-345/V-DW11-345", Modulation = Modulation.OokManchesterZeroBit, Short = 150, Long = 0, Reset = 300, Decode = bb => Run(bb, decode) });
        }
    }
}
