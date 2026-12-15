using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>The FSK demodulator of the generic receiver (SatDump's <c>fsk_demod</c>): frequency discriminator, matched filter, clock recovery; one soft value a bit.</summary>
    public static class FskSoft
    {
        public static float[] Demodulate(float[] re, float[] im, double fs, double baud)
        {
            var n = re.Length; var sps = fs / baud; if (n < 4 * sps) return Array.Empty<float>();
            // the mean frequency is the tuning error: the signal is moved to zero and filtered to its own width before the discriminator
            double sumRe = 0, sumIm = 0;
            for (var i = 1; i < n; i++) { sumRe += re[i] * re[i - 1] + im[i] * im[i - 1]; sumIm += im[i] * re[i - 1] - re[i] * im[i - 1]; }
            (re, im) = Channel(re, im, Math.Atan2(sumIm, sumRe), 0.8 * baud / fs);
            var f = new float[n];
            for (var i = 1; i < n; i++) f[i] = MathF.Atan2(im[i] * re[i - 1] - re[i] * im[i - 1], re[i] * re[i - 1] + im[i] * im[i - 1]);
            // the frequency error is the average over a long stretch (the data are scrambled: as many ones as zeros)
            var block = (int)(1000 * sps); var w = Math.Max(1, (int)Math.Round(sps));
            var y = new float[n]; double run = 0;
            for (var at = 0; at < n; at += block)
            {
                var len = Math.Min(block, n - at); double mean = 0; for (var i = at; i < at + len; i++) mean += f[i]; mean /= len;
                for (var i = at; i < at + len; i++) f[i] -= (float)mean;
            }
            for (var i = 0; i < n; i++) { run += f[i]; if (i >= w) run -= f[i - w]; y[i] = (float)(run / w); }

            var o = new List<float>((int)(n / sps) + 8); double t = sps, period = sps, amplitude = 0; float previous = 0;
            float At(double p) { var i = (int)p; var a = (float)(p - i); return y[i] + a * (y[i + 1] - y[i]); }
            while (t < n - 2)
            {
                var v = At(t); var mid = At(t - period / 2);
                amplitude += 0.01 * (Math.Abs(v) - amplitude); var scale = amplitude > 1e-9 ? 1 / amplitude : 0;
                o.Add((float)(v * scale));
                // Gardner: at a transition the sample half way between the two decisions must be zero
                var error = Math.Clamp((previous - v) * mid * scale * scale, -1, 1); previous = v;
                period = Math.Clamp(period + 0.0005 * error * sps * 0.1, sps * 0.995, sps * 1.005);
                t += period + 0.08 * error * sps;
            }
            return o.ToArray();
        }

        /// <summary>Removes a frequency of <paramref name="turn"/> radians a sample and low-passes at <paramref name="cut"/> (of the sample rate).</summary>
        private static (float[] Re, float[] Im) Channel(float[] re, float[] im, double turn, double cut)
        {
            var n = re.Length; var mr = new float[n]; var mi = new float[n];
            var step = System.Numerics.Complex.FromPolarCoordinates(1, -turn); var w = System.Numerics.Complex.One;
            for (var i = 0; i < n; i++)
            {
                mr[i] = (float)(re[i] * w.Real - im[i] * w.Imaginary); mi[i] = (float)(re[i] * w.Imaginary + im[i] * w.Real);
                w *= step; if ((i & 1023) == 0) w /= w.Magnitude;
            }
            var half = (int)Math.Ceiling(1.5 / cut); var h = new float[2 * half + 1]; double sum = 0;
            for (var k = 0; k < h.Length; k++)
            {
                var t = k - half; var v = (t == 0 ? 2 * cut : Math.Sin(2 * Math.PI * cut * t) / (Math.PI * t)) * (0.54 + 0.46 * Math.Cos(Math.PI * t / half)); h[k] = (float)v; sum += v;
            }
            for (var k = 0; k < h.Length; k++) h[k] = (float)(h[k] / sum);
            var or = new float[n]; var oi = new float[n];
            for (var i = half; i < n - half; i++)
            {
                float a = 0, b = 0;
                for (var k = 0; k < h.Length; k++) { a += h[k] * mr[i - half + k]; b += h[k] * mi[i - half + k]; }
                or[i] = a; oi[i] = b;
            }
            return (or, oi);
        }
    }

    /// <summary>AX.25 packets of a 9600-baud satellite link (G3RUH scrambler, NRZI, HDLC), written as KISS frames.</summary>
    public static class Ax25Link
    {
        public static List<CcsdsFrameDecoder.Frame> Decode(float[] soft)
        {
            var o = new List<CcsdsFrameDecoder.Frame>(); uint line = 0; var last = 0; var ones = 0; var bits = new List<byte>();
            foreach (var s in soft)
            {
                var b = s > 0 ? 1 : 0; line = line << 1 | (uint)b;
                var d = (int)((b ^ (line >> 12) ^ (line >> 17)) & 1);                // G3RUH
                var bit = d == last ? 1 : 0; last = d;                               // NRZI
                if (ones == 6 && bit == 0)
                {   // flag 01111110: the seven bits already taken belong to it
                    if (bits.Count >= 7) bits.RemoveRange(bits.Count - 7, 7);
                    Emit(bits, o); bits.Clear(); ones = 0; continue;
                }
                if (bit == 1) { if (++ones > 6) { bits.Clear(); continue; } bits.Add(1); continue; }
                var stuffed = ones == 5; ones = 0;
                if (!stuffed) bits.Add(0);
                if (bits.Count > 8 * 1100) bits.Clear();
            }
            return o;
        }

        private static void Emit(List<byte> bits, List<CcsdsFrameDecoder.Frame> o)
        {
            if (bits.Count % 8 != 0 || bits.Count < 8 * 17) return;
            var data = new byte[bits.Count / 8];
            for (var i = 0; i < bits.Count; i++) data[i >> 3] |= (byte)(bits[i] << (i & 7));
            if (Crc(data.AsSpan(0, data.Length - 2)) != (data[^2] | data[^1] << 8)) return;
            var kiss = new List<byte> { 0xC0, 0x00 };
            foreach (var b in data.AsSpan(0, data.Length - 2))
            {
                if (b == 0xC0) { kiss.Add(0xDB); kiss.Add(0xDC); }
                else if (b == 0xDB) { kiss.Add(0xDB); kiss.Add(0xDD); }
                else kiss.Add(b);
            }
            kiss.Add(0xC0);
            o.Add(new CcsdsFrameDecoder.Frame(kiss.ToArray(), true, 0));
        }

        public static int Crc(ReadOnlySpan<byte> data)
        {
            var c = 0xFFFF;
            foreach (var b in data) { c ^= b; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? c >> 1 ^ 0x8408 : c >> 1; }
            return ~c & 0xFFFF;
        }
    }
}
