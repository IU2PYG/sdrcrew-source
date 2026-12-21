using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Tests
{
    /// <summary>Test transmitter: AX.25 UI frames, HDLC, NRZI, (G3RUH scrambler), Gaussian-filtered FSK as 8-bit IQ with noise, an offset and a Doppler ramp.</summary>
    internal static class GfskLink
    {
        public static ushort Fcs(byte[] d, int n)
        {
            var crc = 0xFFFF;
            for (var i = 0; i < n; i++) { crc ^= d[i]; for (var b = 0; b < 8; b++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1; }
            return (ushort)(crc ^ 0xFFFF);
        }

        public static byte[] Ax25(int counter)
        {
            var f = new List<byte>();
            void Call(string c, bool last) { var s = c.PadRight(6); foreach (var ch in s) f.Add((byte)(ch << 1)); f.Add((byte)(0x60 | (last ? 1 : 0))); }
            Call("CQ", false); Call("TESTSA", true); f.Add(0x03); f.Add(0xF0);
            foreach (var ch in $"SDRCrew test frame {counter:D4} 0123456789abcdefghij") f.Add((byte)ch);
            var a = f.ToArray(); var fcs = Fcs(a, a.Length);
            f.Add((byte)fcs); f.Add((byte)(fcs >> 8));
            return f.ToArray();
        }

        public static List<int> Bits(IEnumerable<byte[]> frames, bool g3ruh)
        {
            var bits = new List<int>();
            for (var i = 0; i < 24; i++) for (var b = 0; b < 8; b++) bits.Add((0x7E >> b) & 1);           // preamble flags
            foreach (var fr in frames)
            {
                var ones = 0;
                foreach (var by in fr)
                    for (var b = 0; b < 8; b++)
                    {
                        var bit = (by >> b) & 1; bits.Add(bit);
                        if (bit == 1) { if (++ones == 5) { bits.Add(0); ones = 0; } } else ones = 0;
                    }
                for (var i = 0; i < 4; i++) for (var b = 0; b < 8; b++) bits.Add((0x7E >> b) & 1);
            }
            for (var i = 0; i < 16; i++) for (var b = 0; b < 8; b++) bits.Add((0x7E >> b) & 1);
            // NRZI: a 0 changes the level, a 1 keeps it
            var lvl = 1; var nrzi = new List<int>(bits.Count);
            foreach (var b in bits) { if (b == 0) lvl ^= 1; nrzi.Add(lvl); }
            if (!g3ruh) return nrzi;
            var sr = 0; var outb = new List<int>(nrzi.Count);            // x^17 + x^12 + 1
            foreach (var b in nrzi) { var o = b ^ ((sr >> 11) & 1) ^ ((sr >> 16) & 1); sr = ((sr << 1) | o) & 0x1FFFF; outb.Add(o); }
            return outb;
        }

        /// <summary>The 8-bit IQ of the bits at <paramref name="rate"/>: Gaussian FSK (BT) with peak deviation <paramref name="devHz"/>, offset and drift in Hz, noise for Eb/N0 in dB.</summary>
        public static byte[] Iq(List<int> bits, int rate, double baud, double bt, double devHz, double offsetHz, double driftHzPerS, double ebN0Db, int seed, int leadNoiseSamples = 20000)
        {
            var sps = rate / baud; var n = (int)(bits.Count * sps) + 2 * leadNoiseSamples;
            // Gaussian pulse shaping of the NRZ levels
            var span = 4; var gl = (int)(span * sps) | 1; var g = new double[gl]; double sum = 0;
            var sigma = Math.Sqrt(Math.Log(2)) / (2 * Math.PI * bt) * baud;                    // in symbols: sqrt(ln2)/(2 pi BT)
            for (var i = 0; i < gl; i++) { var t = (i - gl / 2) / sps; g[i] = Math.Exp(-t * t / (2 * (sigma / baud) * (sigma / baud))); sum += g[i]; }
            for (var i = 0; i < gl; i++) g[i] /= sum;
            var nrz = new double[n];
            for (var i = 0; i < bits.Count; i++) { var s = leadNoiseSamples + (int)(i * sps); var e = leadNoiseSamples + (int)((i + 1) * sps); for (var k = s; k < e && k < n; k++) nrz[k] = bits[i] == 1 ? 1 : -1; }
            var rnd = new Random(seed);
            var noiseSigma = Math.Sqrt(rate / (baud * Math.Pow(10, ebN0Db / 10)) / 2);        // per component, signal power 1
            var buf = new byte[n * 2]; var ph = 0.0;
            for (var i = 0; i < n; i++)
            {
                double fm = 0; var c = i - gl / 2;
                for (var k = 0; k < gl; k++) { var j = c + k; if (j >= 0 && j < n) fm += g[gl - 1 - k] * nrz[j]; }
                var inBurst = i >= leadNoiseSamples && i < n - leadNoiseSamples;
                var f = (inBurst ? devHz * fm : 0) + offsetHz + driftHzPerS * i / rate;
                ph += 2 * Math.PI * f / rate;
                var amp = inBurst ? 1.0 : 0.0;
                double Gauss() { var u1 = 1 - rnd.NextDouble(); var u2 = rnd.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
                var re = amp * Math.Cos(ph) + noiseSigma * Gauss(); var im = amp * Math.Sin(ph) + noiseSigma * Gauss();
                var scale = 127.5 / (1 + 4.5 * noiseSigma);                                  // headroom for the noise peaks
                buf[2 * i] = (byte)Math.Clamp(Math.Round(127.5 + re * scale), 0, 255); buf[2 * i + 1] = (byte)Math.Clamp(Math.Round(127.5 + im * scale), 0, 255);
            }
            return buf;
        }
    }
}
