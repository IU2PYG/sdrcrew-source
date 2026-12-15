using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// NOAA APT (137 MHz weather pictures), native. The FM audio carries a 2400 Hz subcarrier whose amplitude is the picture: 4160 words
    /// per second, 2080 per line (two lines a second): sync A (39), space A (47), image A (909), telemetry A (45), sync B (39), space B (47),
    /// image B (909), telemetry B (45). The line starts are found by correlating the sync A pattern of seven 1040 Hz pulses.
    /// </summary>
    public static class AptDecoder
    {
        public const int LineWords = 2080, ImageA = 86, ImageB = 1126, ImageLen = 909;
        private const double WordRate = 4160, WorkRate = 20800;

        public sealed class Result
        {
            public int Lines { get; init; }
            /// <summary>Lines x 2080 values, 0..255 after the levels were stretched.</summary>
            public byte[] Raw { get; init; } = Array.Empty<byte>();
            public double MeanSyncCorrelation { get; init; }
            public int SyncedLines { get; init; }
            /// <summary>True when the levels came from the telemetry wedges instead of the picture histogram.</summary>
            public bool Calibrated { get; init; }
            /// <summary>Channel numbers read from the telemetry (1 = visible, 2 = near infrared, 3 = 3.7 um, 4 and 5 = thermal infrared); 0 = unknown.</summary>
            public int ChannelA { get; init; }
            public int ChannelB { get; init; }
        }

        // ---------------------------------------------------------------- front end
        /// <summary>FM discriminator of u8 IQ at <paramref name="rate"/>, then audio at 20800 Hz.</summary>
        public static float[] AudioFromIq(string cu8, int rate)
        {
            var audio48 = new List<float>(); float pRe = 0, pIm = 0; double acc = 0; var n = 0; var dec = rate / 48000;
            var buf = new byte[1 << 17]; double mean = 0;
            using var fs = File.OpenRead(cu8); int got;
            while ((got = fs.Read(buf, 0, buf.Length)) >= 2)
                for (var i = 0; i + 1 < got; i += 2)
                {
                    var re = (buf[i] - 127.5f) / 127.5f; var im = (buf[i + 1] - 127.5f) / 127.5f;
                    var d = Math.Atan2(re * pIm - im * pRe, re * pRe + im * pIm); pRe = re; pIm = im;
                    acc += d; n++;
                    if (n == dec) { var v = acc / n; mean += (v - mean) * 0.0005; audio48.Add((float)(v - mean)); acc = 0; n = 0; }
                }
            return Resample(audio48.ToArray(), 48000.0, WorkRate);
        }

        public static float[] Resample(float[] x, double from, double to)
        {
            if (Math.Abs(from - to) < 1e-6) return x;
            // low-pass below the lower of the two Nyquist limits, then linear interpolation
            var cutoff = Math.Min(from, to) * 0.45;
            var h = Fir(cutoff / from, 63);
            var y = Convolve(x, h);
            var outLen = (int)(y.Length * to / from);
            var r = new float[outLen];
            for (var i = 0; i < outLen; i++)
            {
                var p = i * from / to; var k = (int)p; var f = (float)(p - k);
                r[i] = k + 1 < y.Length ? y[k] * (1 - f) + y[k + 1] * f : y[Math.Min(k, y.Length - 1)];
            }
            return r;
        }

        private static float[] Fir(double normCutoff, int taps)
        {
            var h = new float[taps]; var m = (taps - 1) / 2.0; double sum = 0;
            for (var i = 0; i < taps; i++)
            {
                var t = i - m; var s = t == 0 ? 2 * normCutoff : Math.Sin(2 * Math.PI * normCutoff * t) / (Math.PI * t);
                var w = 0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (taps - 1)); h[i] = (float)(s * w); sum += h[i];
            }
            for (var i = 0; i < taps; i++) h[i] /= (float)sum;
            return h;
        }

        private static float[] Convolve(float[] x, float[] h)
        {
            var y = new float[x.Length]; var half = h.Length / 2;
            for (var i = 0; i < x.Length; i++)
            {
                double a = 0;
                for (var k = 0; k < h.Length; k++) { var j = i + k - half; if (j >= 0 && j < x.Length) a += x[j] * h[k]; }
                y[i] = (float)a;
            }
            return y;
        }

        /// <summary>Amplitude of the 2400 Hz subcarrier, one value per word (4160 a second), from audio at 20800 Hz.</summary>
        public static float[] Envelope(float[] audio20800)
        {
            var n = audio20800.Length; var i1 = new float[n]; var q1 = new float[n];
            for (var i = 0; i < n; i++)
            {
                var ph = 2 * Math.PI * 2400.0 * i / WorkRate;
                i1[i] = (float)(audio20800[i] * Math.Cos(ph)); q1[i] = (float)(audio20800[i] * Math.Sin(ph));
            }
            var h = Fir(2080.0 / WorkRate, 65);
            var li = Convolve(i1, h); var lq = Convolve(q1, h);
            var words = n / 5; var env = new float[words];
            for (var w = 0; w < words; w++)
            {
                var c = w * 5 + 2;     // centre of the 5 samples that make a word
                env[w] = (float)(2 * Math.Sqrt((double)li[c] * li[c] + (double)lq[c] * lq[c]));
            }
            return env;
        }

        // ---------------------------------------------------------------- sync and lines
        private static readonly float[] SyncA = BuildSync();
        private static float[] BuildSync()
        {
            var s = new float[39];
            for (var c = 0; c < 7; c++) { s[4 + c * 4] = 1; s[5 + c * 4] = 1; }       // 4 low, then seven pulses of two high and two low, then 7 low
            return s;
        }

        private static double[] Correlation(float[] e)
        {
            var n = e.Length - 39; if (n <= 0) return Array.Empty<double>();
            var t = SyncA; double tm = t.Average(), tv = 0; foreach (var v in t) tv += (v - tm) * (v - tm); tv = Math.Sqrt(tv);
            var c = new double[n];
            for (var p = 0; p < n; p++)
            {
                double m = 0; for (var i = 0; i < 39; i++) m += e[p + i]; m /= 39;
                double num = 0, ev = 0;
                for (var i = 0; i < 39; i++) { var d = e[p + i] - m; num += d * (t[i] - tm); ev += d * d; }
                c[p] = ev < 1e-12 ? 0 : num / (Math.Sqrt(ev) * tv);
            }
            return c;
        }

        public static Result Decode(float[] envelope)
        {
            var corr = Correlation(envelope);
            if (corr.Length == 0) return new Result();
            // first confident start
            var scan = Math.Min(corr.Length, (int)(WordRate * 30));
            var start = -1;
            for (var p = 0; p < scan; p++) if (corr[p] > 0.8) { start = p; break; }
            if (start < 0) { var best = 0; for (var p = 1; p < scan; p++) if (corr[p] > corr[best]) best = p; if (corr[best] < 0.5) return new Result(); start = best; }
            // go back to the first line whose sync is still in the data
            while (start - LineWords >= 0) start -= LineWords;
            var lines = new List<float[]>(); double pos = start; var synced = 0; double sumC = 0;
            while (pos + LineWords + 6 < envelope.Length)
            {
                var lo = (int)Math.Round(pos) - 5; var hi = (int)Math.Round(pos) + 5; var bi = -1; var bc = -2.0;
                for (var p = Math.Max(0, lo); p <= Math.Min(hi, corr.Length - 1); p++) if (corr[p] > bc) { bc = corr[p]; bi = p; }
                if (bi >= 0 && bc >= 0.55) { pos = bi; synced++; sumC += bc; }
                var line = new float[LineWords];
                var ip = (int)Math.Round(pos);
                if (ip + LineWords > envelope.Length) break;
                Array.Copy(envelope, ip, line, 0, LineWords); lines.Add(line);
                pos += LineWords;
            }
            if (lines.Count == 0) return new Result();
            // levels: the telemetry wedges when a whole telemetry frame (128 lines) is there, else the percentiles of the picture areas
            return Finish(lines, synced, sumC);
        }

        // Telemetry wedges: 16 wedges of 8 lines. 1-8 are a staircase from 1/8 to full modulation, 9 is zero modulation, 10-15 are temperature
        // references and 16 says which channel this is (the brightness of the wedge with that number).
        private const int TelemA = 995, TelemB = 2035, TelemLen = 45;

        private static float[]? WedgeLevels(List<float[]> lines, int off, out int channel, out int frameStart)
        {
            channel = 0; frameStart = -1;
            if (lines.Count < 128) return null;
            var m = new double[lines.Count];
            for (var y = 0; y < lines.Count; y++) { double a = 0; for (var i = 5; i < TelemLen - 5; i++) a += lines[y][off + i]; m[y] = a / (TelemLen - 10); }
            double bestScore = 0; var best = -1; double[]? bestW = null;
            var target = new double[] { 1, 2, 3, 4, 5, 6, 7, 8, 0 };
            for (var s0 = 0; s0 + 128 <= lines.Count; s0++)
            {
                var w = new double[16];
                for (var k = 0; k < 16; k++) { double a = 0; for (var j = 1; j < 7; j++) a += m[s0 + k * 8 + j]; w[k] = a / 6; }      // skip the edge lines of each wedge
                // correlation of the first nine wedges with the staircase + zero
                double mw = 0, mt = 0; for (var k = 0; k < 9; k++) { mw += w[k]; mt += target[k]; }
                mw /= 9; mt /= 9; double sxy = 0, sxx = 0, syy = 0;
                for (var k = 0; k < 9; k++) { sxy += (w[k] - mw) * (target[k] - mt); sxx += (w[k] - mw) * (w[k] - mw); syy += (target[k] - mt) * (target[k] - mt); }
                var c = sxx > 0 ? sxy / Math.Sqrt(sxx * syy) : 0;
                if (c > bestScore && w[7] - w[8] > 0) { bestScore = c; best = s0; bestW = w; }
            }
            if (best < 0 || bestScore < 0.97 || bestW == null) return null;
            frameStart = best;
            // piecewise-linear table: measured level -> nominal fraction (zero reference first, then the eight steps)
            var meas = new[] { bestW[8], bestW[0], bestW[1], bestW[2], bestW[3], bestW[4], bestW[5], bestW[6], bestW[7] };
            for (var i = 1; i < meas.Length; i++) if (meas[i] <= meas[i - 1]) meas[i] = meas[i - 1] + 1e-6;       // keep it monotone
            var table = new float[meas.Length * 2];
            for (var i = 0; i < meas.Length; i++) { table[i * 2] = (float)meas[i]; table[i * 2 + 1] = i / 8f; }
            // channel: the wedge-16 level expressed in wedge units
            var id16 = Calib(table, (float)bestW[15]) * 8; channel = Math.Clamp((int)Math.Round(id16), 0, 6);
            return table;
        }

        private static float Calib(float[] table, float v)
        {
            var n = table.Length / 2;
            if (v <= table[0]) return 0;
            for (var i = 1; i < n; i++)
                if (v <= table[i * 2]) { var t = (v - table[(i - 1) * 2]) / (table[i * 2] - table[(i - 1) * 2]); return table[(i - 1) * 2 + 1] + t * (table[i * 2 + 1] - table[(i - 1) * 2 + 1]); }
            return Math.Min(1.15f, 1 + (v - table[(n - 1) * 2]) / (table[(n - 1) * 2] - table[(n - 2) * 2]) * (1f / 8));
        }

        private static Result Finish(List<float[]> lines, int synced, double sumC)
        {
            var tA = WedgeLevels(lines, TelemA, out var chA, out _); var tB = WedgeLevels(lines, TelemB, out var chB, out _);
            var calibrated = tA != null && tB != null;
            // linearise with the wedges when we can, then stretch each channel between its own 0.5 % and 99.5 % points
            var lin = new float[lines.Count][];
            for (var y = 0; y < lines.Count; y++)
            {
                lin[y] = new float[LineWords];
                for (var x = 0; x < LineWords; x++) lin[y][x] = calibrated ? Calib(x >= 1040 ? tB! : tA!, lines[y][x]) : lines[y][x];
            }
            var stretch = new (float lo, float hi)[2];
            for (var ch = 0; ch < 2; ch++)
            {
                var off = ch == 0 ? ImageA : ImageB; var vals = new List<float>();
                for (var y = 0; y < lines.Count; y++) for (var i = 0; i < ImageLen; i += 3) vals.Add(lin[y][off + i]);
                vals.Sort(); var lo = vals[(int)(vals.Count * 0.005)]; var hi = vals[(int)(vals.Count * 0.995)]; if (hi - lo < 1e-6) hi = lo + 1;
                stretch[ch] = (lo, hi);
            }
            var raw = new byte[lines.Count * LineWords];
            for (var y = 0; y < lines.Count; y++)
                for (var x = 0; x < LineWords; x++)
                {
                    var (lo, hi) = stretch[x >= 1040 ? 1 : 0];
                    raw[y * LineWords + x] = (byte)Math.Clamp((lin[y][x] - lo) / (hi - lo) * 255, 0, 255);
                }
            return new Result { Lines = lines.Count, Raw = raw, SyncedLines = synced, MeanSyncCorrelation = synced > 0 ? sumC / synced : 0, Calibrated = calibrated, ChannelA = chA, ChannelB = chB };
        }

        /// <summary>Saves apt_full.png (both channels with the sync and telemetry bars), apt_A.png and apt_B.png in the folder.</summary>
        public static string[] SavePictures(Result r, string folder)
        {
            Directory.CreateDirectory(folder);
            var files = new List<string>();
            if (r.Lines < 20) return files.ToArray();
            var full = Path.Combine(folder, "apt_full.png"); PngWriter.Save(full, r.Raw, LineWords, r.Lines); files.Add(full);
            foreach (var (name, off) in new[] { ("A", ImageA), ("B", ImageB) })
            {
                var img = new byte[r.Lines * ImageLen];
                for (var y = 0; y < r.Lines; y++) Buffer.BlockCopy(r.Raw, y * LineWords + off, img, y * ImageLen, ImageLen);
                var path = Path.Combine(folder, "apt_" + name + ".png"); PngWriter.Save(path, img, ImageLen, r.Lines); files.Add(path);
            }
            return files.ToArray();
        }

        public static Result DecodeAudio(float[] audio, double rate) => Decode(Envelope(Resample(audio, rate, WorkRate)));
    }
}
