using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Inmarsat Aero P channel at 600 and 1200 bit/s: MSK-like (CPFSK with modulation index 0.5, tones at +-bitrate/4 around the carrier), so the bits are the sign of the
    /// phase change over one bit period (frequency discriminator, the bit timing picked per block of 64 bits). Per cycle of 1200 bits: unique word 0xE15AE893 (either
    /// polarity), a 16-bit header, 1152 coded bits in blocks of 64 rows x 6 columns (600) or x 9 columns (1200) with the row order 27 i mod 64, convolutional code rate 1/2
    /// K = 7 (polynomials 109 and 79), the 15-bit scrambler and 576 information bits = 6 signal units of 12 bytes with CRC-16 (the same units as the 10.5k channel).
    /// The protocol constants are those of the open decoder JAERO (MIT licence, Copyright (c) 2015-2019 Jonathan Olds); the receiver here is written independently and
    /// was verified on JAERO's public 600 bit/s sample (real ACARS from a Cathay Pacific aircraft).
    /// </summary>
    public static class AeroPMsk
    {
        public sealed record Result(IReadOnlyList<AeroP.Frame> Frames, IReadOnlyList<AeroMessages.Message> Messages, int Candidates);
        private const double Fs48 = 48000;

        private static byte[]? _scr;
        private static byte[] Scrambler()
        {
            if (_scr != null) return _scr;
            var o = new byte[600]; var st = new[] { 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 1, 0, 0, 1 };
            for (var i = 0; i < o.Length; i++) { var fb = st[0] ^ st[14]; o[i] = (byte)fb; for (var k = 14; k > 0; k--) st[k] = st[k - 1]; st[0] = fb; }
            return _scr = o;
        }

        private static int Crc16(byte[] d, int off, int len)
        {
            var c = 0xFFFF;
            for (var i = 0; i < len; i++) { c ^= d[off + i]; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1; }
            return c ^ 0xFFFF;
        }

        /// <summary>Decodes complex baseband (interleaved I,Q) at 48 kHz with the carrier within a few tens of Hz of 0 and the signal already band-limited.</summary>
        public static Result DecodeBaseband(float[] iq, double bitrate)
        {
            var n = iq.Length / 2; var L = (int)Math.Round(Fs48 / bitrate); var frames = new List<AeroP.Frame>(); var cols = bitrate < 900 ? 6 : 9;
            if (n < L * 1400) return new Result(frames, new List<AeroMessages.Message>(), 0);
            var ph = new double[n]; var prev = Math.Atan2(iq[1], iq[0]);
            for (var i = 1; i < n; i++) { var a = Math.Atan2(iq[2 * i + 1], iq[2 * i]); var d = a - prev; d -= 2 * Math.PI * Math.Round(d / (2 * Math.PI)); ph[i] = ph[i - 1] + d; prev = a; }
            var m = n - L; var soft = new List<float>(m / L + 64); const int Block = 64;
            for (var b0 = 0; b0 + Block * L + L < m; b0 += Block * L)
            {
                var bestO = 0; double bestE = -1;
                for (var o = 0; o < L; o++) { double e = 0; for (var k = 0; k < Block; k++) e += Math.Abs(ph[b0 + o + k * L + L] - ph[b0 + o + k * L]); if (e > bestE) { bestE = e; bestO = o; } }
                double mean = 0; for (var k = 0; k < Block; k++) mean += ph[b0 + bestO + k * L + L] - ph[b0 + bestO + k * L]; mean /= Block;
                for (var k = 0; k < Block; k++) soft.Add((float)((ph[b0 + bestO + k * L + L] - ph[b0 + bestO + k * L] - mean) / (Math.PI / 2)));
            }
            var s = soft.ToArray(); var cand = 0; var last = -100000;
            for (var p = 0; p + 32 + 1168 < s.Length; p++)
            {
                if (p - last < 1100) continue;
                double c = 0; for (var k = 0; k < 32; k++) c += (((AeroP.UniqueWord >> (31 - k)) & 1) != 0 ? 1 : -1) * Math.Sign(s[p + k]);
                if (Math.Abs(c) < 22) continue;
                cand++; var sg = c > 0 ? 1f : -1f;
                var header = 0; for (var k = 0; k < 16; k++) header = (header << 1) | (s[p + 32 + k] * sg > 0 ? 1 : 0);
                var d = new float[1152]; var blocks = 1152 / (64 * cols);
                for (var b = 0; b < blocks; b++) for (var j = 0; j < cols; j++) for (var i = 0; i < 64; i++)
                    d[b * 64 * cols + j * 64 + i] = s[p + 32 + 16 + b * 64 * cols + (27 * i % 64) * cols + j] * sg;
                var v = new float[1152]; for (var k = 0; k + 1 < 1152; k += 2) { v[k] = d[k]; v[k + 1] = -d[k + 1]; }
                var bits = Ccsds.Conv.Decode(v); var scr = Scrambler();
                var nb = Math.Min(bits.Length, 576); var by = new byte[nb / 8];
                for (var k = 0; k < by.Length; k++) { var x = 0; for (var q = 0; q < 8; q++) x |= (bits[k * 8 + q] ^ scr[k * 8 + q]) << q; by[k] = (byte)x; }
                var units = new List<byte[]>();
                for (var o = 0; o + 12 <= by.Length; o += 12) if (Crc16(by, o, 10) == (by[o + 10] | (by[o + 11] << 8))) units.Add(by.AsSpan(o, 12).ToArray());
                if (units.Count > 0) { frames.Add(new AeroP.Frame(p, header, units.Count, units)); last = p; }
            }
            var msgs = new List<AeroMessages.Message>(); var am = new AeroMessages { OnMessage = msgs.Add };
            foreach (var f in frames) foreach (var u in f.Units) am.Feed(u);
            return new Result(frames, msgs, cand);
        }

        /// <summary>Finds the strongest narrow signal in an I/Q piece, filters it, shifts it to 0 Hz and resamples to 48 kHz, then decodes.</summary>
        public static Result DecodeIq(float[] iq, double fs, double bitrate) => DecodeBaseband(Shift48(iq, fs, bitrate, 0.75), bitrate);

        /// <summary>Strongest narrow signal of an I/Q piece, filtered to +-halfFactor x bitrate, moved to 0 Hz and resampled to 48 kHz.</summary>
        public static float[] Shift48(float[] iq, double fs, double bitrate, double halfFactor)
        {
            var n = iq.Length / 2; var N = 1; while (N < n) N <<= 1;
            var re = new double[N]; var im = new double[N]; for (var i = 0; i < n; i++) { re[i] = iq[2 * i]; im[i] = iq[2 * i + 1]; }
            SatIqPostDecoder.Fft(re, im);
            var binHz = fs / N; var w = Math.Max(3, (int)(bitrate * 1.1 / binHz)); var pw = new double[N]; for (var i = 0; i < N; i++) pw[i] = re[i] * re[i] + im[i] * im[i];
            // sliding sum of power over the signal width; skip the DC spike of the receiver
            double acc = 0; for (var i = 0; i < w; i++) acc += pw[i]; double best = 0; var bi = 0;
            for (var i = 0; i < N; i++)
            {
                var c = i + w / 2; var f = (c < N / 2 ? c : c - N) * binHz;
                if (Math.Abs(f) > 400 && acc > best) { best = acc; bi = c; }
                acc += pw[(i + w) % N] - pw[i];
            }
            var fc = (bi % N < N / 2 ? bi % N : bi % N - N) * binHz; var half = bitrate * halfFactor;
            for (var i = 0; i < N; i++)
            {
                var f = (i < N / 2 ? i : i - N) * binHz; if (Math.Abs(f - fc) > half) { re[i] = 0; im[i] = 0; }
            }
            for (var i = 0; i < N; i++) im[i] = -im[i]; SatIqPostDecoder.Fft(re, im);                    // inverse through conjugation
            var outN = (int)(n / fs * Fs48); var o48 = new float[2 * outN];
            for (var m = 0; m < outN; m++)
            {
                var t = m * fs / Fs48; var i0 = (int)t; var fr = t - i0; if (i0 + 1 >= n) break;
                double ar = re[i0] * (1 - fr) + re[i0 + 1] * fr, ai = -(im[i0] * (1 - fr) + im[i0 + 1] * fr);
                ar /= N; ai /= N; var ang = -2 * Math.PI * fc * (m / Fs48); var cs = Math.Cos(ang); var sn = Math.Sin(ang);
                o48[2 * m] = (float)(ar * cs - ai * sn); o48[2 * m + 1] = (float)(ar * sn + ai * cs);
            }
            return o48;
        }

        /// <summary>Decodes a cu8 recording in pieces (messages cut at a piece boundary are lost) for both rates; the rate that yields more frames is kept; writes aero.txt.</summary>
        public static (int Frames, IReadOnlyList<AeroMessages.Message> Messages) DecodeCu8(string path, double fs, string outDir, Action<string>? progress = null)
        {
            using var f = File.OpenRead(path); var seg = (int)Math.Min(20 * fs, 1 << 22); var raw = new byte[seg * 2];
            var burstUnits = 0; var burstMsgs = new List<AeroMessages.Message>(); var fr = new[] { 0, 0 }; var ms = new[] { new List<AeroMessages.Message>(), new List<AeroMessages.Message>() }; var rates = new[] { 600.0, 1200.0 };
            while (true)
            {
                var n = f.Read(raw, 0, raw.Length) / 2; if (n < fs * 3) break;
                var iq = new float[2 * n]; for (var k = 0; k < 2 * n; k++) iq[k] = (raw[k] - 127.5f) / 127.5f;
                for (var r = 0; r < 2; r++) { var res = DecodeIq(iq, fs, rates[r]); fr[r] += res.Frames.Count; ms[r].AddRange(res.Messages); }
                foreach (var brate in rates.Reverse()) { var bu = AeroRtBurst.DecodeBaseband(Shift48(iq, fs, brate, 1.0), brate, 0, 150, 5); burstUnits += bu.Units + bu.RPackets; burstMsgs.AddRange(bu.Messages); }
                progress?.Invoke($"Aero 600/1200 {100.0 * f.Position / Math.Max(1, f.Length):0}%, {fr[0]}/{fr[1]} trame");
            }
            var w = fr[1] > fr[0] ? 1 : 0;
            if (fr[w] == 0 && burstUnits > 0)
            {
                Directory.CreateDirectory(outDir); var bl = new List<string> { $"Inmarsat Aero R/T burst 600/1200 bit/s: {burstUnits} unita, {burstMsgs.Count} messaggi", "" };
                foreach (var m in burstMsgs) bl.Add($"AES {m.Aes} GES {m.Ges} {m.Registration} mod {m.Mode} etichetta {m.Label} blocco {m.BlockId}{(m.Acars ? "" : " [non ACARS]")}: " + (m.Acars ? m.Text.Replace("\r", " ").Replace("\n", " ") : m.Hex));
                File.WriteAllLines(Path.Combine(outDir, "aero.txt"), bl);
                return (burstUnits, burstMsgs);
            }
            if (fr[w] > 0)
            {
                Directory.CreateDirectory(outDir); var lines = new List<string> { $"Inmarsat Aero {rates[w]:0} bit/s: {fr[w]} trame, {ms[w].Count} messaggi", "" };
                foreach (var m in ms[w]) lines.Add($"AES {m.Aes} GES {m.Ges} {m.Registration} mod {m.Mode} etichetta {m.Label} blocco {m.BlockId}{(m.Acars ? "" : " [non ACARS]")}: " + (m.Acars ? m.Text.Replace("\r", " ").Replace("\n", " ") : m.Hex));
                File.WriteAllLines(Path.Combine(outDir, "aero.txt"), lines);
            }
            return (fr[w], ms[w]);
        }
    }
}
