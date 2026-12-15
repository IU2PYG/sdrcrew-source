using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// NOAA POES HRPT demodulator: BPSK with split-phase (Manchester) data at 665 400 bit/s, no error correction. From complex samples at any rate of at least about 2 Msps:
    /// carrier from the line of the squared signal (a Manchester BPSK signal has no carrier but its square has a tone at twice the offset), block-wise phase tracking on the squared
    /// signal, continuous bit clock whose phase is chosen where the difference between the two half bits is largest, bit decision = first half minus second half, then the six
    /// 10-bit sync words (either polarity) give the frame alignment and the 11 090 words of every minor frame. Verified only on a transmitter of our own that re-encodes real frames.
    /// </summary>
    public static class NoaaHrptDemod
    {
        public const double BitRate = 665_400;
        private static readonly int[] SyncWords = { 0x284, 0x16F, 0x35C, 0x19D, 0x20F, 0x095 };

        /// <summary>Hard bits (before polarity resolution) from a piece of complex samples.</summary>
        public static byte[] Bits(float[] re, float[] im, double fs)
        {
            var n = re.Length; if (n < 4096) return Array.Empty<byte>();
            // coarse carrier: FFT of the squared signal over a power of two of samples
            var N = 1; while (N * 2 <= n && N < (1 << 20)) N *= 2; var fr = new double[N]; var fi = new double[N];
            double mre = 0, mim = 0; for (var k = 0; k < n; k++) { mre += re[k]; mim += im[k]; } mre /= n; mim /= n;       // the receiver DC spike must not pass as a carrier
            for (var k = 0; k < N; k++) { var a = re[k] - mre; var b = im[k] - mim; fr[k] = a * a - b * b; fi[k] = 2 * a * b; }
            SatIqPostDecoder.Fft(fr, fi); var pw = new double[N]; for (var k = 0; k < N; k++) pw[k] = fr[k] * fr[k] + fi[k] * fi[k];
            var pk = 0; double pv = -1; for (var k = 0; k < N; k++) { var f2 = (k < N / 2 ? k : k - N) * fs / N; if (Math.Abs(f2) > fs * 0.45) continue; if (pw[k] > pv) { pv = pw[k]; pk = k; } }
            double a1 = Math.Sqrt(pw[(pk + N - 1) % N]), b1 = Math.Sqrt(pw[pk]), c1 = Math.Sqrt(pw[(pk + 1) % N]); var den = a1 - 2 * b1 + c1; var frac = Math.Abs(den) > 1e-12 ? Math.Clamp(0.5 * (a1 - c1) / den, -0.5, 0.5) : 0;
            var idx = pk + frac; if (idx >= N / 2.0) idx -= N; var f0 = idx * fs / N / 2;            // carrier offset in Hz
            var w = -2 * Math.PI * f0 / fs; double cr = Math.Cos(w), ci = Math.Sin(w), zr = 1, zi = 0;
            var mr = new float[n]; var mi = new float[n];
            for (var k = 0; k < n; k++) { double xr = re[k] - mre, xi = im[k] - mim; mr[k] = (float)(xr * zr - xi * zi); mi[k] = (float)(xr * zi + xi * zr); var nr = zr * cr - zi * ci; zi = zr * ci + zi * cr; zr = nr; if ((k & 4095) == 4095) { var m = Math.Sqrt(zr * zr + zi * zi); zr /= m; zi /= m; } }
            // phase tracking on the squared signal, blocks of 1024 samples, unwrapped, smoothed, interpolated
            const int B = 1024; var nb = n / B; if (nb < 4) return Array.Empty<byte>(); var th = new double[nb];
            for (var b = 0; b < nb; b++) { double sr = 0, si = 0; for (var k = b * B; k < (b + 1) * B; k++) { double a = mr[k], c = mi[k]; sr += a * a - c * c; si += 2 * a * c; } th[b] = Math.Atan2(si, sr) / 2; }
            for (var b = 1; b < nb; b++) { while (th[b] - th[b - 1] > Math.PI / 2) th[b] -= Math.PI; while (th[b] - th[b - 1] < -Math.PI / 2) th[b] += Math.PI; }
            var sm = new double[nb]; for (var b = 0; b < nb; b++) { double s = 0; var c = 0; for (var q = Math.Max(0, b - 1); q <= Math.Min(nb - 1, b + 1); q++) { s += th[q]; c++; } sm[b] = s / c; }
            var x = new double[n]; var C = new double[n + 1];
            for (var k = 0; k < n; k++)
            {
                var pos = (k + 0.5) / B - 0.5; var b0 = (int)Math.Floor(pos); var f = pos - b0; var i0 = Math.Clamp(b0, 0, nb - 1); var i1 = Math.Clamp(b0 + 1, 0, nb - 1); var ph = sm[i0] * (1 - f) + sm[i1] * f;
                x[k] = mr[k] * Math.Cos(ph) + mi[k] * Math.Sin(ph); C[k + 1] = C[k] + x[k];
            }
            double Cint(double t) { if (t <= 0) return 0; var i = (int)t; if (i >= n) return C[n]; return C[i] + (t - i) * x[i]; }
            // bit clock: Tb samples per bit; candidates for the phase within one bit, chosen per block of 4096 bits (smoothed over five blocks), then one continuous grid
            var tb = fs / BitRate; const int Phases = 16; const int BlockBits = 4096; var blockLen = BlockBits * tb; var nblk = (int)(n / blockLen); if (nblk < 2) return Array.Empty<byte>();
            var E = new double[nblk, Phases];
            for (var b = 0; b < nblk; b++) for (var q = 0; q < Phases; q++) { double e = 0; for (var k = 0; k < BlockBits; k += 4) { var t0 = b * blockLen + q * tb / Phases + k * tb; var d = (Cint(t0 + tb / 2) - Cint(t0)) - (Cint(t0 + tb) - Cint(t0 + tb / 2)); e += Math.Abs(d); } E[b, q] = e; }
            var bits = new List<byte>((int)(n / tb) + 8); double next = 0;
            for (var b = 0; b < nblk; b++)
            {
                var bq = 0; double be = -1; for (var q = 0; q < Phases; q++) { double e = 0; for (var d2 = Math.Max(0, b - 2); d2 <= Math.Min(nblk - 1, b + 2); d2++) e += E[d2, q]; if (e > be) { be = e; bq = q; } }
                var phase = b * blockLen + bq * tb / Phases; var end = (b + 1) * blockLen;
                while (next < end) { var j = Math.Round((next - phase) / tb); var t0 = phase + j * tb; if (t0 < 0) t0 = 0; if (t0 + tb >= n - 2) break; var d = (Cint(t0 + tb / 2) - Cint(t0)) - (Cint(t0 + tb) - Cint(t0 + tb / 2)); bits.Add((byte)(d > 0 ? 1 : 0)); next = t0 + tb; }
            }
            return bits.ToArray();
        }

        /// <summary>10-bit words of the frames found in a bit stream (sync pattern within 6 bit errors, either polarity, frame spacing 110 900 bits).</summary>
        public static List<ushort[]> Frames(byte[] bits)
        {
            var best = new List<ushort[]>(); ulong pattern = 0; foreach (var wd in SyncWords) pattern = (pattern << 10) | (uint)wd;
            for (var pol = 0; pol < 2; pol++)
            {
                var starts = new List<long>(); ulong reg = 0; long last = -1_000_000;
                for (long i = 0; i < bits.Length; i++)
                {
                    reg = (reg << 1) | (uint)(bits[i] ^ pol);
                    if (i >= 59 && BitOperations.PopCount((reg & 0x0FFFFFFFFFFFFFFFUL) ^ pattern) <= 6 && i - 59 - last > 1000) { last = i - 59; starts.Add(last); }
                }
                var frames = new List<ushort[]>();
                foreach (var s in starts) { if (s + 110_900 > bits.Length) break; var f = new ushort[NoaaHrpt.FrameWords]; for (var k = 0; k < f.Length; k++) { var v = 0; for (var q = 0; q < 10; q++) v = (v << 1) | (bits[s + 10L * k + q] ^ pol); f[k] = (ushort)v; } frames.Add(f); }
                if (frames.Count > best.Count) best = frames;
            }
            return best;
        }

        /// <summary>Decodes a cu8 recording of NOAA HRPT into AVHRR pictures (pieces of 2^22 samples; a frame cut at a piece boundary is lost).</summary>
        public static NoaaHrpt.Result DecodeCu8(string path, double fs, int year, string outDir, Action<string>? progress = null, Action<string>? log = null, Func<(string L1, string L2)?>? tle = null)
        {
            using var f = File.OpenRead(path); var seg = 1 << 22; var raw = new byte[seg * 2]; var words = new List<ushort>();
            while (true)
            {
                var n = f.Read(raw, 0, raw.Length) / 2; if (n < 100_000) break;
                var re = new float[n]; var im = new float[n]; for (var k = 0; k < n; k++) { re[k] = (raw[2 * k] - 127.5f) / 127.5f; im[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
                var fr = Frames(Bits(re, im, fs)); foreach (var fm in fr) words.AddRange(fm);
                progress?.Invoke($"NOAA HRPT {100.0 * f.Position / Math.Max(1, f.Length):0}%, {words.Count / NoaaHrpt.FrameWords} frame");
            }
            var all = words.ToArray(); var lines = NoaaHrpt.ParseWords(all, year);
            return NoaaHrpt.Finish(lines, outDir, log, tle, words: all);
        }
    }
}
