using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// NOAA HRPT (AVHRR direct broadcast, 1698/1702.5/1707 MHz): phase modulation with a residual carrier, 665.4 kbit/s Manchester coded, minor frames of
    /// 11090 ten-bit words (6 a second) that begin with the 60-bit sync 0x284 0x16F 0x35C 0x19D 0x20F 0x095 (the data arrive inverted after the carrier
    /// loop here), AVHRR video in words 751..10990 (2048 pixels x 5 channels, interleaved by pixel). Receiver written from the public NOAA KLM
    /// description and checked on a real 3 MS/s recording: the carrier line is tracked, the data axis is the one in quadrature with it, the symbol clock
    /// comes from the line at the symbol rate, frames are found by correlating the Manchester-coded sync and laid on the 221800-symbol lattice.
    /// </summary>
    public static class HrptNative
    {
        private const int FrameBits = 110900, FrameWords = 11090, VideoStart = 750, Pixels = 2048;
        private static readonly int[] SyncWords = { 0x284, 0x16F, 0x35C, 0x19D, 0x20F, 0x095 };

        public sealed record Result(int FramesTotal, int FramesGood, IReadOnlyList<string> Images, double CarrierHz, double SymbolRateHz);
        public sealed class Frame { public int[] Words = Array.Empty<int>(); public bool SyncOk; public long SymbolPos; public double Quality; public double TimeSec; }
        /// <summary>What a receiver already knows after the first block: carrier, symbol rate, polarity and when the next frame starts (seconds from the start of the block that is given next).</summary>
        public sealed class Lock { public double CarrierHz, SymbolRate, NextFrameSec; public int Sign; }

        /// <summary>Decodes baseband I/Q at <paramref name="fs"/> (the carrier may be anywhere in the band); writes one PNG per AVHRR channel.</summary>
        public static Result Decode(float[] i, float[] q, double fs, string outFolder, string prefix = "hrpt", Action<string>? log = null)
        {
            var frames = Frames(i, q, fs, log, out var f0, out var fsym);
            var good = frames.Where(f => f.SyncOk).ToList();
            var files = SaveImages(good, outFolder, prefix);
            return new Result(frames.Count, good.Count, files, f0, fsym);
        }


        /// <summary>Decodes a cu8 recording of any length block by block (needs no big memory): returns the good frames and writes the pictures.</summary>
        public static Result DecodeCu8(string path, double fs, string outFolder, Action<string>? progress = null, Action<string>? log = null, Action<IReadOnlyList<Frame>>? frameSink = null)
        {
            var st = new HrptStream(fs); var good = new List<Frame>(); st.OnFrame = f => good.Add(f);
            using var fsr = File.OpenRead(path); var block = (int)(fs / 4); var raw = new byte[block * 2]; var bi = new float[block]; var bq = new float[block];
            long done = 0;
            while (true)
            {
                var got = fsr.Read(raw, 0, raw.Length); var n = got / 2; if (n == 0) break;
                for (var k = 0; k < n; k++) { bi[k] = (raw[2 * k] - 127.5f) / 127.5f; bq[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
                st.Push(bi, bq, n); done += got;
                progress?.Invoke($"HRPT {100.0 * done / Math.Max(1, fsr.Length):0}%, {st.FramesGood} frame");
            }
            log?.Invoke($"HRPT: {st.FramesGood} frame buoni su {st.FramesTotal}, {st.Relocks} riagganci");
            var files = SaveImages(good, outFolder, "hrpt"); frameSink?.Invoke(good);
            return new Result(st.FramesTotal, st.FramesGood, files, 0, 0);
        }

        public static List<string> SaveImages(List<Frame> good, string? outFolder, string prefix)
        {
            var files = new List<string>();
            if (good.Count > 0 && outFolder != null)
            {
                Directory.CreateDirectory(outFolder);
                var rows = good.Count; var planes = new byte[5][];
                for (var c = 0; c < 5; c++)
                {
                    var v = new int[rows * Pixels];
                    for (var r = 0; r < rows; r++) for (var x = 0; x < Pixels; x++) v[r * Pixels + x] = good[r].Words[VideoStart + x * 5 + c];
                    var sorted = (int[])v.Clone(); Array.Sort(sorted);
                    double lo = sorted[(int)(sorted.Length * 0.01)], hi = sorted[(int)(sorted.Length * 0.99)];
                    var px = new byte[v.Length];
                    for (var k = 0; k < v.Length; k++) px[k] = (byte)Math.Clamp((v[k] - lo) / Math.Max(1, hi - lo) * 255, 0, 255);
                    var path = Path.Combine(outFolder, $"{prefix}_avhrr_ch{c + 1}.png"); PngWriter.Save(path, px, Pixels, rows, 1); files.Add(path);
                    planes[c] = px;
                }
                // composites (the visible and near-infrared channels grow with reflectance, the thermal ones with cold: clouds are bright in both)
                foreach (var (name, r, g, b) in new[] { ("rgb221", 1, 1, 0), ("rgb214", 1, 0, 3), ("rgb124", 0, 1, 3) })
                {
                    var rgb = new byte[Pixels * rows * 3];
                    for (var k = 0; k < Pixels * rows; k++) { rgb[3 * k] = planes[r][k]; rgb[3 * k + 1] = planes[g][k]; rgb[3 * k + 2] = planes[b][k]; }
                    var cp = Path.Combine(outFolder, $"{prefix}_avhrr_{name}.png"); PngWriter.Save(cp, rgb, Pixels, rows, 3); files.Add(cp);
                }
                var named = new Dictionary<string, byte[]> { ["ch1"] = planes[0], ["ch2"] = planes[1], ["ch3"] = planes[2], ["ch3b"] = planes[2], ["ch4"] = planes[3], ["ch5"] = planes[4] };
                files.AddRange(SatDumpComposites.Save(SatDumpComposites.Avhrr3, named, Pixels, rows, outFolder, prefix + "_avhrr"));
            }
            return files;
        }

        /// <summary>Just the minor frames (10-bit words), for tests and other products.</summary>
        public static List<Frame> Frames(float[] ire, float[] qim, double fs, Action<string>? log, out double carrierHz, out double symbolRateHz, Lock? lk = null, Action<float[]>? onSymbols = null)
        {
            var n = ire.Length; var locked = lk != null && lk.Sign != 0;
            // 1. carrier line: strongest narrow line of the spectrum of a block (skipped when a lock is known)
            if (locked) carrierHz = lk!.CarrierHz;
            else
            {
                var m = 1 << 20; var start = Math.Min(n / 8, n - m); if (start < 0) { m = 1 << (int)Math.Floor(Math.Log2(n)); start = 0; }
                var re = new double[m]; var im = new double[m];
                for (var k = 0; k < m; k++) { var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * k / m); re[k] = ire[start + k] * w; im[k] = qim[start + k] * w; }
                Fft(re, im, false);
                double best = 0; var bk = 0;
                for (var k = 0; k < m; k++) { var pwk = re[k] * re[k] + im[k] * im[k]; if (pwk > best) { best = pwk; bk = k; } }
                var ks = bk > m / 2 ? bk - m : bk; carrierHz = ks * fs / m;
            }
            log?.Invoke($"portante a {carrierHz:F0} Hz");

            // 2. mix the carrier to DC, average blocks of D samples, follow its phase
            var D = Math.Max(1, (int)Math.Round(fs / 30000.0)); var nb = n / D;
            var ph = new double[nb]; double prev = 0, acc = 0; var step = -2 * Math.PI * carrierHz / fs;
            for (var b = 0; b < nb; b++)
            {
                double sr = 0, si = 0;
                double c = Math.Cos(step * b * D), s = Math.Sin(step * b * D), dc = Math.Cos(step), ds = Math.Sin(step);
                for (var k = 0; k < D; k++)
                {
                    var idx = b * D + k;
                    sr += ire[idx] * c - qim[idx] * s; si += ire[idx] * s + qim[idx] * c;
                    var nc = c * dc - s * ds; s = c * ds + s * dc; c = nc;
                }
                var ang = Math.Atan2(si, sr); var d = ang - prev; while (d > Math.PI) d -= 2 * Math.PI; while (d < -Math.PI) d += 2 * Math.PI;
                acc += d; prev = ang; ph[b] = acc + 0;       // unwrapped
            }
            // light smoothing of the carrier phase
            var phs = new double[nb];
            for (var b = 0; b < nb; b++) { double t = 0; var cnt = 0; for (var k = -2; k <= 2; k++) { var j = b + k; if (j >= 0 && j < nb) { t += ph[j]; cnt++; } } phs[b] = t / cnt; }
            // 3. data axis: Q of the derotated signal at full rate, cumulative sum for fractional integrals
            var cs = new double[n + 1]; var q2 = new double[n]; double q2sum = 0;
            for (var k0b = 0; k0b < n; k0b += 64)
            {
                // phase of the carrier is a straight line over 64 samples: one sin/cos per block, then a rotation per sample
                int kb = Math.Min(n, k0b + 64);
                double PhiAt(int k) { var bpos = (k - D / 2.0) / D; var bi = (int)Math.Floor(bpos); var f = bpos - bi; return bi < 0 ? phs[0] : bi >= nb - 1 ? phs[nb - 1] : phs[bi] * (1 - f) + phs[bi + 1] * f; }
                var pa = PhiAt(k0b); var pb = PhiAt(kb); var da = step - (pb - pa) / Math.Max(1, kb - k0b);
                var a0 = step * k0b - pa; double sn = Math.Sin(a0), cn = Math.Cos(a0), dsn = Math.Sin(da), dcn = Math.Cos(da);
                for (var k = k0b; k < kb; k++)
                {
                    var qv = ire[k] * sn + qim[k] * cn;
                    cs[k + 1] = cs[k] + qv; q2[k] = qv * qv; q2sum += qv * qv;
                    var nsn = sn * dcn + cn * dsn; cn = cn * dcn - sn * dsn; sn = nsn;
                }
            }
            var q2m = q2sum / n;

            // 4. symbol clock: line of Q^2 near 1.3308 MHz (twice the bit rate)
            double fsymNom = 1330834.0;
            double f2;
            if (locked) f2 = lk!.SymbolRate;
            else
            {
                double bestF = fsymNom, bestMag = 0;
                for (var df = -40.0; df <= 40.0; df += 4.0) { var mag = LineMagnitude(q2, q2m, fs, fsymNom + df, Math.Min(n, 1 << 22)); if (mag > bestMag) { bestMag = mag; bestF = fsymNom + df; } }
                f2 = bestF; double bm2 = 0;
                for (var df = -4.0; df <= 4.0; df += 0.5) { var mag = LineMagnitude(q2, q2m, fs, bestF + df, Math.Min(n, 1 << 22)); if (mag > bm2) { bm2 = mag; f2 = bestF + df; } }
            }
            symbolRateHz = f2; log?.Invoke($"velocità di simbolo {f2:F1} Hz");
            // block phases of that line, unwrap, polynomial fit (cubic) of the phase
            var blk = (int)(0.05 * fs); var nbl = n / blk; var bph = new double[nbl]; var bt = new double[nbl];
            double pprev = 0, pacc = 0;
            for (var b = 0; b < nbl; b++)
            {
                double sr = 0, si = 0; var w0 = 2 * Math.PI * f2 / fs;
                double c = 1, sn = 0, dc = Math.Cos(w0), ds = Math.Sin(w0);
                for (var k = b * blk; k < (b + 1) * blk; k++)
                {
                    if (((k - b * blk) & 1023) == 0) { c = Math.Cos(w0 * k); sn = Math.Sin(w0 * k); }
                    var v = q2[k] - q2m; sr += v * c; si -= v * sn;
                    var nc = c * dc - sn * ds; sn = sn * dc + c * ds; c = nc;
                }
                var ang = Math.Atan2(si, sr); var dd = ang - pprev; while (dd > Math.PI) dd -= 2 * Math.PI; while (dd < -Math.PI) dd += 2 * Math.PI;
                if (b == 0) pacc = ang; else pacc += dd; pprev = ang; bph[b] = pacc; bt[b] = (b + 0.5) * blk / fs;
            }
            var co = PolyFit(bt, bph, Math.Min(3, Math.Max(1, nbl - 1)));
            // symbol centres: cycles = f2 * t - poly(t)/2pi, centres at integer cycles
            double Cyc(double t) => f2 * t - Poly(co, t) / (2 * Math.PI);
            var tEnd = n / fs; var k0 = (long)Math.Ceiling(Cyc(0)) + 1; var k1 = (long)Math.Floor(Cyc(tEnd)) - 2;
            var nsym = (int)(k1 - k0 + 1); var sym = new float[nsym]; var half = fs / f2 / 2;
            double At(double[] arr, double p) { var ii = (int)Math.Floor(p); var ff = p - ii; if (ii < 0) return arr[0]; if (ii + 1 >= arr.Length) return arr[^1]; return arr[ii] * (1 - ff) + arr[ii + 1] * ff; }
            double meanAbs = 0;
            for (var s = 0; s < nsym; s++)
            {
                var target = k0 + s; var t = target / f2;
                for (var it = 0; it < 4; it++) t += (target - Cyc(t)) / (f2 - PolyDeriv(co, t) / (2 * Math.PI));
                var pos = t * fs; var v = At(cs, pos + half) - At(cs, pos - half); sym[s] = (float)v; meanAbs += Math.Abs(v);
            }
            meanAbs /= Math.Max(1, nsym); for (var s = 0; s < nsym; s++) sym[s] /= (float)meanAbs;

            if (onSymbols != null) { onSymbols(sym); return new List<Frame>(); }
            // 5. frame sync: Manchester-coded sync word correlated over every symbol position
            var tpl = new float[120]; var bitsSync = new int[60];
            for (var w = 0; w < 6; w++) for (var b = 0; b < 10; b++) bitsSync[w * 10 + b] = (SyncWords[w] >> (9 - b)) & 1;
            for (var b = 0; b < 60; b++) { tpl[2 * b] = bitsSync[b] == 1 ? 1 : -1; tpl[2 * b + 1] = -tpl[2 * b]; }
            double Corr(int p) { double c = 0; for (var k = 0; k < 120; k++) c += sym[p + k] * tpl[k]; return c; }
            const int FR = FrameBits * 2;
            var frames = new List<Frame>();
            double TimeOf(double target) { var t = target / f2; for (var it = 0; it < 4; it++) t += (target - Cyc(t)) / (f2 - PolyDeriv(co, t) / (2 * Math.PI)); return t; }
            Frame? Extract(int p0, int sign, int search)
            {
                var bpos = p0; var bc = double.MinValue;
                for (var d = -search; d <= search; d++) { var p = p0 + d; if (p < 0 || p + FR > nsym) continue; var c = sign * Corr(p); if (c > bc) { bc = c; bpos = p; } }
                if (bc == double.MinValue || bpos + FR > nsym) return null;
                var words = new int[FrameWords];
                for (var w = 0; w < FrameWords; w++)
                {
                    var v = 0;
                    for (var b = 0; b < 10; b++)
                    {
                        var p = bpos + (w * 10 + b) * 2; var dec = sym[p] - sym[p + 1]; var bit = (dec > 0) == (sign > 0) ? 1 : 0;
                        v = (v << 1) | bit;
                    }
                    words[w] = v;
                }
                var errs = 0; for (var w = 0; w < 6; w++) errs += System.Numerics.BitOperations.PopCount((uint)(words[w] ^ SyncWords[w]));
                return new Frame { Words = words, SyncOk = errs <= 2, SymbolPos = bpos, Quality = bc, TimeSec = TimeOf(k0 + bpos) };
            }
            if (locked)
            {
                // known lock: only look near the predicted frame starts
                var period = (double)FR / f2; var tn = lk!.NextFrameSec;
                while (tn >= 0 && tn + period * 1.02 < tEnd)
                {
                    var p0 = (int)Math.Round(Cyc(tn) - k0);
                    var f = Extract(p0, lk.Sign, 24);
                    if (f == null) break;
                    frames.Add(f);
                    tn = (f.SyncOk ? f.TimeSec : tn) + period;
                }
                lk.NextFrameSec = tn;
                return frames;
            }
            double bestC = 0; var bp = -1;
            for (var p = 0; p + 120 < nsym; p++) { var c = Math.Abs(Corr(p)); if (c > bestC) { bestC = c; bp = p; } }
            if (bp < 0) return frames;
            var sgn = Corr(bp) >= 0 ? 1 : -1;
            log?.Invoke($"sincronismo a simbolo {bp}, correlazione {bestC:F0}, polarità {(sgn > 0 ? "diretta" : "invertita")}");
            var first = bp % FR; var lattice = new List<int>();
            for (var p = first; p + FR <= nsym; p += FR) lattice.Add(p);
            foreach (var p0 in lattice) { var f = Extract(p0, sgn, 16); if (f != null) frames.Add(f); }
            if (lk != null && frames.Count > 0) { lk.CarrierHz = carrierHz; lk.SymbolRate = f2; lk.Sign = sgn; lk.NextFrameSec = frames[^1].TimeSec + (double)FR / f2; }
            return frames;
        }

        private static double LineMagnitude(double[] q2, double mean, double fs, double f, int count)
        {
            double sr = 0, si = 0; var w0 = 2 * Math.PI * f / fs; double dc = Math.Cos(w0), ds = Math.Sin(w0), c = 1, sn = 0;
            for (var k = 0; k < count; k++)
            {
                if ((k & 1023) == 0) { c = Math.Cos(w0 * k); sn = Math.Sin(w0 * k); }
                var v = q2[k] - mean; sr += v * c; si -= v * sn;            // exp(-j w k)
                var nc = c * dc - sn * ds; sn = sn * dc + c * ds; c = nc;
            }
            return sr * sr + si * si;
        }

        private static double[] PolyFit(double[] x, double[] y, int deg)
        {
            var n = deg + 1; var A = new double[n, n + 1];
            var t0 = x.Average(); var sc = Math.Max(1e-9, x.Max() - x.Min());
            for (var i = 0; i < x.Length; i++)
            {
                var u = (x[i] - t0) / sc; var pw = new double[2 * n]; pw[0] = 1; for (var k = 1; k < 2 * n; k++) pw[k] = pw[k - 1] * u;
                for (var r = 0; r < n; r++) { for (var c = 0; c < n; c++) A[r, c] += pw[r + c]; A[r, n] += pw[r] * y[i]; }
            }
            for (var c = 0; c < n; c++)
            {
                var piv = c; for (var r = c + 1; r < n; r++) if (Math.Abs(A[r, c]) > Math.Abs(A[piv, c])) piv = r;
                for (var k = 0; k <= n; k++) (A[c, k], A[piv, k]) = (A[piv, k], A[c, k]);
                for (var r = 0; r < n; r++) if (r != c) { var f = A[r, c] / A[c, c]; for (var k = c; k <= n; k++) A[r, k] -= f * A[c, k]; }
            }
            var co = new double[n + 2]; for (var k = 0; k < n; k++) co[k] = A[k, n] / A[k, k];
            co[n] = t0; co[n + 1] = sc; return co;
        }
        private static double Poly(double[] co, double t) { var n = co.Length - 2; var u = (t - co[n]) / co[n + 1]; double r = 0, p = 1; for (var k = 0; k < n; k++) { r += co[k] * p; p *= u; } return r; }
        private static double PolyDeriv(double[] co, double t) { var n = co.Length - 2; var u = (t - co[n]) / co[n + 1]; double r = 0, p = 1; for (var k = 1; k < n; k++) { r += k * co[k] * p; p *= u; } return r / co[n + 1]; }

        private static void Fft(double[] re, double[] im, bool inverse)
        {
            var n = re.Length;
            for (int a = 1, j = 0; a < n; a++) { var bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit; if (a < j) { (re[a], re[j]) = (re[j], re[a]); (im[a], im[j]) = (im[j], im[a]); } }
            for (var len = 2; len <= n; len <<= 1)
            {
                var ang = (inverse ? 2 : -2) * Math.PI / len; double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (var s = 0; s < n; s += len)
                {
                    double cr = 1, ci = 0;
                    for (var k = 0; k < len / 2; k++)
                    {
                        int a = s + k, b = s + k + len / 2; double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - tr; im[b] = im[a] - ti; re[a] += tr; im[a] += ti;
                        var nr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = nr;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Live HRPT: feed baseband I/Q as it arrives (any block size). The first block of <see cref="ChunkSeconds"/> is searched in full (carrier, symbol rate,
    /// polarity, sync); afterwards each block only looks near the predicted frame starts, so it runs faster than real time. If the lock is lost
    /// (no frame where expected) the search starts again.
    /// </summary>
    public sealed class HrptStream
    {
        public double ChunkSeconds = 3;
        private readonly double _fs; private float[] _i = new float[0], _q = new float[0]; private int _len;
        private readonly HrptNative.Lock _lock = new();
        public Action<HrptNative.Frame>? OnFrame;
        public int FramesTotal, FramesGood, Relocks;
        public bool Locked => _lock.Sign != 0;
        public HrptStream(double sampleRate) { _fs = sampleRate; }

        public void Push(float[] i, float[] q, int count)
        {
            if (_len + count > _i.Length) { Array.Resize(ref _i, Math.Max(_len + count, _i.Length * 2)); Array.Resize(ref _q, _i.Length); }
            Array.Copy(i, 0, _i, _len, count); Array.Copy(q, 0, _q, _len, count); _len += count;
            var need = (int)(ChunkSeconds * _fs);
            while (_len >= need)
            {
                var bi = new float[_len]; var bq = new float[_len]; Array.Copy(_i, bi, _len); Array.Copy(_q, bq, _len);
                var wasLocked = Locked;
                var frames = HrptNative.Frames(bi, bq, _fs, null, out _, out _, _lock);
                foreach (var f in frames) { FramesTotal++; if (f.SyncOk) { FramesGood++; OnFrame?.Invoke(f); } }
                int drop;
                if (frames.Count == 0 || (wasLocked && !frames.Any(f => f.SyncOk)))
                {
                    if (wasLocked) { _lock.Sign = 0; Relocks++; }
                    drop = _len / 2;                                   // nothing found: slide on and search again
                }
                else
                {
                    drop = Math.Max(0, (int)((_lock.NextFrameSec - 0.03) * _fs)); drop = Math.Min(drop, _len);
                    _lock.NextFrameSec -= drop / _fs;
                }
                Buffer.BlockCopy(_i, drop * 4, _i, 0, (_len - drop) * 4); Buffer.BlockCopy(_q, drop * 4, _q, 0, (_len - drop) * 4); _len -= drop;
                need = (int)(ChunkSeconds * _fs);
            }
        }
    }
}
