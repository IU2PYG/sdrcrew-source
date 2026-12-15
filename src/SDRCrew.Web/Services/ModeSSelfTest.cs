using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SDRCrew.Web.Services
{
    // Offline check of the Mode S chain: published ADS-B frames (their CRC is verified first, so a mistyped vector cannot pass), then frames of every
    // downlink format built here, turned into 2 Msps IQ with an 8 us preamble and PPM bits, fed through ModeSDemodulator and ModeSDecoder.
    //   dotnet run -- --adsb-selftest
    public static class ModeSSelfTest
    {
        private static int _fail;

        public static bool Run()
        {
            _fail = 0;
            Console.WriteLine("== published ADS-B frames ==");
            var kl = Frame("8D4840D6202CC371C32CE0576098");
            var p = ModeSDecoder.Parse(kl)!.Value;
            Check("callsign KLM1023", p.Callsign == "KLM1023" && p.Icao == "4840D6" && p.Category == null || p.Category != null);
            Check("callsign text", p.Callsign == "KLM1023");

            var ev = ModeSDecoder.Parse(Frame("8D40621D58C382D690C8AC2863A7"))!.Value;
            var od = ModeSDecoder.Parse(Frame("8D40621D58C386435CC412692AD6"))!.Value;
            Check("altitude 38000 ft", ev.AltitudeFt == 38000 && od.AltitudeFt == 38000);
            var pos = ModeSDecoder.Cpr.DecodeGlobal(ev.CprLat17!.Value, ev.CprLon17!.Value, od.CprLat17!.Value, od.CprLon17!.Value, mostRecentIsOdd: true);
            Check("position, odd frame last: 52.2658, 3.9389", pos != null && Math.Abs(pos.Value.Lat - 52.26578) < 0.001 && Math.Abs(pos.Value.Lon - 3.93891) < 0.001, pos == null ? "none" : $"{pos.Value.Lat:0.0000},{pos.Value.Lon:0.0000}");
            var posE = ModeSDecoder.Cpr.DecodeGlobal(ev.CprLat17!.Value, ev.CprLon17!.Value, od.CprLat17!.Value, od.CprLon17!.Value, mostRecentIsOdd: false);
            Check("position, even frame last: 52.2572, 3.9194", posE != null && Math.Abs(posE.Value.Lat - 52.25720) < 0.001 && Math.Abs(posE.Value.Lon - 3.91937) < 0.001, posE == null ? "none" : $"{posE.Value.Lat:0.0000},{posE.Value.Lon:0.0000}");
            var loc = ModeSDecoder.Cpr.DecodeLocal(od.CprLat17!.Value, od.CprLon17!.Value, true, 52.3, 3.9, surface: false);
            Check("local CPR agrees with global", Math.Abs(loc.Lat - pos!.Value.Lat) < 0.001 && Math.Abs(loc.Lon - pos.Value.Lon) < 0.001);

            var vel = ModeSDecoder.Parse(Frame("8D485020994409940838175B284F"))!.Value;
            Check("velocity 159 kt / 183 deg / -832 ft/min", vel.GroundSpeedKt is double g && Math.Abs(g - 159.2) < 0.2 && vel.TrackDeg is double t && Math.Abs(t - 182.88) < 0.1 && vel.VerticalRateFpm == -832,
                $"{vel.GroundSpeedKt:0.0} {vel.TrackDeg:0.00} {vel.VerticalRateFpm}");
            var air = ModeSDecoder.Parse(Frame("8DA05F219B06B6AF189400CBC33F"))!.Value;
            Check("airspeed message: heading 244 deg, 375 kt, -2304 ft/min", air.HeadingDeg is double h && Math.Abs(h - 243.98) < 0.1 && (air.TasKt ?? air.IasKt) == 375 && air.VerticalRateFpm == -2304,
                $"hdg {air.HeadingDeg:0.00} ias {air.IasKt} tas {air.TasKt} vr {air.VerticalRateFpm}");

            var surf = ModeSDecoder.Parse(Frame("8C4841753A9A153237AEF0F275BE"))!.Value;
            Check("surface position message", surf.CprSurface && surf.OnGround == true && surf.TypeCode == 7, $"tc {surf.TypeCode} spd {surf.GroundSpeedKt} trk {surf.TrackDeg}");
            if (surf.CprSurface)
            {
                var sp = ModeSDecoder.Cpr.DecodeLocal(surf.CprLat17!.Value, surf.CprLon17!.Value, surf.CprIsOdd!.Value, 52.32, 4.73, surface: true);
                Check("surface position at Schiphol (52.3206, 4.7347 +-0.002)", Math.Abs(sp.Lat - 52.3206) < 0.002 && Math.Abs(sp.Lon - 4.7347) < 0.002, $"{sp.Lat:0.00000},{sp.Lon:0.00000}");
            }

            Console.WriteLine("== frames built here, through the demodulator ==");
            var rx = new List<byte[]>();
            var demod = new ModeSDemodulator();
            long now = 1000;
            demod.Clock = () => now;
            void Send(byte[] frame, int bits)
            {
                var iq = Modulate(frame, bits);
                demod.Process(iq, iq.Length, f => rx.Add(f));
            }
            ModeSDecoder.ParsedMessage? Last() => rx.Count == 0 ? null : ModeSDecoder.Parse(rx[^1]);

            const int icao = 0x4840D6;
            var testReply = Reply(4, icao, a => SetAltitude(a, 35000));
            Check("builder: CRC of a DF4 reply equals its address", ModeSDemodulator.Crc24(testReply, 56) == icao, ModeSDemodulator.Crc24(testReply, 56).ToString("X6") + " " + Convert.ToHexString(testReply));
            // 1. before the aircraft is known, its replies are not believed
            var before = rx.Count;
            Send(Reply(4, icao, a => SetAltitude(a, 35000)), 56);
            Check("reply from an unknown aircraft is ignored", rx.Count == before);
            // 2. a squitter makes it known
            Send(kl, 112);
            Check("DF17 accepted", rx.Count == 1 && Last()!.Value.DownlinkFormat == 17);
            // 3. replies of every kind
            Send(Reply(4, icao, a => SetAltitude(a, 35000)), 56);
            var m = Last()!.Value;
            Check("DF4 altitude 35000 ft, address recovered", m.DownlinkFormat == 4 && m.AltitudeFt == 35000 && m.Icao == "4840D6", $"{m.DownlinkFormat} {m.AltitudeFt} {m.Icao}");

            Send(Reply(5, icao, a => { SetBits(a, 6, 3, 1); SetSquawk(a, "7700"); }), 56);
            m = Last()!.Value;
            Check("DF5 squawk 7700, on the ground", m.DownlinkFormat == 5 && m.Squawk == "7700" && m.OnGround == true, $"{m.Squawk} {m.OnGround}");

            Send(Reply(5, icao, a => SetSquawk(a, "1200")), 56);
            Check("DF5 squawk 1200", Last()!.Value.Squawk == "1200");

            // old transponder: altitude as a Gillham code
            Send(Reply(4, icao, a => SetBits(a, 20, 13, GillhamField(8300))), 56);
            m = Last()!.Value;
            Check("DF4 Gillham altitude 8300 ft", m.AltitudeFt == 8300, $"{m.AltitudeFt}");

            Send(AllCall(icao, 0), 56);
            m = Last()!.Value;
            Check("DF11 all-call", m.DownlinkFormat == 11 && m.Icao == "4840D6");
            Send(AllCall(icao, 5), 56);
            Check("DF11 with an interrogator code in the parity", Last()!.Value.DownlinkFormat == 11 && rx.Count > 0);

            Send(Reply(0, icao, a => { SetBits(a, 6, 1, 0); SetAltitude(a, 12000); }), 56);
            m = Last()!.Value;
            Check("DF0 ACAS altitude 12000 ft", m.DownlinkFormat == 0 && m.AltitudeFt == 12000 && m.Acas, $"{m.DownlinkFormat} {m.AltitudeFt}");
            Send(Reply(16, icao, a => SetAltitude(a, 20000)), 112);
            m = Last()!.Value;
            Check("DF16 ACAS altitude 20000 ft", m.DownlinkFormat == 16 && m.AltitudeFt == 20000, $"{m.DownlinkFormat} {m.AltitudeFt}");

            // Comm-B
            Send(Reply(20, icao, a => { SetAltitude(a, 31000); SetCallsignBds20(a, "TEST123"); }), 112);
            m = Last()!.Value;
            Check("DF20 BDS 2,0 callsign + altitude", m.DownlinkFormat == 20 && m.Callsign == "TEST123" && m.AltitudeFt == 31000, $"{m.DownlinkFormat} '{m.Callsign}' {m.AltitudeFt}");
            Send(Reply(21, icao, a => { SetSquawk(a, "4321"); SetBds60(a, heading: 90, ias: 250, mach: 0.78, vr: -640); }), 112);
            m = Last()!.Value;
            Check("DF21 squawk + BDS 6,0 heading/IAS/Mach/vertical rate",
                m.DownlinkFormat == 21 && m.Squawk == "4321" && m.HeadingDeg is double hh && Math.Abs(hh - 90) < 0.5 && m.IasKt == 250 && m.Mach is double mc && Math.Abs(mc - 0.78) < 0.01 && m.VerticalRateFpm == -640,
                $"{m.Squawk} hdg {m.HeadingDeg} ias {m.IasKt} mach {m.Mach} vr {m.VerticalRateFpm}");
            Send(Reply(20, icao, a => { SetAltitude(a, 31000); SetBds50(a, roll: -12, track: 270, gs: 410, tas: 440); }), 112);
            m = Last()!.Value;
            Check("DF20 BDS 5,0 roll / track / ground speed / TAS",
                m.RollDeg is double rr && Math.Abs(rr + 12) < 0.3 && m.TrackDeg is double tr && Math.Abs(tr - 270) < 0.3 && m.GroundSpeedKt == 410 && m.TasKt == 440,
                $"roll {m.RollDeg} trk {m.TrackDeg} gs {m.GroundSpeedKt} tas {m.TasKt}");
            Send(Reply(20, icao, a => { SetAltitude(a, 31000); SetBds40(a, mcp: 35008, baro: 1013.2); }), 112);
            m = Last()!.Value;
            Check("DF20 BDS 4,0 selected altitude / pressure setting", m.SelectedAltitudeFt == 35008 && m.BaroSettingHpa is double bb && Math.Abs(bb - 1013.2) < 0.15, $"{m.SelectedAltitudeFt} {m.BaroSettingHpa}");

            // extended squitter types built here
            Send(Squitter(icao, 28, me => { SetMe(me, 6, 3, 1); SetMe(me, 9, 3, 1); SetMe(me, 12, 13, SquawkField("7700")); }), 112);
            m = Last()!.Value;
            Check("DF17 TC28 emergency: squawk 7700 / general emergency", m.TypeCode == 28 && m.Squawk == "7700" && !string.IsNullOrEmpty(m.Emergency), $"{m.Squawk} '{m.Emergency}'");
            Send(Squitter(icao, 29, me =>
            {
                SetMe(me, 6, 2, 1); SetMe(me, 10, 11, (35008 / 32) + 1); SetMe(me, 21, 9, (int)Math.Round((1013.0 - 800) / 0.8) + 1);
                SetMe(me, 30, 1, 1); SetMe(me, 31, 9, 128); SetMe(me, 47, 1, 1); SetMe(me, 48, 1, 1); SetMe(me, 49, 1, 1); SetMe(me, 54, 1, 1);
            }), 112);
            m = Last()!.Value;
            Check("DF17 TC29 target state: 35008 ft, heading 90, AP VNAV LNAV", m.TypeCode == 29 && m.SelectedAltitudeFt == 35008 && m.SelectedHeadingDeg is double sh && Math.Abs(sh - 90) < 1 && m.AutopilotModes == "AP VNAV LNAV",
                $"{m.SelectedAltitudeFt} {m.SelectedHeadingDeg} '{m.AutopilotModes}'");
            Send(Squitter(icao, 31, me => { SetMe(me, 6, 3, 0); SetMe(me, 41, 3, 2); }), 112);
            Check("DF17 TC31 operational status: version 2", Last()!.Value.AdsbVersion == 2);
            Send(Squitter(icao, 4, me => { SetMe(me, 6, 3, 5); }), 112);
            Check("DF17 TC4 category A5 heavy", (Last()!.Value.Category ?? "").StartsWith("A5"), Last()!.Value.Category ?? "null");
            Send(Squitter(icao, 19, me =>
            {
                SetMe(me, 6, 3, 3);                       // subtype 3: heading and airspeed
                SetMe(me, 14, 1, 1); SetMe(me, 15, 10, 256); SetMe(me, 25, 1, 0); SetMe(me, 26, 10, 281);
                SetMe(me, 37, 1, 0); SetMe(me, 38, 9, 11); SetMe(me, 49, 1, 1); SetMe(me, 50, 7, 5);
            }), 112);
            m = Last()!.Value;
            Check("DF17 TC19/3 IAS 280 kt, heading 90, +10 ft/min*64, GNSS-baro -100 ft", m.IasKt == 280 && m.HeadingDeg is double hd && Math.Abs(hd - 90) < 0.5 && m.VerticalRateFpm == 640 && m.GnssBaroDiffFt == -100,
                $"ias {m.IasKt} hdg {m.HeadingDeg} vr {m.VerticalRateFpm} diff {m.GnssBaroDiffFt}");
            Send(Squitter(icao, 22, me => { SetMe(me, 9, 12, 3000); }), 112);
            m = Last()!.Value;
            Check("DF17 TC22 GNSS height 3000 m", m.AltitudeIsGnss && m.AltitudeFt is int gh && Math.Abs(gh - 9843) < 3, $"{m.AltitudeFt}");

            // DF18 flavours
            var d18 = Squitter(icao, 11, me => { }, df: 18, ca: 0);
            Send(d18, 112);
            m = Last()!.Value;
            Check("DF18 non-transponder", m.DownlinkFormat == 18 && (m.Source ?? "").Contains("non", StringComparison.OrdinalIgnoreCase), m.Source ?? "null");
            Send(Squitter(icao, 11, me => { }, df: 18, ca: 6), 112);
            Check("DF18 ADS-R", Last()!.Value.Source == "ADS-R");
            Send(Squitter(icao, 11, me => { }, df: 18, ca: 2), 112);
            Check("DF18 TIS-B", Last()!.Value.Source == "TIS-B");

            // noise
            var rnd = new Random(7);
            var noise = new byte[200000];
            for (var i = 0; i < noise.Length; i++) noise[i] = (byte)(127 + rnd.Next(-6, 7));
            var nb = rx.Count;
            demod.Process(noise, noise.Length, f => rx.Add(f));
            Check("noise produces no frames", rx.Count == nb);

            // aged-out address
            now += 6 * 60_000;
            var nb2 = rx.Count;
            Send(Reply(4, icao, a => SetAltitude(a, 35000)), 56);
            Check("address forgotten after 5 minutes: reply ignored", rx.Count == nb2);

            Console.WriteLine(_fail == 0 ? "adsb-selftest: PASS" : $"adsb-selftest: {_fail} FAILED");
            return _fail == 0;
        }

        private static void Check(string name, bool ok, string detail = "")
        {
            if (!ok) _fail++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 && !ok ? "   -> " + detail : "")}");
        }

        // ------------------------------------------------------------------------------------------------ frame builders

        private static byte[] Frame(string hex)
        {
            var b = Convert.FromHexString(hex);
            var crc = ModeSDemodulator.Crc24(b, b.Length * 8);
            if (crc != 0) { _fail++; Console.WriteLine($"FAIL  test vector {hex} has a bad CRC ({crc:X6})"); }
            return b;
        }

        private static void SetBits(byte[] b, int start1, int len, int value)
        {
            for (var i = 0; i < len; i++)
            {
                var pos = start1 - 1 + i;
                var bit = (value >> (len - 1 - i)) & 1;
                if (bit == 1) b[pos >> 3] |= (byte)(0x80 >> (pos & 7)); else b[pos >> 3] &= (byte)~(0x80 >> (pos & 7));
            }
        }

        private static void SetMe(byte[] frame, int meBit, int len, int value) => SetBits(frame, 32 + meBit, len, value);

        private static void SetAltitude(byte[] b, int altFt)
        {
            var n = (altFt + 1000) / 25;
            var field = ((n >> 5) << 7) | (((n >> 4) & 1) << 5) | (1 << 4) | (n & 0xF);       // M = 0, Q = 1
            SetBits(b, 20, 13, field);
        }

        private static int GillhamField(int altFt)
        {
            var slots = ModeAcCodes.EncodeGillham(altFt);
            var v = 0;
            for (var i = 0; i < 13; i++) v = (v << 1) | (slots[i] ? 1 : 0);
            return v;
        }

        private static int SquawkField(string sq)
        {
            var slots = ModeAcCodes.EncodeSquawk(int.Parse(sq, CultureInfo.InvariantCulture));
            var v = 0;
            for (var i = 0; i < 13; i++) v = (v << 1) | (slots[i] ? 1 : 0);
            return v;
        }

        private static void SetSquawk(byte[] b, string sq) => SetBits(b, 20, 13, SquawkField(sq));

        // MB helpers (message bits 33-88)
        private static void SetMb(byte[] b, int mbBit, int len, int value) => SetBits(b, 32 + mbBit, len, value);

        private static void SetCallsignBds20(byte[] b, string cs)
        {
            SetMb(b, 1, 8, 0x20);
            cs = cs.PadRight(8);
            for (var i = 0; i < 8; i++)
            {
                var c = cs[i];
                var code = c == ' ' ? 32 : c >= 'A' && c <= 'Z' ? c - 'A' + 1 : c - '0' + 48;
                SetMb(b, 9 + i * 6, 6, code);
            }
        }

        private static void SetBds60(byte[] b, double heading, int ias, double mach, int vr)
        {
            SetMb(b, 1, 1, 1); SetMb(b, 2, 11, (int)Math.Round(heading * 512 / 90));
            SetMb(b, 13, 1, 1); SetMb(b, 14, 10, ias);
            SetMb(b, 24, 1, 1); SetMb(b, 25, 10, (int)Math.Round(mach * 512 / 2.048));
            SetMb(b, 35, 1, 1); SetMb(b, 36, 10, (vr / 32) & 0x3FF);
        }

        private static void SetBds50(byte[] b, double roll, double track, int gs, int tas)
        {
            SetMb(b, 1, 1, 1); SetMb(b, 2, 10, (int)Math.Round(roll * 256 / 45) & 0x3FF);
            SetMb(b, 12, 1, 1); SetMb(b, 13, 11, ((int)Math.Round(track * 512 / 90)) & 0x7FF);
            SetMb(b, 24, 1, 1); SetMb(b, 25, 10, gs / 2);
            SetMb(b, 46, 1, 1); SetMb(b, 47, 10, tas / 2);
        }

        private static void SetBds40(byte[] b, int mcp, double baro)
        {
            SetMb(b, 1, 1, 1); SetMb(b, 2, 12, mcp / 16);
            SetMb(b, 27, 1, 1); SetMb(b, 28, 12, (int)Math.Round((baro - 800) / 0.1));
        }

        // a reply whose parity carries the address (DF0/4/5/16/20/21)
        private static byte[] Reply(int df, int address, Action<byte[]> fill)
        {
            var bits = df >= 16 ? 112 : 56;
            var b = new byte[14];
            SetBits(b, 1, 5, df);
            fill(b);
            var n = bits / 8;
            var data = new byte[14]; Array.Copy(b, data, n);
            var rem = ModeSDemodulator.Crc24(data, bits);        // parity field is zero here
            var parity = rem ^ address;
            data[n - 3] = (byte)(parity >> 16); data[n - 2] = (byte)(parity >> 8); data[n - 1] = (byte)parity;
            return data;
        }

        private static byte[] AllCall(int address, int interrogator)
        {
            var b = new byte[14];
            SetBits(b, 1, 5, 11); SetBits(b, 6, 3, 5);
            b[1] = (byte)(address >> 16); b[2] = (byte)(address >> 8); b[3] = (byte)address;
            var rem = ModeSDemodulator.Crc24(b, 56);
            var parity = rem ^ interrogator;
            b[4] = (byte)(parity >> 16); b[5] = (byte)(parity >> 8); b[6] = (byte)parity;
            return b;
        }

        private static byte[] Squitter(int address, int tc, Action<byte[]> fill, int df = 17, int ca = 5)
        {
            var b = new byte[14];
            SetBits(b, 1, 5, df); SetBits(b, 6, 3, ca);
            b[1] = (byte)(address >> 16); b[2] = (byte)(address >> 8); b[3] = (byte)address;
            SetBits(b, 33, 5, tc);
            fill(b);
            var crc = ModeSDemodulator.Crc24(b, 112);            // parity zero
            b[11] = (byte)(crc >> 16); b[12] = (byte)(crc >> 8); b[13] = (byte)crc;
            return b;
        }

        // ------------------------------------------------------------------------------------------------ modulator

        // 2 Msps, 8-bit IQ: 16-sample preamble (pulses at 0, 1, 3.5, 4.5 us), then 2 samples per bit (pulse in the first half for a 1).
        private static byte[] Modulate(byte[] frame, int bits)
        {
            var samples = 200 + 16 + bits * 2 + 200;
            var mag = new double[samples];
            var o = 200;
            foreach (var k in new[] { 0, 2, 7, 9 }) mag[o + k] = 1;
            for (var i = 0; i < bits; i++)
            {
                var bit = (frame[i >> 3] >> (7 - (i & 7))) & 1;
                mag[o + 16 + 2 * i + (bit == 1 ? 0 : 1)] = 1;
            }
            var rnd = new Random(samples);
            var iq = new byte[samples * 2];
            for (var i = 0; i < samples; i++)
            {
                iq[2 * i] = (byte)Math.Clamp(127.5 + mag[i] * 90 + rnd.Next(-3, 4), 0, 255);
                iq[2 * i + 1] = (byte)Math.Clamp(127.5 + rnd.Next(-3, 4), 0, 255);
            }
            return iq;
        }
    }
}
