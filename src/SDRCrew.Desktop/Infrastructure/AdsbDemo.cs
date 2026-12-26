using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Infrastructure
{
    // Developer aid, active only when SDRCREW_ADSB_DEMO=1: feeds the ADS-B tracker a handful of simulated
    // aircraft as real, CRC-valid DF17 frames (identification, CPR-encoded positions, velocity), so the
    // ADS-B view can be exercised and checked without any 1090 MHz traffic on the air.
    public static class AdsbDemo
    {
        private sealed class Plane
        {
            public string Icao = "", Callsign = "";
            public double Lat, Lon, AltFt, GsKt, TrackDeg;
            public int VRateFpm;
        }

        public static void StartIfRequested(ModuleManager manager)
        {
            if (Environment.GetEnvironmentVariable("SDRCREW_ADSB_DEMO") != "1") return;
            _ = Task.Run(() => RunAsync(manager));
        }

        private static async Task RunAsync(ModuleManager manager)
        {
            var planes = new List<Plane>
            {
                new() { Icao = "300A11", Callsign = "AZA204", Lat = 45.20, Lon = 8.60, AltFt = 34000, GsKt = 450, TrackDeg = 75, VRateFpm = 0 },
                new() { Icao = "4CA123", Callsign = "RYR8XK", Lat = 46.40, Lon = 9.00, AltFt = 38000, GsKt = 470, TrackDeg = 130, VRateFpm = 0 },
                new() { Icao = "3C6444", Callsign = "DLH9WP", Lat = 45.90, Lon = 10.40, AltFt = 36000, GsKt = 430, TrackDeg = 200, VRateFpm = 0 },
                new() { Icao = "406123", Callsign = "EZY45AB", Lat = 45.35, Lon = 9.10, AltFt = 12000, GsKt = 300, TrackDeg = 310, VRateFpm = 1800 },
                new() { Icao = "400A2B", Callsign = "BAW2606", Lat = 44.90, Lon = 9.90, AltFt = 28000, GsKt = 410, TrackDeg = 20, VRateFpm = 0 },
                new() { Icao = "3944A0", Callsign = "AFR1233", Lat = 45.55, Lon = 9.25, AltFt = 5200, GsKt = 210, TrackDeg = 45, VRateFpm = -1200 },
                new() { Icao = "0D0BBA", Callsign = "AMX1", Lat = 45.05, Lon = 9.70, AltFt = 35975, GsKt = 403, TrackDeg = 230, VRateFpm = 0 },
            };
            // more traffic all around, plus one real airframe (EI-DTE) so that the card finds its data and photo
            planes.Add(new() { Icao = "4CA798", Callsign = "ITY1463", Lat = 45.62, Lon = 11.35, AltFt = 24000, GsKt = 400, TrackDeg = 250, VRateFpm = -900 });
            var rnd = new Random(7);
            var airlines = new[] { ("300A", "ITY"), ("4CA2", "RYR"), ("3C65", "DLH"), ("4400", "AUA"), ("4B17", "SWR"), ("3949", "AFR"), ("4845", "KLM"), ("4068", "EZY"), ("47A1", "NOZ"), ("471F", "WZZ") };
            for (var i = 0; i < 28; i++)
            {
                var (prefix, code) = airlines[i % airlines.Length];
                planes.Add(new()
                {
                    Icao = prefix + i.ToString("X2"), Callsign = code + rnd.Next(100, 999),
                    Lat = 44.1 + rnd.NextDouble() * 2.6, Lon = 8.2 + rnd.NextDouble() * 5.6,
                    AltFt = rnd.Next(4, 40) * 1000, GsKt = rnd.Next(220, 480), TrackDeg = rnd.Next(0, 360),
                });
            }

            for (var tick = 0; ; tick++)
            {
                foreach (var p in planes)
                {
                    var distNm = p.GsKt / 3600.0;
                    var rad = p.TrackDeg * Math.PI / 180;
                    p.Lat += distNm * Math.Cos(rad) / 60;
                    p.Lon += distNm * Math.Sin(rad) / (60 * Math.Cos(p.Lat * Math.PI / 180));
                    p.AltFt = Math.Clamp(p.AltFt + p.VRateFpm / 60.0, 1000, 41000);

                    manager.Adsb.InjectFrame(PositionFrame(p, odd: false));
                    manager.Adsb.InjectFrame(PositionFrame(p, odd: true));
                    if (tick % 2 == 0) manager.Adsb.InjectFrame(VelocityFrame(p));
                    if (tick % 5 == 0) manager.Adsb.InjectFrame(IdentFrame(p));
                    if (tick % 4 == 0) ExtraFrames(manager, p, planes.IndexOf(p), tick);
                }
                await Task.Delay(1000);
            }
        }

        // The other kinds of message a transponder sends: replies to radar (squawk, altitude), all-call, status with an emergency, airspeed / heading,
        // target state. Replies carry the aircraft address where the parity would be (that is what the demodulator hands to the decoder).
        private static void ExtraFrames(ModuleManager manager, Plane p, int index, int tick)
        {
            var icao = Convert.ToInt32(p.Icao, 16);
            var squawks = new[] { "1000", "7000", "2000", "7700", "1200", "4521", "7000" };
            manager.Adsb.InjectFrame(Short(5, icao, f => SetBits(f, 20, 13, SquawkField((index < squawks.Length ? squawks[index] : "1000")))));
            manager.Adsb.InjectFrame(Short(4, icao, f => SetBits(f, 20, 13, AltField((int)p.AltFt))));
            manager.Adsb.InjectFrame(Short(11, icao, f => { }));
            if (index == 3) manager.Adsb.InjectFrame(BuildMe(p.Icao, 28, me => { SetMe(me, 6, 3, 1); SetMe(me, 9, 3, 3); SetMe(me, 12, 13, SquawkField("7700")); }));
            if (index == 1) manager.Adsb.InjectFrame(BuildMe(p.Icao, 19, me => { SetMe(me, 6, 3, 3); SetMe(me, 14, 1, 1); SetMe(me, 15, 10, (int)(p.TrackDeg * 1024 / 360)); SetMe(me, 26, 10, 281); SetMe(me, 38, 9, 1); SetMe(me, 49, 1, 1); SetMe(me, 50, 7, 5); }));
            if (index == 0) manager.Adsb.InjectFrame(BuildMe(p.Icao, 29, me => { SetMe(me, 6, 2, 1); SetMe(me, 10, 11, 34000 / 32 + 1); SetMe(me, 21, 9, 16); }));
            if (index == 0) manager.Adsb.InjectFrame(BuildMe(p.Icao, 31, me => { SetMe(me, 41, 3, 2); }));
            if (index == 2) manager.Adsb.InjectFrame(Reply(20, icao, f => { SetBits(f, 20, 13, AltField((int)p.AltFt)); SetBits(f, 33, 8, 0x20); SetBits(f, 41, 48, 0x0ABCDEF12345L >> 0); }));
        }

        private static void SetBits(byte[] b, int start1, int len, long value)
        {
            for (var i = 0; i < len; i++)
            {
                var pos = start1 - 1 + i;
                var bit = (int)((value >> (len - 1 - i)) & 1);
                if (bit == 1) b[pos >> 3] |= (byte)(0x80 >> (pos & 7)); else b[pos >> 3] &= (byte)~(0x80 >> (pos & 7));
            }
        }

        private static void SetMe(byte[] f, int meBit, int len, int value) => SetBits(f, 32 + meBit, len, value);

        private static int AltField(int ft)
        {
            var n = (ft + 1000) / 25;
            return ((n >> 5) << 7) | (((n >> 4) & 1) << 5) | (1 << 4) | (n & 0xF);
        }

        private static int SquawkField(string sq)
        {
            var slots = SDRCrew.Web.Services.ModeAcCodes.EncodeSquawk(int.Parse(sq));
            var v = 0;
            for (var i = 0; i < 13; i++) v = (v << 1) | (slots[i] ? 1 : 0);
            return v;
        }

        private static byte[] Short(int df, int icao, Action<byte[]> fill)
        {
            var f = new byte[7];
            f[0] = (byte)(df << 3);
            fill(f);
            f[4] = (byte)(icao >> 16); f[5] = (byte)(icao >> 8); f[6] = (byte)icao;
            if (df == 11) { f[0] |= 5; f[1] = (byte)(icao >> 16); f[2] = (byte)(icao >> 8); f[3] = (byte)icao; f[4] = f[5] = f[6] = 0; }
            return f;
        }

        private static byte[] Reply(int df, int icao, Action<byte[]> fill)
        {
            var f = new byte[14];
            f[0] = (byte)(df << 3);
            fill(f);
            f[11] = (byte)(icao >> 16); f[12] = (byte)(icao >> 8); f[13] = (byte)icao;
            return f;
        }

        private static byte[] BuildMe(string icaoHex, int tc, Action<byte[]> fill)
        {
            var f = new byte[14];
            f[0] = (17 << 3) | 5;
            var icao = Convert.ToInt32(icaoHex, 16);
            f[1] = (byte)(icao >> 16); f[2] = (byte)(icao >> 8); f[3] = (byte)icao;
            SetBits(f, 33, 5, tc);
            fill(f);
            var crc = Crc24(f);
            f[11] = (byte)(crc >> 16); f[12] = (byte)(crc >> 8); f[13] = (byte)crc;
            return f;
        }

        // ---- DF17 encoders ----

        private static byte[] Build(string icaoHex, ulong me)
        {
            var f = new byte[14];
            f[0] = (17 << 3) | 5;
            var icao = Convert.ToInt32(icaoHex, 16);
            f[1] = (byte)(icao >> 16); f[2] = (byte)(icao >> 8); f[3] = (byte)icao;
            for (var i = 0; i < 7; i++) f[4 + i] = (byte)(me >> (8 * (6 - i)));
            var crc = Crc24(f); // parity field is still zero here: the remainder is exactly what to append
            f[11] = (byte)(crc >> 16); f[12] = (byte)(crc >> 8); f[13] = (byte)crc;
            return f;
        }

        private static byte[] IdentFrame(Plane p)
        {
            ulong me = 4UL << 51 | (ulong)(p.Icao == "4CA798" ? 3 : Math.Abs(p.Icao.GetHashCode()) % 6 + 1) << 48;
            var text = p.Callsign.PadRight(8);
            for (var i = 0; i < 8; i++) me |= (ulong)Code(text[i]) << (42 - 6 * i);
            return Build(p.Icao, me);
        }

        private static int Code(char c)
        {
            if (c >= 'A' && c <= 'Z') return c - 'A' + 1;
            if (c >= '0' && c <= '9') return c - '0' + 48;
            return 32; // space
        }

        private static byte[] PositionFrame(Plane p, bool odd)
        {
            var n = (int)Math.Round((p.AltFt + 1000) / 25);
            var alt12 = ((n & 0x7F0) << 1) | 0x10 | (n & 0x0F); // Q bit set: 25 ft resolution
            var (lat17, lon17) = CprEncode(p.Lat, p.Lon, odd);
            ulong me = 11UL << 51 | (ulong)alt12 << 36 | (odd ? 1UL : 0UL) << 34 | (ulong)lat17 << 17 | (ulong)lon17;
            return Build(p.Icao, me);
        }

        private static byte[] VelocityFrame(Plane p)
        {
            var rad = p.TrackDeg * Math.PI / 180;
            var vE = p.GsKt * Math.Sin(rad);
            var vN = p.GsKt * Math.Cos(rad);
            var vew = (int)Math.Round(Math.Abs(vE)) + 1;
            var vns = (int)Math.Round(Math.Abs(vN)) + 1;
            var vr = Math.Abs(p.VRateFpm) / 64 + 1;
            ulong me = 19UL << 51 | 1UL << 48
                       | (vE < 0 ? 1UL : 0UL) << 42 | (ulong)vew << 32
                       | (vN < 0 ? 1UL : 0UL) << 31 | (ulong)vns << 21
                       | (p.VRateFpm < 0 ? 1UL : 0UL) << 19 | (ulong)vr << 10;
            return Build(p.Icao, me);
        }

        // ---- CPR (airborne, 17-bit) ----

        private static int NL(double lat)
        {
            lat = Math.Abs(lat);
            if (lat == 0) return 59;
            if (lat >= 87) return 1;
            var a = 1 - Math.Cos(Math.PI / 30);
            var b = Math.Pow(Math.Cos(lat * Math.PI / 180), 2);
            return (int)Math.Floor(2 * Math.PI / Math.Acos(1 - a / b));
        }

        private static double Mod(double x, double y) => x - y * Math.Floor(x / y);

        private static (int Lat17, int Lon17) CprEncode(double lat, double lon, bool odd)
        {
            var i = odd ? 1 : 0;
            var dLat = 360.0 / (60 - i);
            var yz = (int)Math.Floor(131072 * Mod(lat, dLat) / dLat + 0.5);
            var rLat = dLat * (yz / 131072.0 + Math.Floor(lat / dLat));
            var dLon = 360.0 / Math.Max(NL(rLat) - i, 1);
            var xz = (int)Math.Floor(131072 * Mod(lon, dLon) / dLon + 0.5);
            return (yz & 0x1FFFF, xz & 0x1FFFF);
        }

        // Mode S CRC-24 (generator 0xFFF409) over all 112 bits.
        private static int Crc24(byte[] frame)
        {
            var crc = 0;
            for (var b = 0; b < 112; b++)
            {
                var bit = (frame[b >> 3] >> (7 - (b & 7))) & 1;
                var top = ((crc >> 23) & 1) ^ bit;
                crc = (crc << 1) & 0xFFFFFF;
                if (top == 1) crc ^= 0xFFF409;
            }
            return crc;
        }
    }
}
