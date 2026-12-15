using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Ais
{
    /// <summary>
    /// A made-up AIS recording: a few ships sending position and static messages on both channels, as the 8-bit IQ a dongle would
    /// deliver at 960 kS/s (GMSK bursts with their own carrier offsets, noise, quantisation). It goes through the same receive chain
    /// as the real signal, so it shows that the receiver works even where there are no ships to hear.
    /// </summary>
    public static class AisSelfTest
    {
        private const int Fs = AisEngine.SampleRate, Sps = Fs / 9600;

        private readonly record struct Ship(int Mmsi, string Name, string Call, int Type, string Dest, double DLat, double DLon, double Sog, double Cog);

        private static readonly Ship[] Ships =
        {
            new(247999001, "PROVA ALFA", "IPRV1", 70, "GENOVA", 0.03, -0.05, 12.4, 80),
            new(247999002, "PROVA BRAVO", "IPRV2", 80, "LA SPEZIA", -0.04, 0.06, 8.1, 215),
            new(247999003, "PROVA CHARLIE", "IPRV3", 60, "LIVORNO", 0.07, 0.02, 17.6, 310),
            new(247999004, "PROVA DELTA", "IPRV4", 37, "PORTOFINO", -0.02, -0.08, 5.3, 140),
        };

        /// <summary>Messages of the test ships belong to no real vessel: they are not kept in the saved ship table.</summary>
        public static bool IsFake(int mmsi) => mmsi / 1000 == 247999;

        public static byte[] Generate(double lat, double lon, int seconds = 25, double dongleErrorHz = 0, double noiseSd = 20, double amplitude = 25)
        {
            var rnd = new Random(11);
            var total = Fs * seconds;
            var re = new double[total]; var im = new double[total];
            foreach (var chHz in new[] { -25000.0, 25000.0 })
            {
                var pos = rnd.Next(30000, 90000);
                var n = 0;
                while (true)
                {
                    var ship = Ships[n % Ships.Length];
                    var bits = n % 6 == 5 ? Static(Ships[(n / 6) % Ships.Length]) : Position(ship, lat, lon, n);
                    var f = Frequency(Burst(bits));
                    if (pos + f.Length + 10 >= total) break;
                    var cfo = (rnd.NextDouble() * 2 - 1) * 1500 + dongleErrorHz;
                    var ph = rnd.NextDouble() * 6.28;
                    for (var i = 0; i < f.Length; i++)
                    {
                        ph += 2 * Math.PI * (chHz + cfo + 2400 * f[i]) / Fs;
                        re[pos + i] += amplitude * Math.Cos(ph); im[pos + i] += amplitude * Math.Sin(ph);
                    }
                    n++;
                    pos += f.Length + rnd.Next(120000, 380000);
                }
            }
            var iq = new byte[2 * total];
            double G() { var u = 1 - rnd.NextDouble(); return Math.Sqrt(-2 * Math.Log(u)) * Math.Cos(2 * Math.PI * rnd.NextDouble()); }
            for (var i = 0; i < total; i++)
            {
                iq[2 * i] = (byte)Math.Clamp(Math.Round(127.5 + re[i] + noiseSd * G()), 0, 255);
                iq[2 * i + 1] = (byte)Math.Clamp(Math.Round(127.5 + im[i] + noiseSd * G()), 0, 255);
            }
            return iq;
        }

        private static void Put(List<int> b, int at, int len, long v)
        {
            while (b.Count < at + len) b.Add(0);
            for (var i = 0; i < len; i++) b[at + i] = (int)((v >> (len - 1 - i)) & 1);
        }

        private static void PutStr(List<int> b, int at, string s, int chars)
        {
            for (var i = 0; i < chars; i++) { var c = i < s.Length ? s[i] : '@'; Put(b, at + i * 6, 6, c >= 64 ? c - 64 : c); }
        }

        private static List<int> Position(Ship s, double lat, double lon, int n)
        {
            var b = new List<int>();
            var move = n / 10.0 * 0.002;
            Put(b, 0, 6, 1); Put(b, 8, 30, s.Mmsi); Put(b, 38, 4, 0); Put(b, 42, 8, 0x80);
            Put(b, 50, 10, (long)(s.Sog * 10));
            Put(b, 61, 28, (long)Math.Round((lon + s.DLon + move) * 600000) & 0xFFFFFFF);
            Put(b, 89, 27, (long)Math.Round((lat + s.DLat + move) * 600000) & 0x7FFFFFF);
            Put(b, 116, 12, (long)(s.Cog * 10)); Put(b, 128, 9, (long)s.Cog);
            while (b.Count < 168) b.Add(0);
            return b;
        }

        private static List<int> Static(Ship s)
        {
            var b = new List<int>();
            Put(b, 0, 6, 5); Put(b, 8, 30, s.Mmsi); Put(b, 40, 30, 0);
            PutStr(b, 70, s.Call, 7); PutStr(b, 112, s.Name, 20); Put(b, 232, 8, s.Type);
            Put(b, 240, 9, 120); Put(b, 249, 9, 30); Put(b, 258, 6, 8); Put(b, 264, 6, 8);
            Put(b, 274, 4, 11); Put(b, 278, 5, 3); Put(b, 283, 5, 14); Put(b, 288, 6, 30); Put(b, 294, 8, 70);
            PutStr(b, 302, s.Dest, 20);
            while (b.Count < 424) b.Add(0);
            return b;
        }

        // HDLC frame with CRC, stuffing, flags, training sequence, NRZI: the line levels of one burst
        private static List<int> Burst(List<int> payload)
        {
            var d = new List<int>(payload);
            for (var i = 0; i < d.Count; i += 8) d.Reverse(i, Math.Min(8, d.Count - i));   // every octet goes on the air least significant bit first
            var crc = 0xFFFF;
            for (var i = 0; i + 8 <= d.Count; i += 8)
            {
                var v = 0; for (var k = 0; k < 8; k++) v |= d[i + k] << k;
                crc ^= v; for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
            }
            crc ^= 0xFFFF;
            for (var k = 0; k < 16; k++) d.Add((crc >> k) & 1);
            var bits = new List<int>();
            for (var i = 0; i < 24; i++) bits.Add(i % 2);
            void Flag() { for (var k = 0; k < 8; k++) bits.Add((0x7E >> k) & 1); }
            Flag();
            var ones = 0;
            foreach (var x in d) { bits.Add(x); if (x == 1) { if (++ones == 5) { bits.Add(0); ones = 0; } } else ones = 0; }
            Flag();
            for (var i = 0; i < 24; i++) bits.Add(0);
            var line = new List<int>(); var l = 1;
            foreach (var x in bits) { if (x == 0) l ^= 1; line.Add(l); }
            return line;
        }

        // Gaussian-filtered (BT 0.4) NRZ, one value per sample at 960 kS/s
        private static double[] Frequency(List<int> line)
        {
            var n = line.Count * Sps;
            var nrz = new double[n];
            for (var i = 0; i < n; i++) nrz[i] = line[i / Sps] == 1 ? 1 : -1;
            var sigma = Math.Sqrt(Math.Log(2)) / (2 * Math.PI * 0.4) * Sps;
            var half = 2 * Sps;
            var g = new double[2 * half + 1]; double gs = 0;
            for (var k = -half; k <= half; k++) { g[k + half] = Math.Exp(-k * k / (2 * sigma * sigma)); gs += g[k + half]; }
            for (var k = 0; k < g.Length; k++) g[k] /= gs;
            var f = new double[n];
            for (var i = 0; i < n; i++)
            {
                double a = 0;
                for (var k = -half; k <= half; k += 2) { var j = Math.Clamp(i + k, 0, n - 1); a += nrz[j] * g[k + half] * 2; }
                f[i] = a;
            }
            return f;
        }
    }
}
