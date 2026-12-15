using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Iridium L-band downlink (1616-1626.5 MHz, 25 000 symbol/s DQPSK bursts, RRC roll-off 0.4) decoded natively: time-frequency burst finder over the whole captured band,
    /// per-burst channelising, squared-FFT carrier estimate, coherent unique-word fit (DL and UL words), decision-directed QPSK slicing, differential decode, then the layer-2
    /// frames: access code, BCH(31,21) blocks with the 2- and 3-way symbol-pair interleaver, FILL removal, ring alert (satellite, beam, position, pages) and broadcast (IBC)
    /// descriptor/time. The frame layer (polynomials, interleaver, field layouts) is ported from the BSD-2 iridium-toolkit via the MIT/Apache crate xng (see THIRD_PARTY_NOTICES.md);
    /// the burst finder and demodulator are written independently. Physical-layer constants (unique words, differential map) are facts also used by the GPL projects gr-iridium and
    /// iridium-sniffer, no code from them was read here.
    /// </summary>
    public static class IridiumNative
    {
        public sealed record Burst(double FreqHz, double TimeS, double CfoHz, byte[] Bits, bool Uplink);
        public sealed record Result(IReadOnlyList<Burst> Bursts, IReadOnlyList<string> Lines, int Detected);

        private const double Sym = 25000, Sps = 10, ChRate = 250000;
        private static readonly byte[] UwDl = { 0, 2, 2, 2, 2, 0, 0, 0, 2, 0, 0, 2 }, UwUl = { 2, 2, 0, 0, 0, 2, 0, 0, 2, 0, 2, 2 };
        private static readonly byte[] DqpskMap = { 0, 2, 3, 1 };
        private static readonly byte[] AccessDl = { 0, 0, 1, 1, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 1, 1, 1, 1, 0, 0, 1, 1 };
        private static readonly byte[] AccessUl = { 1, 1, 0, 0, 1, 1, 0, 0, 0, 0, 1, 1, 1, 1, 0, 0, 1, 1, 1, 1, 1, 1, 0, 0 };
        private static readonly byte[] HeaderMessaging = { 0, 0, 1, 1, 0, 0, 1, 1, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 1, 1, 1, 1, 0, 0, 1, 1 };
        private const uint RaPoly = 1207, HdrPoly = 29, FillA = 0b1010_0010_0111_0011_1011_1111_0110_1101, FillB = 0b0101_0100_0100_0101_1100_0010_1110_0110;

        // ---------------- layer 2 ----------------
        public static uint NDivide(uint poly, byte[] bits, int off, int len)
        {
            ulong num = 0; for (var i = 0; i < len; i++) num = (num << 1) | bits[off + i];
            var pbits = 32 - System.Numerics.BitOperations.LeadingZeroCount(poly); if (len < pbits) return (uint)num;
            var shift = len - pbits;
            while (true) { if (((num >> (shift + pbits - 1)) & 1) == 1) num ^= (ulong)poly << shift; if (shift == 0) break; shift--; }
            return (uint)num;
        }
        internal static int BchRepair(uint poly, byte[] b)
        {
            if (NDivide(poly, b, 0, b.Length) == 0) return 0;
            for (var i = 0; i < b.Length; i++)
            {
                b[i] ^= 1; if (NDivide(poly, b, 0, b.Length) == 0) return 1;
                for (var j = i + 1; j < b.Length; j++) { b[j] ^= 1; if (NDivide(poly, b, 0, b.Length) == 0) return 2; b[j] ^= 1; }
                b[i] ^= 1;
            }
            return -1;
        }
        private static (byte[] Odd, byte[] Even) De2(byte[] g, int off)
        {
            var n = 32; var sy = new byte[n][]; for (var i = 0; i < n; i++) sy[i] = new[] { g[off + 2 * i + 1], g[off + 2 * i] };
            var even = new List<byte>(); var odd = new List<byte>();
            for (var x = n - 2; x >= 0; x -= 2) even.AddRange(sy[x]); for (var x = n - 1; x >= 0; x -= 2) odd.AddRange(sy[x]);
            return (odd.ToArray(), even.ToArray());
        }
        private static byte[][] De3(byte[] g)
        {
            var n = 48; var sy = new byte[n][]; for (var i = 0; i < n; i++) sy[i] = new[] { g[2 * i + 1], g[2 * i] };
            var r = new byte[3][]; for (var k = 0; k < 3; k++) { var l = new List<byte>(); for (var x = n - 1 - k; x >= 0; x -= 3) l.AddRange(sy[x]); r[k] = l.ToArray(); }
            return r;
        }
        private static uint ToU32(byte[] b) { uint v = 0; foreach (var x in b) v = (v << 1) | x; return v; }
        private static (List<byte> Data, int Fixed) Ecc(List<byte[]> blocks, uint poly)
        {
            var data = new List<byte>(); var fixedN = 0;
            foreach (var block in blocks)
            {
                if (block.Length != 32) break; var b31 = block.AsSpan(0, 31).ToArray(); var e = BchRepair(poly, b31); if (e < 0) break;
                var ones = b31.Sum(v => (int)v) + block[31]; if (ones % 2 == 1 && e >= 2) break;
                if (e > 0) fixedN++; data.AddRange(b31.AsSpan(0, 21).ToArray());
            }
            return (data, fixedN);
        }
        private static void StripFill(List<byte[]> blocks)
        {
            while (blocks.Count >= 2)
            {
                var a = ToU32(blocks[^2]); var b = ToU32(blocks[^1]);
                if (BitOperations.PopCount(a ^ FillA) <= 2 && BitOperations.PopCount(b ^ FillB) <= 2) { blocks.RemoveAt(blocks.Count - 1); blocks.RemoveAt(blocks.Count - 1); } else break;
            }
        }
        private static uint Field(IList<byte> b, int from, int to) { uint v = 0; for (var i = from; i < to; i++) v = (v << 1) | b[i]; return v; }
        private static int PosComp(IList<byte> b, int s) => (int)Field(b, s + 1, s + 12) - b[s] * (1 << 11);

        private static string DescribeRa(List<byte> d, int fixedN)
        {
            if (d.Count < 63) return "";
            var sat = Field(d, 0, 7); var beam = Field(d, 7, 13); int x = PosComp(d, 13), y = PosComp(d, 25), z = PosComp(d, 37);
            if (sat == 0 && x == 0 && y == 0 && z == 0) return "";
            double lat = Math.Atan2(z, Math.Sqrt((double)x * x + (double)y * y)) * 180 / Math.PI, lon = Math.Atan2(y, x) * 180 / Math.PI;
            var alt = Math.Sqrt((double)x * x + (double)y * y + (double)z * z) * 4 - 6378 + 23;
            var pages = new List<string>(); var complete = false;
            for (var o = 63; o + 42 <= d.Count; o += 42)
            {
                var page = d.GetRange(o, 42); if (page.All(v => v == 1)) { complete = true; break; }
                pages.Add($"{Field(page, 0, 32):x8}");
            }
            return $"Ring alert: satellite {sat} fascio {beam}, posizione lat {lat:0.0} lon {lon:0.0} quota {alt:0} km, intervallo {Field(d, 49, 56)}, pagine {pages.Count}{(pages.Count > 0 ? " (" + string.Join(" ", pages.Take(6)) + ")" : "")}{(complete ? "" : " [incompleto]")}, blocchi corretti {fixedN}";
        }

        private static readonly (double Base, int Leaps)[] Eras = { (1399818235.0, 2), (1739491200.0, 0), (1768414080.0, 0) };
        private static string IriTime(uint counter, double nowUnix)
        {
            var e = Eras[0]; foreach (var c in Eras) if (c.Base <= nowUnix) e = c;
            var ux = counter * 0.09 + e.Base; if (e.Leaps >= 1 && ux > 1435708799.0) ux -= 1; if (e.Leaps >= 2 && ux > 1483228799.0) ux -= 1;
            return DateTimeOffset.FromUnixTimeSeconds((long)ux).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss") + " Z";
        }
        private static string DescribeBc(uint type, List<byte> d, int fixedN, double nowUnix)
        {
            var blocks = new List<List<byte>>(); for (var o = 0; o + 42 <= d.Count && blocks.Count < 4; o += 42) blocks.Add(d.GetRange(o, 42));
            var parts = new List<string> { $"Broadcast tipo {type}" }; var next = 0;
            if (type == 0 && next < blocks.Count)
            {
                var b = blocks[next++]; parts.Add($"satellite {Field(b, 0, 7)} fascio {Field(b, 7, 13)} slot {b[14]} sottobanda acq {Field(b, 32, 37)} canali {Field(b, 37, 40)}");
            }
            if (type == 0 && next < blocks.Count)
            {
                var b = blocks[next++]; var t = Field(b, 0, 6);
                if (t == 1) parts.Add("ora rete " + IriTime(Field(b, 10, 42), nowUnix)); else if (t == 0) parts.Add($"potenza max uplink {Field(b, 36, 42)}"); else if (t == 2) parts.Add("scadenza TMSI " + IriTime(Field(b, 10, 42), nowUnix)); else parts.Add($"info tipo {t}");
            }
            for (; next < blocks.Count; next++) parts.Add("assegnazione " + string.Concat(blocks[next].Select(v => (char)('0' + v))));
            parts.Add($"blocchi corretti {fixedN}");
            return string.Join(", ", parts);
        }

        /// <summary>Layer 2 of one burst; bits start at the access code (symbol pair order as produced by the demodulator).</summary>
        public static string DecodeBits(byte[] bits, double nowUnix)
        {
            if (bits.Length < 24 + 32) return "";
            var errDl = 0; var errUl = 0; for (var i = 0; i < 24; i++) { if (bits[i] != AccessDl[i]) errDl++; if (bits[i] != AccessUl[i]) errUl++; }
            var data = bits.AsSpan(24).ToArray(); var n = data.Length;
            if (n >= 32 && data.AsSpan(0, 32).SequenceEqual(HeaderMessaging)) return "Messaggistica (intestazione IMS)";
            if (n >= 96) { var diff = (data[0] == 0 ? 1 : 0) + (data[1] == 0 ? 1 : 0) + data.Skip(2).Take(94).Sum(v => (int)v); if (diff <= 3) return "Tempo/posizione (ITL, intestazione di sincronismo)"; }
            if (n > 6 + 64 && NDivide(HdrPoly, data, 0, 6) == 0)
            {
                var (b1, b2) = De2(data, 6);
                if (NDivide(RaPoly, b1, 0, 31) == 0 && NDivide(RaPoly, b2, 0, 31) == 0)
                {
                    var blocks = new List<byte[]>(); for (var o = 6; o + 64 <= n; o += 64) { var (od, ev) = De2(data, o); blocks.Add(od); blocks.Add(ev); }
                    var (payload, fx) = Ecc(blocks, RaPoly); if (payload.Count == 0) return "";
                    return DescribeBc(Field(data, 0, 3), payload, fx, nowUnix);
                }
            }
            if (n >= 96)
            {
                var t = De3(data); var zeros = 0; var tot = 0; var ok = true;
                foreach (var b in t) { var b31 = b.AsSpan(0, 31).ToArray(); if (NDivide(RaPoly, b31, 0, 31) == 0) zeros++; var e = BchRepair(RaPoly, b31); if (e < 0) ok = false; else tot += e; }
                if (ok && zeros >= 1 && tot <= 3)
                {
                    var blocks = new List<byte[]> { t[0], t[1], t[2] }; for (var o = 96; o + 64 <= n; o += 64) { var (od, ev) = De2(data, o); blocks.Add(od); blocks.Add(ev); }
                    StripFill(blocks); var (payload, fx) = Ecc(blocks, RaPoly); return DescribeRa(payload, fx);
                }
            }
            return $"Trama duplex/altro tipo ({n} bit, accesso {(errUl < errDl ? "uplink" : "downlink")})";
        }

        // ---------------- physical layer ----------------
        private static (float[] Iq, int Rate) ChannelizeRaw(float[] iq, double fs, double fcHz, int from, int to)
        {
            var ratio = fs / ChRate; var taps = ((int)Math.Round(ratio * 8)) | 1; var cut = 22000.0 / fs; var c = taps / 2; var h = new double[taps];
            for (var i = 0; i < taps; i++) { var t = i - c; var s = t == 0 ? 2 * cut : Math.Sin(2 * Math.PI * cut * t) / (Math.PI * t); h[i] = s * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (taps - 1))); }
            from = Math.Max(0, from); to = Math.Min(iq.Length / 2, to); var n = to - from; if (n < taps * 2) return (Array.Empty<float>(), 250000);
            var m = new float[2 * n]; double w = -2 * Math.PI * fcHz / fs, wr = Math.Cos(w), wi = Math.Sin(w); double zr = Math.Cos(w * from), zi = Math.Sin(w * from);
            for (var i = 0; i < n; i++) { double xr = iq[2 * (from + i)], xi = iq[2 * (from + i) + 1]; m[2 * i] = (float)(xr * zr - xi * zi); m[2 * i + 1] = (float)(xr * zi + xi * zr); var nr = zr * wr - zi * wi; zi = zr * wi + zi * wr; zr = nr; if ((i & 4095) == 4095) { var mg = Math.Sqrt(zr * zr + zi * zi); zr /= mg; zi /= mg; } }
            var outN = (int)((n - taps) / ratio); var o = new float[2 * outN];
            for (var k = 0; k < outN; k++) { var b = (int)Math.Round(k * ratio); double ar = 0, ai = 0; for (var j = 0; j < taps; j++) { ar += m[2 * (b + j)] * h[j]; ai += m[2 * (b + j) + 1] * h[j]; } o[2 * k] = (float)ar; o[2 * k + 1] = (float)ai; }
            // matched RRC filter (10 samples per symbol)
            var r = OrbcommNative.Rrc(0.4, Sps, 8); var y = new float[2 * Math.Max(0, outN - r.Length)];
            for (var k = 0; k < y.Length / 2; k++) { double ar = 0, ai = 0; for (var j = 0; j < r.Length; j++) { ar += o[2 * (k + j)] * r[j]; ai += o[2 * (k + j) + 1] * r[j]; } y[2 * k] = (float)ar; y[2 * k + 1] = (float)ai; }
            return (y, 250000);
        }

        private sealed class Ch
        {
            public float[] X = Array.Empty<float>(); public int N;
            public Complex At(double p) { var i = (int)Math.Floor(p); if (i < 0 || i + 1 >= N) return Complex.Zero; var f = p - i; return new Complex(X[2 * i] * (1 - f) + X[2 * i + 2] * f, X[2 * i + 1] * (1 - f) + X[2 * i + 3] * f); }
            public bool Has(double p) => p >= 0 && (int)p + 1 < N;
        }

        /// <summary>Squared-signal FFT carrier estimate over the preamble + unique word starting at pos; Hz.</summary>
        private static double? CfoSq(Ch c, double pos)
        {
            var n = 256; var m = n * 16; var rel = (int)pos; if (rel < 0 || rel + n >= c.N) return null;
            var re = new double[m]; var im = new double[m];
            for (var k = 0; k < n; k++) { var s = new Complex(c.X[2 * (rel + k)], c.X[2 * (rel + k) + 1]); var w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * k / (n - 1)) + 0.08 * Math.Cos(4 * Math.PI * k / (n - 1)); var q = s * s * w; re[k] = q.Real; im[k] = q.Imaginary; }
            SatIqPostDecoder.Fft(re, im);
            var peak = 0; double bv = -1; for (var i = 0; i < m; i++) { var v = re[i] * re[i] + im[i] * im[i]; if (v > bv) { bv = v; peak = i; } }
            double P(int i) { i = (i + m) % m; return re[i] * re[i] + im[i] * im[i]; }
            double a = P(peak - 1), b = P(peak), cc = P(peak + 1), d = a - 2 * b + cc; var frac = Math.Abs(d) > 1e-20 ? Math.Clamp(0.5 * (a - cc) / d, -1, 1) : 0;
            var idx = peak + frac; if (idx >= m / 2.0) idx -= m;
            return idx / m / 2.0 * (Sym * Sps);
        }

        private static (double Corr, double Pos, double Theta, double Phase)? UwFit(Ch c, double pos, byte[] uw, double theta0)
        {
            (double, double, double, double)? best = null;
            for (var t = -Sps; t <= Sps; t += 0.25)
            {
                var cand = pos + t; if (cand < 0) continue;
                Complex dsum = Complex.Zero; Complex prev; if (!c.Has(cand)) break; prev = c.At(cand) * Complex.FromPolarCoordinates(1, -(uw[0] * Math.PI / 2)); var ok = true;
                for (var k = 1; k < 12; k++) { var p = cand + k * Sps; if (!c.Has(p)) { ok = false; break; } var cur = c.At(p) * Complex.FromPolarCoordinates(1, -(uw[k] * Math.PI / 2) - theta0 * k); dsum += cur * Complex.Conjugate(prev); prev = cur; }
                if (!ok) continue;
                var db = Math.Clamp(dsum.Phase, -0.5, 0.5); Complex acc = Complex.Zero; double mag = 0;
                for (var k = 0; k < 12; k++) { var s = c.At(cand + k * Sps); acc += s * Complex.FromPolarCoordinates(1, -(uw[k] * Math.PI / 2) - (theta0 + db) * k); mag += s.Magnitude; }
                if (mag < 1e-12) continue; var corr = acc.Magnitude / mag;
                if (best == null || corr > best.Value.Item1) best = (corr, cand, theta0 + db, acc.Phase);
            }
            return best;
        }

        private static List<(byte[] Bits, double CfoHz, bool Ul)> DemodChannel(Ch c)
        {
            var res = new List<(byte[], double, bool)>(); var n = c.N; if (n < 800) return res;
            var p = new double[n]; for (var i = 0; i < n; i++) p[i] = c.X[2 * i] * (double)c.X[2 * i] + c.X[2 * i + 1] * (double)c.X[2 * i + 1];
            var sorted = p.OrderBy(v => v).ToArray(); var noise = Math.Max(1e-18, sorted[n / 4] / 0.2877);
            double sum = 0; var win = new double[16]; var onset = -1;
            for (var i = 0; i < n; i++) { sum += p[i] - win[i & 15]; win[i & 15] = p[i]; if (i >= 16 && sum >= noise * 8 * 16) { onset = Math.Max(0, i - 16); break; } }
            if (onset < 0) return res;
            var pos = (double)onset;
            for (var frameNo = 0; frameNo < 8; frameNo++)
            {
                var cfo = CfoSq(c, pos); if (cfo == null) break; var theta0 = 2 * Math.PI * cfo.Value / Sym;
                (double Corr, double Pos, double Theta, double Phase, bool Ul)? found = null;
                for (var hunt = 6 * Sps; hunt < (64 + 26) * Sps; hunt += 2 * Sps)
                {
                    var cand = pos + hunt; if (!c.Has(cand) || c.At(cand).Magnitude * c.At(cand).Magnitude < noise) continue;
                    foreach (var ul in new[] { false, true })
                    {
                        var f = UwFit(c, cand, ul ? UwUl : UwDl, theta0);
                        if (f != null && f.Value.Corr > 0.9 && (found == null || f.Value.Corr > found.Value.Corr)) found = (f.Value.Corr, f.Value.Pos, f.Value.Theta, f.Value.Phase, ul);
                    }
                    if (found != null && found.Value.Corr > 0.97 && hunt > 10 * Sps) break;
                }
                if (found == null) break;
                var (_, uwPos, theta, phase, isUl) = found.Value;
                var symbols = new List<byte>(); double carr = phase, peakSq = 0; var weak = 0; var k2 = 0;
                while (true)
                {
                    var sp = uwPos + k2 * Sps; if (!c.Has(sp)) break; var s = c.At(sp); var pw = s.Magnitude * s.Magnitude;
                    if (k2 >= 12) { peakSq = Math.Max(peakSq, pw); if (pw * 64 < peakSq) { weak++; if (weak >= 3) { for (var q = 0; q < weak - 1 && symbols.Count > 0; q++) symbols.RemoveAt(symbols.Count - 1); break; } } else weak = 0; }
                    var derot = s * Complex.FromPolarCoordinates(1, -theta * k2 - carr); var ang = derot.Phase; var idx = Math.Round(ang / (Math.PI / 2)); var q4 = (byte)(((int)idx % 4 + 4) % 4);
                    if (k2 >= 12) carr += 0.2 * (ang - idx * Math.PI / 2);
                    symbols.Add(q4); k2++; if (k2 >= 12 + 200) break;
                }
                if (symbols.Count < 44) { pos = uwPos + 12 * Sps; continue; }
                var bits = new byte[symbols.Count * 2]; byte old = 0;
                for (var i = 0; i < symbols.Count; i++) { var d = (symbols[i] + 4 - old) % 4; old = symbols[i]; var mm = DqpskMap[d]; bits[2 * i] = (byte)(mm & 1); bits[2 * i + 1] = (byte)(mm >> 1); }
                var acc = isUl ? AccessUl : AccessDl; var errs = 0; for (var i = 0; i < 24; i++) if (bits[i] != acc[i]) errs++;
                if (errs <= 12) res.Add((bits, theta * Sym / (2 * Math.PI), isUl));
                pos = uwPos + symbols.Count * Sps;
            }
            return res;
        }

        /// <summary>Burst already reduced to one complex sample per symbol that starts at the unique word (carrier frequency removed, phase free): slicing + differential decode.</summary>
        public static (byte[] Bits, bool Ul)? DecodeSymbolRate(float[] iq)
        {
            var n = iq.Length / 2; if (n < 44) return null; (double Corr, double Phase, bool Ul) best = (-1, 0, false);
            foreach (var ul in new[] { false, true })
            {
                var uw = ul ? UwUl : UwDl; Complex acc = Complex.Zero; double mag = 0;
                for (var k = 0; k < 12; k++) { var s = new Complex(iq[2 * k], iq[2 * k + 1]); acc += s * Complex.FromPolarCoordinates(1, -uw[k] * Math.PI / 2); mag += s.Magnitude; }
                var corr = acc.Magnitude / Math.Max(mag, 1e-12); if (corr > best.Corr) best = (corr, acc.Phase, ul);
            }
            if (best.Corr < 0.7) return null;
            var syms = new byte[n]; double carr = best.Phase, freq = 0;
            for (var k = 0; k < n; k++)
            {
                var s = new Complex(iq[2 * k], iq[2 * k + 1]); var d = s * Complex.FromPolarCoordinates(1, -carr); var ang = d.Phase; var idx = Math.Round(ang / (Math.PI / 2));
                syms[k] = (byte)(((int)idx % 4 + 4) % 4); var res = ang - idx * Math.PI / 2;
                if (k >= 12) { carr += freq + 0.2 * res; freq += 0.01 * res; } else carr += freq;
            }
            var bits = new byte[2 * n]; byte old = 0;
            for (var i = 0; i < n; i++) { var d = (syms[i] + 4 - old) % 4; old = syms[i]; var m = DqpskMap[d]; bits[2 * i] = (byte)(m & 1); bits[2 * i + 1] = (byte)(m >> 1); }
            var acq = best.Ul ? AccessUl : AccessDl; var errs = 0; for (var i = 0; i < 24; i++) if (bits[i] != acq[i]) errs++;
            return errs <= 12 ? (bits, best.Ul) : null;
        }

        /// <summary>Demodulates one burst that is already extracted at 250 kHz (10 samples per symbol), optionally applying the RRC matched filter first.</summary>
        public static List<(byte[] Bits, double CfoHz, bool Ul)> DemodSamples(float[] iq250k, bool applyRrc)
        {
            var x = iq250k;
            if (applyRrc)
            {
                var r = OrbcommNative.Rrc(0.4, Sps, 8); var n = iq250k.Length / 2; var y = new float[2 * Math.Max(0, n - r.Length)];
                for (var k = 0; k < y.Length / 2; k++) { double ar = 0, ai = 0; for (var j = 0; j < r.Length; j++) { ar += iq250k[2 * (k + j)] * r[j]; ai += iq250k[2 * (k + j) + 1] * r[j]; } y[2 * k] = (float)ar; y[2 * k + 1] = (float)ai; }
                x = y;
            }
            return DemodChannel(new Ch { X = x, N = x.Length / 2 }).Select(t => (t.Bits, t.CfoHz, t.Ul)).ToList();
        }

        /// <summary>Burst finder over the whole captured band: STFT, per-band noise floor from the median over time, time runs above 8x noise, strongest first without overlap.</summary>
        public static List<(double FreqHz, int From, int To)> FindBursts(float[] iq, double fs)
        {
            const int N = 2048, Hop = 1024; var n = iq.Length / 2; var frames = (n - N) / Hop; var res = new List<(double, int, int)>(); if (frames < 16) return res;
            var w = Math.Max(3, (int)Math.Round(31250 / (fs / N))); var S = new float[frames][];
            var win = new double[N]; for (var i = 0; i < N; i++) win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N);
            var re = new double[N]; var im = new double[N];
            for (var t = 0; t < frames; t++)
            {
                for (var i = 0; i < N; i++) { re[i] = iq[2 * (t * Hop + i)] * win[i]; im[i] = iq[2 * (t * Hop + i) + 1] * win[i]; }
                SatIqPostDecoder.Fft(re, im); var pw = new double[N]; for (var i = 0; i < N; i++) pw[i] = re[i] * re[i] + im[i] * im[i];
                var s = new float[N]; double acc = 0; for (var i = 0; i < w; i++) acc += pw[i]; for (var b = 0; b < N; b++) { s[b] = (float)acc; acc += pw[(b + w) % N] - pw[b]; }
                S[t] = s;
            }
            var med = new float[N]; var col = new float[frames]; for (var b = 0; b < N; b++) { for (var t = 0; t < frames; t++) col[t] = S[t][b]; Array.Sort(col); med[b] = col[frames / 2] + 1e-20f; }
            var cands = new List<(int B, int T0, int T1, double Pw)>();
            for (var b = 0; b < N; b++)
            {
                var t = 0;
                while (t < frames)
                {
                    if (S[t][b] <= 8 * med[b]) { t++; continue; }
                    var t0 = t; var last = t; double psum = 0; var cnt = 0;
                    while (t < frames && t - last <= 2) { if (S[t][b] > 8 * med[b]) { last = t; psum += S[t][b]; cnt++; } t++; }
                    if (last - t0 >= 4) cands.Add((b, t0, last, psum / cnt / med[b]));
                }
            }
            var acceptedL = new List<(int B, int T0, int T1)>();
            foreach (var cd in cands.OrderByDescending(x => x.Pw))
            {
                var clash = false; foreach (var a in acceptedL) { var db = Math.Min(Math.Abs(a.B - cd.B), N - Math.Abs(a.B - cd.B)); if (db < w && a.T0 <= cd.T1 && cd.T0 <= a.T1) { clash = true; break; } }
                if (clash) continue; acceptedL.Add((cd.B, cd.T0, cd.T1));
                var centre = cd.B + w / 2; if (centre >= N / 2) centre -= N; res.Add((centre * fs / N, Math.Max(0, cd.T0 * Hop - 1024), Math.Min(n, (cd.T1 + 1) * Hop + N + 2048)));
            }
            return res;
        }

        /// <summary>Decodes a complex recording piece (interleaved I,Q) holding Iridium bursts anywhere in its band; centreHz is only used to print absolute frequencies.</summary>
        public static Result DecodeIq(float[] iq, double fs, double centreHz = 1626_000_000, double nowUnix = -1)
        {
            if (nowUnix < 0) nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var found = FindBursts(iq, fs); var bursts = new List<Burst>(); var lines = new List<string>(); var sbd = new IridiumSbd.Reassembler();
            foreach (var (f, from, to) in found.OrderBy(x => x.From))
            {
                var (x, _) = ChannelizeRaw(iq, fs, f, from, to); if (x.Length == 0) continue; var ch = new Ch { X = x, N = x.Length / 2 };
                foreach (var (bits, cfo, ul) in DemodChannel(ch))
                {
                    bursts.Add(new Burst(f + cfo, from / fs, cfo, bits, ul));
                    var d = DecodeBits(bits, nowUnix);
                    if (d.StartsWith("Trama duplex"))
                    {
                        var da = IridiumSbd.DecodeDaBits(bits);
                        if (da != null) { var msg = sbd.Push(da, from / fs, f + cfo, ul); d = msg ?? $"Dati SBD (frammento {da.Ctr}{(da.Continuation ? ", continua" : "")}, CRC {(da.CrcOk ? "ok" : "errato")})"; }
                    }
                    lines.Add($"{(centreHz + f + cfo) / 1e6:0.0000} MHz t={from / fs:0.000}s {(ul ? "UL" : "DL")} {bits.Length / 2} simboli: " + (d == "" ? "non classificata" : d));
                }
            }
            return new Result(bursts, lines, found.Count);
        }

        public static (int Bursts, IReadOnlyList<string> Lines) DecodeCu8(string path, double fs, double centreHz, string outDir, Action<string>? progress = null)
        {
            using var f = File.OpenRead(path); var seg = (int)Math.Min(1 << 22, (long)(fs * 3)); var raw = new byte[seg * 2]; var all = new List<string>(); var nb = 0; double t0 = 0;
            while (true)
            {
                var n = f.Read(raw, 0, raw.Length) / 2; if (n < 8192) break;
                var iq = new float[2 * n]; for (var k = 0; k < 2 * n; k++) iq[k] = (raw[k] - 127.5f) / 127.5f;
                var r = DecodeIq(iq, fs, centreHz); nb += r.Bursts.Count; foreach (var l in r.Lines) all.Add($"[+{t0:0.0}s] " + l); t0 += n / fs;
                progress?.Invoke($"Iridium {100.0 * f.Position / Math.Max(1, f.Length):0}%, {nb} burst");
            }
            if (nb > 0) { Directory.CreateDirectory(outDir); File.WriteAllLines(Path.Combine(outDir, "iridium.txt"), all); }
            return (nb, all);
        }
    }
}
