using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MetOp AHRPT (1701.3 MHz, QPSK 2.333 Msym/s, roll-off 0.5, convolutional 1/2 K=7 + CCSDS randomizer + Reed-Solomon 4 x (255,223), VCDU 892 bytes) from an I/Q
    /// recording: plain QPSK demodulator (coarse frequency from the fourth power, RRC matched filter at any sample rate with fractional timing, Gardner timing,
    /// Costas loop), the existing CCSDS decoder (phase / swap / polarity found by trying the sixteen cases), CCSDS packets rebuilt per virtual channel, and the
    /// AVHRR/3 lines (virtual channel 9, APID 103/104: 5 channels of 2048 ten-bit pixels) saved as one PNG per channel (raw counts, no calibration),
    /// the microwave sounders MHS (<see cref="MetopMhs"/>) and AMSU-A (<see cref="MetopAmsuA"/>), the ASCAT radar echoes (<see cref="MetopAscat"/>) the GOME-2 spectra (<see cref="MetopGome"/>), the SEM particle counts (<see cref="MetopSem"/>) the IASI imager (<see cref="MetopIasiImager"/>) and the IASI spectra (<see cref="MetopIasi"/>).
    /// </summary>
    public static class AhrptNative
    {
        public static double TimingSign = -1, CarrierBw = 0.01;
        public sealed record Result(int Vcdus, int Packets, int AvhrrLines, IReadOnlyList<string> Images, IReadOnlyList<string> Others);

        /// <summary>QPSK demodulator: returns interleaved I,Q soft values (about +-1) at the symbol rate.</summary>
        public static float[] Demodulate(float[] re, float[] im, double fs, double baud, double rolloff = 0.5, bool followClock = false)
        {
            var sps = fs / baud; const int Arms = 32; const int Span = 8; var len = 2 * (int)Math.Round(Span * sps) + 1;
            var h = new float[Arms][];
            for (var a = 0; a < Arms; a++)
            {
                h[a] = new float[len]; double sum = 0;
                for (var j = 0; j < len; j++) { var tau = (a / (double)Arms + len / 2 - j) / sps; var v = Rrc(tau, rolloff); h[a][j] = (float)v; sum += v; }
                for (var j = 0; j < len; j++) h[a][j] = (float)(h[a][j] / sum);
            }
            var n = re.Length;
            // coarse frequency: scan of the fourth-power line on rough symbol-spaced matched-filter outputs
            var coarse = CoarseOffset(re, im, fs, baud, h, len, sps);
            var w = -2 * Math.PI * coarse / fs;
            // the mix is worked out once for every sample, not once for every filter tap that reads it
            var mr = new double[n]; var mi = new double[n];
            for (var k = 0; k < n; k++) { var ph = w * k; var c = Math.Cos(ph); var s = Math.Sin(ph); mr[k] = re[k] * c - im[k] * s; mi[k] = re[k] * s + im[k] * c; }
            // matched filter output at position p (fractional) of the mixed signal
            Complex Y(double p)
            {
                var i0 = (int)Math.Floor(p); var frac = p - i0; var arm = Math.Min(Arms - 1, (int)(frac * Arms)); var hh = h[arm];
                double ar = 0, ai = 0; var start = i0 - len / 2;
                for (var j = 0; j < len; j++)
                {
                    var k = start + j; if (k < 0 || k >= n) continue;
                    ar += hh[j] * mr[k]; ai += hh[j] * mi[k];
                }
                return new Complex(ar, ai);
            }
            var outv = new List<float>((int)(n / sps) * 2 + 16);
            double pos = len; double theta = 0, freq = 0; const double zeta = 0.7071; var bw = CarrierBw;
            var d = 1 + 2 * zeta * bw + bw * bw; var alpha = 4 * zeta * bw / d; var beta = 4 * bw * bw / d;
            double tAdj = 0; const double gp = 0.01, gi = 0.0001; Complex prev = Complex.Zero; var agc = 1.0; var tInt = 0.0;
            var first = true;
            while (pos < n - len)
            {
                var yMid = Y(pos - sps / 2 + tAdj); var yk = Y(pos + tAdj);
                var rot = Complex.FromPolarCoordinates(1, -theta);
                var z = yk * rot; var zm = yMid * rot;
                agc += 0.001 * (z.Magnitude - agc); var g = 1 / Math.Max(1e-9, agc);
                var zn = z * g; var zmn = zm * g;
                // Costas for QPSK
                var e = Math.Sign(zn.Real) * zn.Imaginary - Math.Sign(zn.Imaginary) * zn.Real;
                e = Math.Clamp(e, -1.5, 1.5);
                freq += beta * e; theta += freq + alpha * e;
                // Gardner (on the derotated samples)
                if (!first)
                {
                    var te = ((zn - prev).Real * zmn.Real + (zn - prev).Imaginary * zmn.Imaginary);
                    te = Math.Clamp(te, -2, 2); tInt += gi * te;
                    // followClock: the correction moves the sampling position itself, so a recording whose symbol clock differs a little does not run out of range
                    if (followClock) { tInt = Math.Clamp(tInt, -0.005, 0.005); pos += TimingSign * sps * (0.005 * te + 0.00002 * tInt / gi); }
                    else tAdj = Math.Clamp(tAdj + TimingSign * (gp * te + tInt), -sps, sps);
                }
                first = false; prev = zn;
                outv.Add((float)Math.Clamp(zn.Real * 0.7, -1.5, 1.5)); outv.Add((float)Math.Clamp(zn.Imaginary * 0.7, -1.5, 1.5));
                pos += sps - 0.0; // timing correction is carried in tAdj
            }
            return outv.ToArray();
        }

        private static double CoarseOffset(float[] re, float[] im, double fs, double baud, float[][] h, int len, double sps)
        {
            var n = Math.Min(re.Length, (int)(sps * 40000)); if (n < len * 4) return 0;
            var syms = new List<Complex>();
            for (var p = (double)len; p < n - len; p += sps)
            {
                var i0 = (int)p; var arm = Math.Min(h.Length - 1, (int)((p - i0) * h.Length)); var hh = h[arm]; double ar = 0, ai = 0; var st = i0 - len / 2;
                for (var j = 0; j < len; j++) { ar += hh[j] * re[st + j]; ai += hh[j] * im[st + j]; }
                var z = new Complex(ar, ai); var z2 = z * z; syms.Add(z2 * z2);
            }
            // FFT of the fourth power at the symbol rate: the QPSK modulation is gone and a line stands at 4 x offset; peak with quadratic interpolation (works down to a few dB Es/N0)
            var N = 1; while (N * 2 <= syms.Count && N < 65536) N *= 2; if (N < 1024) return 0;
            var fr = new double[N]; var fi = new double[N]; for (var k = 0; k < N; k++) { fr[k] = syms[k].Real; fi[k] = syms[k].Imaginary; }
            SatIqPostDecoder.Fft(fr, fi); var pw = new double[N]; for (var k = 0; k < N; k++) pw[k] = fr[k] * fr[k] + fi[k] * fi[k];
            var pk = 0; double pv = -1; for (var k = 0; k < N; k++) if (pw[k] > pv) { pv = pw[k]; pk = k; }
            double a1 = Math.Sqrt(pw[(pk + N - 1) % N]), b1 = Math.Sqrt(pw[pk]), c1 = Math.Sqrt(pw[(pk + 1) % N]); var den = a1 - 2 * b1 + c1; var frac = Math.Abs(den) > 1e-12 ? Math.Clamp(0.5 * (a1 - c1) / den, -0.5, 0.5) : 0;
            var idx = pk + frac; if (idx >= N / 2.0) idx -= N;
            return idx * baud / (4.0 * N);
        }

        private static double Rrc(double t, double beta)
        {
            if (Math.Abs(t) < 1e-9) return 1 - beta + 4 * beta / Math.PI;
            if (Math.Abs(Math.Abs(4 * beta * t) - 1) < 1e-9)
                return beta / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * beta)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * beta)));
            var num = Math.Sin(Math.PI * t * (1 - beta)) + 4 * beta * t * Math.Cos(Math.PI * t * (1 + beta));
            var den = Math.PI * t * (1 - Math.Pow(4 * beta * t, 2));
            return num / den;
        }

        /// <summary>Decodes a cu8 recording in pieces of a few seconds; frames cut at a piece boundary are lost (the packet layer resynchronises).</summary>
        public static Result DecodeCu8(string path, double fs, string outDir, double baud = 2_333_333, double segSec = 3, Action<string>? progress = null, Action<string>? log = null, Func<(string L1, string L2)?>? tle = null)
        {
            Directory.CreateDirectory(outDir);
            using var f = File.OpenRead(path); var seg = (int)(segSec * fs); var raw = new byte[seg * 2];
            CcsdsConcatDecoder? dec = null; int[]? cases = null; var vcdus = new List<byte[]>(); var seen = new HashSet<(int, int)>();
            while (true)
            {
                var n = f.Read(raw, 0, raw.Length) / 2; if (n < fs * 0.2) break;
                var i = new float[n]; var q = new float[n];
                for (var k = 0; k < n; k++) { i[k] = (raw[2 * k] - 127.5f) / 127.5f; q[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
                var soft = Demodulate(i, q, fs, baud);
                const int Chunk = 1_000_000, Overlap = 40_000;
                if (dec == null)
                {
                    foreach (var dual in new[] { true, false })
                    {
                        var d = new CcsdsConcatDecoder { Depth = 4, DualBasis = dual };
                        var r = d.Decode(soft.Take(Math.Min(soft.Length, Chunk)).ToList());
                        if (r.Count > 0) { dec = d; cases = new[] { r[0].Case }; log?.Invoke($"AHRPT: codice trovato (base {(dual ? "duale" : "convenzionale")}, caso {r[0].Case})"); break; }
                    }
                    if (dec == null) { progress?.Invoke("AHRPT: nessun frame"); continue; }
                }
                dec.Cases = cases;
                for (var st = 0; st < soft.Length; st += Chunk - Overlap)
                {
                    var len = Math.Min(Chunk, soft.Length - st); if (len < 40_000) break;
                    foreach (var fr in dec.Decode(soft.Skip(st).Take(len).ToList()))
                    {
                        var vc = fr.Data[1] & 0x3F; var cnt = (fr.Data[2] << 16) | (fr.Data[3] << 8) | fr.Data[4];
                        if (seen.Add((vc, cnt))) vcdus.Add(fr.Data);
                    }
                }
                progress?.Invoke($"AHRPT {100.0 * f.Position / Math.Max(1, f.Length):0}%, {vcdus.Count} VCDU");
            }
            return Assemble(vcdus, outDir, log, null, tle);
        }

        /// <summary>VCDUs in time order to CCSDS packets (per virtual channel) and AVHRR channel pictures.</summary>
        public static Result Assemble(IEnumerable<byte[]> vcdus, string outDir, Action<string>? log = null, Action<IReadOnlyList<AvhrrLine>>? lineSink = null, Func<(string L1, string L2)?>? tleSource = null, Action<IReadOnlyList<ushort[][]>>? mhsSink = null, Action<IReadOnlyList<(int FirstChannel, ushort[][] Counts)>>? amsuSink = null, Action<IReadOnlyList<(int Beam, float[] Power)>>? ascatSink = null, Action<IReadOnlyList<ushort[][]>>? gomeSink = null, Action<IReadOnlyList<MetopSem.Reading>>? semSink = null, Action<IReadOnlyList<MetopIasi.Pixel>>? iasiSink = null, Action<IReadOnlyList<DateTime?>>? ascatTimeSink = null)
        {
            Directory.CreateDirectory(outDir);
            var state = new Dictionary<int, VcState>(); var nvc = 0; var npk = 0;
            var lines = new List<byte[]>[6]; for (var c = 0; c < 6; c++) lines[c] = new List<byte[]>();   // ch1, ch2, ch3a, ch3b, ch4, ch5
            var perVc = new Dictionary<int, int>(); var amsuWords = new List<ushort[]>(); var raws = new List<AvhrrLine>(); var mhs = new List<ushort[][]>(); var mhsT = new List<DateTime>(); var mhsPk = new List<(DateTime Utc, byte[] Packet)>(); var amsu = new List<(int FirstChannel, ushort[][] Counts)>(); var amsuT = new List<DateTime>(); var ascat = new List<(int Beam, float[] Power)>(); var gome = new List<ushort[][]>(); var iasi = new List<MetopIasiImager.View>(); var sem = new List<MetopSem.Reading>(); var sounder = new List<MetopIasi.Pixel>(); var blackBody = 0.0; var ascatT = new List<DateTime?>();
            // an orbit more than two weeks from the pass would put the pictures in the wrong place: use the TLE only when it is close to the time of the data
            Func<(string L1, string L2)?>? tle = tleSource == null ? null : () =>
            {
                var t = tleSource(); if (t == null) return null;
                DateTime? pass = mhsT.Count > 0 ? mhsT[mhsT.Count / 2] : raws.Count > 0 ? new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(raws[raws.Count / 2].Day).AddMilliseconds(raws[raws.Count / 2].Ms) : null;
                if (SwathGeo.TleEpoch(t.Value.L1) is { } ep && pass is { } pt && Math.Abs((pt - ep).TotalDays) > 14) { log?.Invoke($"Orbita (TLE del {ep:yyyy-MM-dd}) troppo lontana dal passaggio ({pt:yyyy-MM-dd}): mappe e calibrazione con la temperatura non fatte"); return null; }
                return t;
            };
            foreach (var v in vcdus)
            {
                if (v.Length < 892) continue; nvc++;
                var vc = v[1] & 0x3F; if (vc == 63) continue; perVc[vc] = perVc.GetValueOrDefault(vc) + 1;
                if (!state.TryGetValue(vc, out var s)) state[vc] = s = new VcState();
                var cnt = (v[2] << 16) | (v[3] << 8) | v[4];
                if (s.Last >= 0 && cnt != ((s.Last + 1) & 0xFFFFFF)) { s.Buf.Clear(); s.Synced = false; }
                s.Last = cnt;
                var fhp = ((v[8] << 8) | v[9]) & 0x7FF; var zone = new ReadOnlySpan<byte>(v, 10, 882);
                if (!s.Synced) { if (fhp >= 882) continue; s.Buf.Clear(); s.Buf.AddRange(zone.Slice(fhp).ToArray()); s.Synced = true; }
                else s.Buf.AddRange(zone.ToArray());
                var pos = 0;
                while (s.Buf.Count - pos >= 6)
                {
                    var plen = ((s.Buf[pos + 4] << 8) | s.Buf[pos + 5]) + 1; if (s.Buf.Count - pos < 6 + plen) break;
                    var apid = ((s.Buf[pos] & 7) << 8) | s.Buf[pos + 1]; npk++;
                    if (vc == 9 && (apid == 103 || apid == 104) && plen >= 12960) Avhrr(s.Buf.GetRange(pos + 6, plen).ToArray(), apid == 103, lines, raws, ((v[0] & 0x3F) << 2) | (v[1] >> 6));
                    if (vc == MetopMhs.Vc && apid == MetopMhs.Apid && MetopMhs.Row(s.Buf.GetRange(pos, 6 + plen).ToArray()) is { } row && SwathGeo.MetopTime(s.Buf.GetRange(pos, 12).ToArray()) is { } mt) { mhs.Add(row); mhsT.Add(mt); mhsPk.Add((mt, s.Buf.GetRange(pos + 20, 6 + plen - 20).ToArray())); }
                    if (vc == MetopAmsuA.Vc && (apid == MetopAmsuA.ApidA1 || apid == MetopAmsuA.ApidA2) && MetopAmsuA.Row(s.Buf.GetRange(pos, 6 + plen).ToArray()) is { } sounding && SwathGeo.MetopTime(s.Buf.GetRange(pos, 12).ToArray()) is { } at) { amsu.Add(sounding); amsuT.Add(at); if (MetopAmsuA.Words(s.Buf.GetRange(pos, 6 + plen).ToArray()) is { } amsuW) amsuWords.Add(amsuW); }
                    if (vc == MetopAscat.Vc && MetopAscat.Row(s.Buf.GetRange(pos, 6 + plen).ToArray()) is { } echo) { ascat.Add(echo); ascatT.Add(SwathGeo.MetopTime(s.Buf.GetRange(pos, 12).ToArray())); }
                    if (vc == MetopSem.Vc && plen == MetopSem.PacketBytes - 6 && MetopSem.Packet(s.Buf.GetRange(pos, 6 + plen).ToArray()) is { } particles) sem.AddRange(particles);
                    if (vc == MetopGome.Vc && plen == MetopGome.PacketBytes - 6 && MetopGome.Row(s.Buf.GetRange(pos, 6 + plen).ToArray()) is { } spectra) gome.Add(spectra);
                    if (vc == MetopIasiImager.Vc && apid == MetopIasiImager.Apid && MetopIasiImager.Row(s.Buf.GetRange(pos, 6 + plen).ToArray()) is { } view) iasi.Add(view with { Bbt = blackBody });
                    if (vc == MetopIasiImager.Vc && apid == MetopIasiImager.CalibrationApid && MetopIasiImager.BlackBody(s.Buf.GetRange(pos, 6 + plen).ToArray()) is { } bbt) blackBody = bbt;
                    if (vc == MetopIasi.Vc && plen == MetopIasi.PacketBytes - 6 && MetopIasi.Packet(s.Buf.GetRange(pos, 6 + plen).ToArray()) is { } pixel) sounder.Add(pixel);
                    pos += 6 + plen;
                }
                if (pos > 0) s.Buf.RemoveRange(0, pos);
            }
            var names = new[] { "ch1", "ch2", "ch3a", "ch3b", "ch4", "ch5" }; var images = new List<string>(); var nl = 0;
            for (var c = 0; c < 6; c++)
            {
                if (lines[c].Count == 0) continue; nl = Math.Max(nl, lines[0].Count);
                var png = Path.Combine(outDir, $"avhrr_{names[c]}.png"); var h = lines[c].Count; var img = new byte[2048 * h];
                for (var r = 0; r < h; r++) Array.Copy(lines[c][r], 0, img, r * 2048, 2048);
                Stretch(img);
                PngWriter.Save(png, img, 2048, h, 1); images.Add(png);
            }
            images.AddRange(MetopMhs.Save(mhs, outDir, log)); mhsSink?.Invoke(mhs);
            images.AddRange(MetopAmsuA.Save(amsu, outDir, log)); amsuSink?.Invoke(amsu);
            if (raws.Count > 0 && raws.GroupBy(l => l.Scid).OrderByDescending(g => g.Count()).First().Key == MetopAmsuCalibration.MetopB)
                try { images.AddRange(MhsCalibration.Save(mhsPk, outDir, log, MhsCalibration.MetopB, "MHS MetOp-B")); } catch (Exception ex) { log?.Invoke("Calibrazione MHS non riuscita: " + ex.Message); }
            if (raws.Count > 0 && raws.GroupBy(l => l.Scid).OrderByDescending(g => g.Count()).First().Key == MetopAmsuCalibration.MetopB)
                try { images.AddRange(MetopAmsuCalibration.Save(amsuWords, outDir, log)); } catch (Exception ex) { log?.Invoke("Calibrazione AMSU-A non riuscita: " + ex.Message); }
            try
            {
                var t = tle?.Invoke();
                if (t != null && mhs.Count >= 20) images.AddRange(SwathGeo.MapChannels("mhs", mhsT, Enumerable.Range(0, MetopMhs.Channels).Select(c => (IReadOnlyList<ushort[]>)mhs.Select(r => r[c]).ToList()).ToList(), new[] { 0, 1 }, 10.0 / 9, t.Value.L1, t.Value.L2, outDir, log));
                if (t != null)
                {
                    var a2 = amsu.Select((r, i) => (r, i)).Where(x => x.r.FirstChannel == 1).ToList();
                    var a1 = amsu.Select((r, i) => (r, i)).Where(x => x.r.FirstChannel == 3).ToList();
                    if (a1.Count >= 20) images.AddRange(SwathGeo.MapChannels("amsu_a1", a1.Select(x => amsuT[x.i]).ToList(), Enumerable.Range(0, 13).Select(c => (IReadOnlyList<ushort[]>)a1.Select(x => x.r.Counts[c]).ToList()).ToList(), new[] { 12, 0 }, 10.0 / 3, t.Value.L1, t.Value.L2, outDir, log, 3));
                    if (a2.Count >= 20) images.AddRange(SwathGeo.MapChannels("amsu_a", a2.Select(x => amsuT[x.i]).ToList(), Enumerable.Range(0, 2).Select(c => (IReadOnlyList<ushort[]>)a2.Select(x => x.r.Counts[c]).ToList()).ToList(), new[] { 0, 1 }, 10.0 / 3, t.Value.L1, t.Value.L2, outDir, log));
                }
            }
            catch (Exception ex) { log?.Invoke("Mappa dei sondatori non riuscita: " + ex.Message); }
            images.AddRange(MetopAscat.Save(ascat, outDir, log)); ascatSink?.Invoke(ascat); ascatTimeSink?.Invoke(ascatT);
            try { if (tle?.Invoke() is { } st) images.AddRange(MetopAscat.Maps(ascat, ascatT, st.L1, st.L2, outDir, log)); } catch (Exception ex) { log?.Invoke("Mappa ASCAT non riuscita: " + ex.Message); }
            images.AddRange(MetopGome.Save(gome, outDir, log)); gomeSink?.Invoke(gome);
            MetopSem.Save(sem, outDir, log); semSink?.Invoke(sem);
            images.AddRange(MetopIasiImager.Save(iasi, outDir, log));
            images.AddRange(MetopIasi.Save(sounder, outDir, log)); iasiSink?.Invoke(sounder);
            try { if (tle?.Invoke() is { } it) images.AddRange(MetopIasi.Maps(sounder, it.L1, it.L2, outDir, log, new[] { 1000, 3000 })); } catch (Exception ex) { log?.Invoke("Mappa IASI non riuscita: " + ex.Message); }
            lineSink?.Invoke(raws);
            try { var t = tle?.Invoke(); if (t != null) { var maps = AvhrrGeo.Maps(raws, t.Value.L1, t.Value.L2, outDir, log); images.AddRange(maps); } } catch (Exception ex) { log?.Invoke("Mappa AVHRR non riuscita: " + ex.Message); }
            try { var cal = AvhrrCalibration.Process(raws, outDir, log, tle); images.AddRange(cal.Images); } catch (Exception ex) { log?.Invoke("Calibrazione AVHRR non riuscita: " + ex.Message); }
            log?.Invoke($"AHRPT: {nvc} VCDU ({string.Join(", ", perVc.OrderBy(k => k.Key).Select(k => $"VC{k.Key}:{k.Value}"))}), {npk} pacchetti, {nl} righe AVHRR, {images.Count} immagini");
            return new Result(nvc, npk, nl, images, new List<string>());
        }

        /// <summary>Contrast stretch of an 8-bit picture between its 1st and 99th percentile (raw AVHRR counts use a small part of the scale).</summary>
        private static void Stretch(byte[] img)
        {
            var hist = new int[256]; foreach (var b in img) hist[b]++; long acc = 0; int lo = 0, hi = 255; var n = img.Length;
            for (var i = 0; i < 256; i++) { acc += hist[i]; if (acc >= n * 0.01) { lo = i; break; } }
            acc = 0; for (var i = 255; i >= 0; i--) { acc += hist[i]; if (acc >= n * 0.01) { hi = i; break; } }
            if (hi - lo < 8) return; var k = 255.0 / (hi - lo);
            for (var i = 0; i < n; i++) img[i] = (byte)Math.Clamp((int)Math.Round((img[i] - lo) * k), 0, 255);
        }

        private sealed class VcState { public List<byte> Buf = new(); public int Last = -1; public bool Synced; }

        private static void Avhrr(byte[] pl, bool is3a, List<byte[]>[] lines, List<AvhrrLine> raws, int scid)
        {
            // video: 10-bit words from payload byte 14; pixel p of channel c at word 55 + 5 p + c
            int Word(int k) { var bit = k * 10; var by = 14 + (bit >> 3); var sh = bit & 7; var v = (pl[by] << 16) | (pl[by + 1] << 8) | pl[by + 2]; return (v >> (14 - sh)) & 0x3FF; }
            var rows = new byte[5][]; for (var c = 0; c < 5; c++) rows[c] = new byte[2048];
            for (var p = 0; p < 2048; p++) for (var c = 0; c < 5; c++) rows[c][p] = (byte)(Word(55 + 5 * p + c) >> 2);
            // raw counts with the calibration words (space view words 0-49, back scan 10305-10354, thermometers 10297-10299), CDS time in the packet header
            var raw = new AvhrrLine { Scid = scid, Day = (pl[0] << 8) | pl[1], Ms = ((long)pl[2] << 24) | ((long)pl[3] << 16) | ((long)pl[4] << 8) | pl[5], Is3A = is3a };
            raw.Earth = new ushort[5][]; for (var c = 0; c < 5; c++) { raw.Earth[c] = new ushort[2048]; for (var p = 0; p < 2048; p++) raw.Earth[c][p] = (ushort)Word(55 + 5 * p + c); }
            raw.Space = new ushort[5][]; raw.Bb = new ushort[5][]; for (var c = 0; c < 5; c++) { raw.Space[c] = new ushort[10]; raw.Bb[c] = new ushort[10]; for (var sm = 0; sm < 10; sm++) { raw.Space[c][sm] = (ushort)Word(5 * sm + c); raw.Bb[c][sm] = (ushort)Word(10305 + 5 * sm + c); } }
            for (var t = 0; t < 3; t++) raw.Prt[t] = Word(10297 + t);
            raws.Add(raw);
            lines[0].Add(rows[0]); lines[1].Add(rows[1]); lines[is3a ? 2 : 3].Add(rows[2]); lines[4].Add(rows[3]); lines[5].Add(rows[4]);
        }
    }
}
