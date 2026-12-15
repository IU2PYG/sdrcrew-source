using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// ORBCOMM downlink (VHF 137-138 MHz, 4800 baud, +-90 degree differential phase per symbol, 12-byte packets, 24 bytes for ephemeris) decoded natively:
    /// narrow-channel finder, mix + low-pass + decimate, matched RRC filter (roll-off 0.4), continuous symbol clock, differential bit decision, bit-offset search gated by the
    /// Fletcher check (sums modulo 256, a good packet sums to 0x0000), packet table and ephemeris position.
    /// The packet table, the Fletcher check and the ephemeris scaling follow the open ORBCOMM-receiver by Frank Bieberly (MIT licence, Copyright (c) 2021 Frank Bieberly,
    /// see THIRD_PARTY_NOTICES.md); the receiver chain here is written independently.
    /// </summary>
    public static class OrbcommNative
    {
        public sealed record Packet(int Bit, string Type, string Hex);
        public sealed record Result(IReadOnlyList<Packet> Packets, IReadOnlyList<string> Lines, double ChannelHz, int Candidates);

        private static readonly Dictionary<int, string> Types = new()
        {
            [0x65] = "Sync", [0x1A] = "Message", [0x1B] = "Uplink_info", [0x1C] = "Downlink_info", [0x1D] = "Network", [0x1E] = "Fill", [0x1F] = "Ephemeris", [0x22] = "Orbital",
        };
        private static readonly HashSet<int> KnownHeaders = new() { 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x13, 0x18, 0x65, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x22 };

        private static bool FletcherOk(byte[] b, int len)
        {
            int s1 = 0, s2 = 0; for (var i = 0; i < len; i++) { s1 = (s1 + b[i]) & 255; s2 = (s2 + s1) & 255; }
            return s1 == 0 && s2 == 0;
        }

        /// <summary>Strongest narrow channels (8 kHz wide) of the recording, strongest first, away from the receiver DC spike.</summary>
        public static List<double> FindChannels(float[] iq, double fs, int max = 4)
        {
            var n = iq.Length / 2; var N = 1 << 16; var pw = new double[N]; var blocks = 0;
            for (var b0 = 0; b0 + N <= n && blocks < 40; b0 += N)
            {
                var re = new double[N]; var im = new double[N]; for (var i = 0; i < N; i++) { var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N); re[i] = iq[2 * (b0 + i)] * w; im[i] = iq[2 * (b0 + i) + 1] * w; }
                SatIqPostDecoder.Fft(re, im); for (var i = 0; i < N; i++) pw[i] += re[i] * re[i] + im[i] * im[i]; blocks++;
            }
            var res = new List<double>(); if (blocks == 0) return res;
            var bin = fs / N; var w8 = Math.Max(3, (int)(8000 / bin)); var sums = new double[N]; double acc = 0;
            for (var i = 0; i < w8; i++) acc += pw[i];
            for (var i = 0; i < N; i++) { sums[(i + w8 / 2) % N] = acc; acc += pw[(i + w8) % N] - pw[i]; }
            var sorted = sums.OrderBy(v => v).ToArray(); var med = sorted[N / 2] + 1e-30;
            var used = new bool[N];
            for (var k = 0; k < max; k++)
            {
                var bi = -1; double bv = 0;
                for (var i = 0; i < N; i++) { var f = (i < N / 2 ? i : i - N) * bin; if (!used[i] && Math.Abs(f) > 3000 && sums[i] > bv) { bv = sums[i]; bi = i; } }
                if (bi < 0 || bv < med * 4) break;
                res.Add((bi < N / 2 ? bi : bi - N) * bin);
                for (var i = 0; i < N; i++) { var d = Math.Abs(((i - bi + N + N / 2) % N) - N / 2) * bin; if (d < 16000) used[i] = true; }
            }
            return res;
        }

        internal static double[] Rrc(double alpha, double sps, int spanSym)
        {
            var n = (int)(sps * spanSym) | 1; var h = new double[n]; var c = n / 2;
            for (var i = 0; i < n; i++)
            {
                var t = (i - c) / sps; double v;
                if (Math.Abs(t) < 1e-9) v = 1 - alpha + 4 * alpha / Math.PI;
                else if (Math.Abs(Math.Abs(4 * alpha * t) - 1) < 1e-9) v = alpha / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * alpha)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * alpha)));
                else v = (Math.Sin(Math.PI * t * (1 - alpha)) + 4 * alpha * t * Math.Cos(Math.PI * t * (1 + alpha))) / (Math.PI * t * (1 - Math.Pow(4 * alpha * t, 2)));
                h[i] = v;
            }
            var s = Math.Sqrt(h.Sum(x => x * x)); for (var i = 0; i < n; i++) h[i] /= s; return h;
        }

        /// <summary>Mixes the channel at fcHz to 0, low-passes and decimates to about 4 samples per symbol (complex, interleaved) and returns the rate.</summary>
        private static (float[] Iq, double Rate) Channelize(float[] iq, double fs, double fcHz)
        {
            var n = iq.Length / 2; var dec = Math.Max(1, (int)Math.Round(fs / (4800 * 4))); var rate = fs / dec;
            var taps = (int)(dec * 8) | 1; var h = new double[taps]; var cut = 7000.0 / fs; var c = taps / 2;
            for (var i = 0; i < taps; i++) { var t = i - c; var s = t == 0 ? 2 * cut : Math.Sin(2 * Math.PI * cut * t) / (Math.PI * t); h[i] = s * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (taps - 1))); }
            var m = new float[2 * n]; double w = -2 * Math.PI * fcHz / fs, wr = Math.Cos(w), wi = Math.Sin(w), zr = 1, zi = 0;
            for (var i = 0; i < n; i++) { double xr = iq[2 * i], xi = iq[2 * i + 1]; m[2 * i] = (float)(xr * zr - xi * zi); m[2 * i + 1] = (float)(xr * zi + xi * zr); var nr = zr * wr - zi * wi; zi = zr * wi + zi * wr; zr = nr; if ((i & 4095) == 4095) { var mg = Math.Sqrt(zr * zr + zi * zi); zr /= mg; zi /= mg; } }
            var outN = (n - taps) / dec; var o = new float[2 * Math.Max(0, outN)];
            for (var k = 0; k < outN; k++) { double ar = 0, ai = 0; var b = k * dec; for (var j = 0; j < taps; j++) { ar += m[2 * (b + j)] * h[j]; ai += m[2 * (b + j) + 1] * h[j]; } o[2 * k] = (float)ar; o[2 * k + 1] = (float)ai; }
            return (o, rate);
        }

        /// <summary>Hard bits from a channelised stream: RRC, continuous symbol clock, differential phase with the carrier offset removed per block.</summary>
        private static int[] Bits(float[] x, double rate)
        {
            var sps = rate / 4800; var h = Rrc(0.4, sps, 16); var n = x.Length / 2; var c = h.Length / 2;
            var y = new double[2 * Math.Max(0, n - h.Length)];
            for (var k = 0; k < y.Length / 2; k++) { double ar = 0, ai = 0; for (var j = 0; j < h.Length; j++) { ar += x[2 * (k + j)] * h[j]; ai += x[2 * (k + j) + 1] * h[j]; } y[2 * k] = ar; y[2 * k + 1] = ai; }
            var ny = y.Length / 2; const int BlockSym = 128; var blockLen = BlockSym * sps; var nb = (int)(ny / blockLen) - 1; if (nb < 2) return Array.Empty<int>();
            const int Phases = 16; var E = new double[nb, Phases];
            (double, double) At(double p) { var i0 = (int)p; var fr = p - i0; if (i0 + 1 >= ny || i0 < 0) return (0, 0); return (y[2 * i0] * (1 - fr) + y[2 * i0 + 2] * fr, y[2 * i0 + 1] * (1 - fr) + y[2 * i0 + 3] * fr); }
            for (var b = 0; b < nb; b++) for (var q = 0; q < Phases; q++) { double e = 0; for (var k = 0; k < BlockSym; k++) { var (r, i) = At(b * blockLen + q * sps / Phases + k * sps); e += r * r + i * i; } E[b, q] = e; }
            var sym = new List<(double R, double I)>(ny); double next = 0;
            for (var b = 0; b < nb; b++)
            {
                var bq = 0; double be = -1; for (var q = 0; q < Phases; q++) { double e = 0; for (var d = Math.Max(0, b - 2); d <= Math.Min(nb - 1, b + 2); d++) e += E[d, q]; if (e > be) { be = e; bq = q; } }
                var phase = b * blockLen + bq * sps / Phases; var end = (b + 1) * blockLen;
                while (next < end) { var j = Math.Round((next - phase) / sps); var p = phase + j * sps; if (p < 0) p = 0; sym.Add(At(p)); next = p + sps; }
            }
            var ds = new double[sym.Count]; for (var k = 1; k < sym.Count; k++) { var a = sym[k]; var b = sym[k - 1]; ds[k] = Math.Atan2(a.I * b.R - a.R * b.I, a.R * b.R + a.I * b.I); }
            var bits = new int[sym.Count];
            for (var s0 = 0; s0 < sym.Count; s0 += 512)
            {
                var e1 = Math.Min(sym.Count, s0 + 512); double sr = 0, si = 0; for (var k = Math.Max(1, s0); k < e1; k++) { sr += Math.Cos(2 * ds[k]); si += Math.Sin(2 * ds[k]); }
                var off = (Math.Atan2(si, sr) - Math.PI) / 2; if (off < -Math.PI / 2) off += Math.PI;      // carrier offset per symbol, within +-90 degrees
                for (var k = Math.Max(1, s0); k < e1; k++) { var d = ds[k] - off; d -= 2 * Math.PI * Math.Round(d / (2 * Math.PI)); bits[k] = d > 0 ? 1 : 0; }
            }
            return bits;
        }

        private static byte[] HexBytes(string hex) => Convert.FromHexString(hex);

        private static string Describe(string hex)
        {
            var hdr = Convert.ToInt32(hex[..2], 16);
            if (!Types.TryGetValue(hdr, out var type)) return "Non riconosciuto: " + hex;
            var b = HexBytes(hex);
            switch (hdr)
            {
                case 0x65: return $"Sync: codice {hex[..6]} satellite {hex[6..8]}, canale basso {b[5]:X2}, minor frame {b[6] >> 4} (flag {b[6] & 15})";
                case 0x1A: case 0x1D: return $"{type}: pacchetto {hex[3]} di {hex[2]} dati {hex[4..22]}";
                case 0x1B:
                    {
                        // bytes 3..9 in reading order as hex: channels are groups of 3 nibbles counted from the end; frequency 148.0000 + N x 0.0025 MHz
                        var s7 = Convert.ToHexString(b, 3, 7); var chs = new List<string>();
                        for (var e = s7.Length; e - 3 >= 0 && chs.Count < 4; e -= 3) { var n = Convert.ToInt32(s7.Substring(e - 3, 3), 16); if (n != 0) chs.Add($"{148.0 + n * 0.0025:0.0000}"); }
                        return $"Uplink_info: pacchetto {hex[3]} di {hex[2]}, canali di uplink MHz: {(chs.Count > 0 ? string.Join(" ", chs) : "nessuno")}";
                    }
                case 0x1C:
                    {
                        // bytes 2..9 reversed, nibbles: a leading 0 then 5 channels of 3 nibbles; frequency 137.0000 + N x 0.0025 MHz (N 80..320)
                        var r = b.Skip(2).Take(8).Reverse().ToArray(); var nib = Convert.ToHexString(r); var chs = new List<string>();
                        for (var k = 0; k < 5; k++) { var n = Convert.ToInt32(nib.Substring(1 + 3 * k, 3), 16); if (n >= 80 && n <= 320) chs.Add($"{137.0 + n * 0.0025:0.0000}"); }
                        return $"Downlink_info: pacchetto {hex[3]} di {hex[2]}, canali di downlink MHz: {(chs.Count > 0 ? string.Join(" ", chs) : "nessuno")}";
                    }
                case 0x1E: return $"Fill: {hex[2..22]}";
                case 0x1F: return $"Ephemeris: satellite {hex[2..4]} dati {hex[4..]}" + Ephemeris(hex);
                case 0x22:
                    {
                        var ma = (b[3] | (b[4] << 8) | (b[5] << 16)) / (double)((1 << 24) - 1) * 360;
                        var mm = (b[6] | ((uint)b[7] << 8) | ((uint)b[8] << 16) | ((uint)b[9] << 24)) / (double)uint.MaxValue * 15.00000106;
                        return $"Elementi orbitali: satellite {b[1]:X2}, anomalia media {ma:0.0000} gradi, moto medio {mm:0.000000} giri/giorno";
                    }
                default: return $"{type}: {hex}";
            }
        }

        private static string Ephemeris(string hex)
        {
            if (hex.Length < 48) return "";
            var p = new System.Text.StringBuilder(); for (var xx = 42; xx > 2; xx -= 2) p.Append(hex, xx, 2); var payload = p.ToString();
            var week = Convert.ToInt32(payload[..4], 16); var tow = Convert.ToInt32(payload.Substring(4, 6), 16);
            var time = new DateTime(1980, 1, 6, 0, 0, 0, DateTimeKind.Utc).AddDays(week * 7.0).AddSeconds(tow);
            static string Rev(string s) { var a = s.ToCharArray(); Array.Reverse(a); return new string(a); }
            double Pos(string field)
            {
                var f = Rev(field); var t = Convert.ToInt32(Rev(f[..2]), 16) + 256.0 * Convert.ToInt32(Rev(f.Substring(2, 2)), 16) + 65536.0 * Convert.ToInt32(f[4..], 16);
                const double Max = 8378155.0; return 2 * t * Max / 1048576.0 - Max;
            }
            double x = Pos(payload.Substring(35, 5)), y = Pos(payload.Substring(30, 5)), z = Pos(payload.Substring(25, 5));
            const double a0 = 6378137.0, f0 = 1 / 298.257223563; var b0 = a0 * (1 - f0); var e2 = 1 - b0 * b0 / (a0 * a0); var eps = e2 / (1 - e2);
            var pp = Math.Sqrt(x * x + y * y); var q = Math.Atan2(z * a0, pp * b0);
            var phi = Math.Atan2(z + eps * b0 * Math.Pow(Math.Sin(q), 3), pp - e2 * a0 * Math.Pow(Math.Cos(q), 3)); var lam = Math.Atan2(y, x);
            var h = pp / Math.Cos(phi) - a0 / Math.Sqrt(1 - e2 * Math.Pow(Math.Sin(phi), 2));
            double Vel(string field) { var f = Rev(field); var t = Convert.ToInt32(Rev(f[..2]), 16) + 256.0 * Convert.ToInt32(Rev(f.Substring(2, 2)), 16) + 65536.0 * Convert.ToInt32(f[4..], 16); return 2 * t * 7700.0 / 1048576.0 - 7700.0; }
            double vx = Vel(payload.Substring(20, 5)), vy = Vel(payload.Substring(15, 5)), vz = Vel(payload.Substring(10, 5)); var speed = Math.Sqrt(vx * vx + vy * vy + vz * vz);
            return $" | ora satellite {time:yyyy-MM-dd HH:mm:ss} Z, velocita {speed:0} m/s, lat {phi * 180 / Math.PI:0.0000} lon {lam * 180 / Math.PI:0.0000} quota {h / 1000:0.0} km";
        }

        /// <summary>Decodes a complex recording piece (interleaved I,Q, any rate that covers the channel) and returns the packets with a good checksum.</summary>
        public static Result DecodeIq(float[] iq, double fs)
        {
            var best = new List<Packet>(); var bestHz = 0.0; var cand = 0;
            foreach (var fc in FindChannels(iq, fs))
            {
                var (ch, rate) = Channelize(iq, fs, fc); var bits = Bits(ch, rate); var found = new List<(int Pos, string Hex, int Len)>();
                for (var pol = 0; pol < 2; pol++) for (var msb = 0; msb < 2; msb++)
                    {
                        var list = new List<(int, string, int)>();
                        for (var i = 0; i + 96 <= bits.Length; i++)
                        {
                            var by = new byte[24]; var maxB = Math.Min(24, (bits.Length - i) / 8);
                            for (var k = 0; k < maxB; k++) { var v = 0; for (var q = 0; q < 8; q++) { var bit = bits[i + 8 * k + q] ^ pol; if (msb == 1) v = (v << 1) | bit; else v |= bit << q; } by[k] = (byte)v; }
                            if (!KnownHeaders.Contains(by[0])) continue;
                            var len = by[0] == 0x1F && maxB >= 24 ? 24 : 12;
                            if (FletcherOk(by, len)) list.Add((i, Convert.ToHexString(by, 0, len), len));
                        }
                        // keep the bit alignment (modulo 96) that collects most packets
                        if (list.Count == 0) continue; var grp = list.GroupBy(t => t.Item1 % 96).OrderByDescending(g => g.Count()).First();
                        if (grp.Count() > found.Count) found = grp.Select(t => (t.Item1, t.Item2, t.Item3)).ToList();
                    }
                cand += found.Count;
                if (found.Count > best.Count) { best = found.Select(t => new Packet(t.Pos, Types.TryGetValue(Convert.ToInt32(t.Hex[..2], 16), out var ty) ? ty : "?", t.Hex)).ToList(); bestHz = fc; }
            }
            var lines = best.Select(p => Describe(p.Hex)).ToList();
            return new Result(best, lines, bestHz, cand);
        }

        /// <summary>Decodes a cu8 recording in pieces; writes orbcomm.txt.</summary>
        public static (int Packets, IReadOnlyList<string> Lines) DecodeCu8(string path, double fs, string outDir, Action<string>? progress = null)
        {
            using var f = File.OpenRead(path); var seg = 1 << 21; var raw = new byte[seg * 2]; var all = new List<string>(); var np = 0;
            while (true)
            {
                var n = f.Read(raw, 0, raw.Length) / 2; if (n < fs * 0.5) break;
                var iq = new float[2 * n]; for (var k = 0; k < 2 * n; k++) iq[k] = (raw[k] - 127.5f) / 127.5f;
                var r = DecodeIq(iq, fs); np += r.Packets.Count; if (r.Packets.Count > 0) { all.Add($"--- canale {r.ChannelHz / 1000:0.0} kHz dal centro, {r.Packets.Count} pacchetti"); all.AddRange(r.Lines); }
                progress?.Invoke($"ORBCOMM {100.0 * f.Position / Math.Max(1, f.Length):0}%, {np} pacchetti");
            }
            if (np > 0) { Directory.CreateDirectory(outDir); File.WriteAllLines(Path.Combine(outDir, "orbcomm.txt"), all); }
            return (np, all);
        }
    }
}
