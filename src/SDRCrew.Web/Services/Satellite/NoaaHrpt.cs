using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// NOAA POES HRPT (AVHRR/3, 1698/1707 MHz) from 10-bit words stored in little-endian 16-bit values (raw16): minor frames of 11 090 words that start with the six sync words 284 16F 35C 19D 20F 095
    /// (hex); word 7 = ID (bit 10: 1 = channel 3A), words 9-12 = binary day of the year (word 9 bits 1-9) and milliseconds of the UTC day (7 + 10 + 10 bits), words 18-20 = thermometer counts
    /// (all zero every fifth frame), 23-52 = ten internal-target samples of channels 3, 4, 5, 53-102 = ten space samples of channels 1-5, 751-10990 = 2048 pixels x 5 channels. Layout per the NOAA KLM
    /// User's Guide section 4.1. The pictures are calibrated by <see cref="AvhrrCalibration"/> (NOAA-19 coefficients) and geolocated by <see cref="AvhrrGeo"/>.
    /// </summary>
    public static class NoaaHrpt
    {
        private static readonly int[] SyncWords = { 0x284, 0x16F, 0x35C, 0x19D, 0x20F, 0x095 };
        public const int FrameWords = 11090;
        public sealed record Result(int Frames, IReadOnlyList<AvhrrLine> Lines, DateTime? Start, IReadOnlyList<string> Images);

        /// <summary>Reads the frames of a raw16 file (year only needed because the frame holds the day of the year); scid = NOAA satellite code used for the coefficients (119 = NOAA-19).</summary>
        public static List<AvhrrLine> ReadRaw16(string path, int year, int scid = 119)
        {
            var bytes = File.ReadAllBytes(path); var n0 = bytes.Length / 2; var w0 = new ushort[n0]; for (var i = 0; i < n0; i++) w0[i] = (ushort)((bytes[2 * i] | (bytes[2 * i + 1] << 8)) & 0x3FF);
            return ParseWords(w0, year, scid);
        }

        /// <summary>Minor frames out of a stream of 10-bit words (sync search with up to two wrong words, frame spacing 11 090 words).</summary>
        public static List<AvhrrLine> ParseWords(ushort[] w, int year, int scid = 119)
        {
            var n = w.Length;
            int Match(int p) { var c = 0; for (var k = 0; k < 6; k++) if (w[p + k] == SyncWords[k]) c++; return c; }
            var lines = new List<AvhrrLine>(); var pos = 0; var miss = 0;
            while (pos + FrameWords < n)
            {
                if (Match(pos) < 4)
                {
                    // search the next sync at any word offset
                    var found = -1; for (var p = pos + 1; p + FrameWords < n && p < pos + 4 * FrameWords; p++) if (w[p] == SyncWords[0] && Match(p) >= 5) { found = p; break; }
                    if (found < 0) { pos += FrameWords; if (++miss > 50) break; continue; } pos = found;
                }
                miss = 0; var f = pos; ushort W(int word1) => w[f + word1 - 1];
                var day = W(9) >> 1; var ms = ((long)(W(10) & 0x7F) << 20) | ((long)W(11) << 10) | W(12);
                if (day >= 1 && day <= 366 && ms < 86_400_000)
                {
                    var L = new AvhrrLine { Scid = scid, Is3A = (W(7) & 1) == 1, Utc = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day - 1).AddMilliseconds(ms) };
                    L.Earth = new ushort[5][]; for (var c = 0; c < 5; c++) { L.Earth[c] = new ushort[2048]; for (var p = 0; p < 2048; p++) L.Earth[c][p] = W(751 + 5 * p + c); }
                    L.Space = new ushort[5][]; L.Bb = new ushort[5][]; for (var c = 0; c < 5; c++) { L.Space[c] = new ushort[10]; L.Bb[c] = new ushort[10]; for (var s = 0; s < 10; s++) { L.Space[c][s] = W(53 + 5 * s + c); if (c >= 2) L.Bb[c][s] = W(23 + 3 * s + (c - 2)); } }
                    for (var t = 0; t < 3; t++) L.Prt[t] = W(18 + t);
                    lines.Add(L);
                }
                pos += FrameWords;
            }
            FixTimes(lines);
            return lines;
        }

        /// <summary>A few frames carry a corrupted time code. Starting from the first stretch of ten lines that follow each other at 1/6 s, every next line is trusted only if its time follows the
        /// previous trusted one by a whole number of 1/6 s (frames may have been lost); any other time is replaced by the previous one plus 1/6 s. The same is done backwards from the seed.</summary>
        public static void FixTimes(List<AvhrrLine> lines)
        {
            var n = lines.Count; if (n < 30) return; var t = lines.Select(l => l.Utc!.Value).ToArray(); const double Step = 1.0 / 6;
            bool Ok(double diff) { var k = Math.Round(diff / Step); return k >= 1 && k <= 600 && Math.Abs(diff / Step - k) < 0.05; }
            var seed = -1; for (var i = 0; i + 10 < n && seed < 0; i++) { var good = true; for (var k = 0; k < 10; k++) if (Math.Abs((t[i + k + 1] - t[i + k]).TotalSeconds - Step) > 0.01) { good = false; break; } if (good) seed = i; }
            if (seed < 0) return; var o = (DateTime[])t.Clone();
            for (var i = seed + 1; i < n; i++) { var d = (t[i] - o[i - 1]).TotalSeconds; o[i] = Ok(d) ? t[i] : o[i - 1].AddSeconds(Step); }
            for (var i = seed - 1; i >= 0; i--) { var d = (o[i + 1] - t[i]).TotalSeconds; o[i] = Ok(d) ? t[i] : o[i + 1].AddSeconds(-Step); }
            for (var i = 0; i < n; i++) lines[i].Utc = o[i];
        }

        /// <summary>Full chain with maps when a TLE is given (used by the bench tool).</summary>
        public static Result Decode(string path, int year, string outDir, Action<string>? log = null, Func<(string L1, string L2)?>? tle = null, double dtSeconds = 0)
        {
            return Finish(ReadRaw16(path, year), outDir, log, tle, dtSeconds);
        }

        /// <summary>A whole raw16 file: pictures, calibration and instruments (no maps: they need the orbital elements of the day).</summary>
        public static Result DecodeRaw16File(string path, string outDir, Action<string>? log = null, Func<int, (string L1, string L2)?>? tleByNorad = null)
        {
            var bytes = File.ReadAllBytes(path);
            var words = new ushort[bytes.Length / 2];
            for (var i = 0; i < words.Length; i++) words[i] = (ushort)((bytes[2 * i] | (bytes[2 * i + 1] << 8)) & 0x3FF);

            var date = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(path), @"(19[89]\d|20\d\d)[-_]?(0[1-9]|1[0-2])[-_]?(0[1-9]|[12]\d|3[01])");
            var year = date.Success ? int.Parse(date.Groups[1].Value) : File.GetLastWriteTimeUtc(path).Year;
            // spacecraft address in the ID word, by majority (single frames are often damaged): 15 is NOAA-19, the only one with its calibration coefficients here
            var votes = new int[16];
            for (var p = 0; p + FrameWords <= words.Length; p++)
                if (words[p] == SyncWords[0] && words[p + 1] == SyncWords[1] && words[p + 2] == SyncWords[2]) { votes[(words[p + 6] >> 3) & 15]++; p += FrameWords - 1; }
            var scid = votes[15] > 0 && votes[15] == votes.Max() ? 119 : votes[13] > 0 && votes[13] == votes.Max() ? 118 : 0;     // 13 = NOAA-18 (seen on a public recording)
            // only NOAA-19 is recognised from its address word (NORAD 33591); for the others there is no map. The TLE must be within 14 days of the pass, else the orbit would be wrong.
            var parsed = ParseWords(words, year, scid);
            Func<(string L1, string L2)?>? tle = null;
            if (scid is 119 or 118 && tleByNorad != null && parsed.Count > 20)
            {
                var mid = parsed[parsed.Count / 2].Utc;
                tle = () =>
                {
                    if (tleByNorad(scid == 119 ? 33591 : 28654) is not { } t) return null;
                    if (mid != null && SwathGeo.TleEpoch(t.L1) is { } ep && Math.Abs((mid.Value - ep).TotalDays) > SwathGeo.MaxTleAgeDays) { log?.Invoke($"{(scid == 119 ? "NOAA-19" : "NOAA-18")}: orbita (TLE del {ep:yyyy-MM-dd}) troppo lontana dalla data del passaggio ({mid:yyyy-MM-dd}), mappe non fatte"); return null; }
                    return t;
                };
            }
            return Finish(parsed, outDir, log, tle, words: words);
        }

        /// <summary>Pictures, calibration and maps from decoded lines (shared by the raw16 and the IQ entry points).</summary>
        public static Result Finish(List<AvhrrLine> lines, string outDir, Action<string>? log = null, Func<(string L1, string L2)?>? tle = null, double dtSeconds = 0, ushort[]? words = null)
        {
            Directory.CreateDirectory(outDir); var images = new List<string>(); if (lines.Count < 20) { log?.Invoke("NOAA HRPT: nessuna riga valida."); return new Result(lines.Count, lines, null, images); }
            var n = lines.Count; var start = lines[0].Utc;
            for (var c = 0; c < 5; c++)
            {
                var img = new byte[2048 * n]; for (var li = 0; li < n; li++) for (var p = 0; p < 2048; p++) img[li * 2048 + p] = (byte)(lines[li].Earth[c][p] >> 2);
                var hist = new int[256]; foreach (var b in img) hist[b]++; long acc = 0; int lo = 0, hi = 255; for (var i = 0; i < 256; i++) { acc += hist[i]; if (acc >= img.Length * 0.01) { lo = i; break; } } acc = 0; for (var i = 255; i >= 0; i--) { acc += hist[i]; if (acc >= img.Length * 0.01) { hi = i; break; } }
                if (hi - lo >= 8) for (var i = 0; i < img.Length; i++) img[i] = (byte)Math.Clamp((img[i] - lo) * 255 / (hi - lo), 0, 255);
                var png = Path.Combine(outDir, $"avhrr_ch{c + 1}.png"); PngWriter.Save(png, img, 2048, n, 1); images.Add(png);
            }
            log?.Invoke($"NOAA HRPT: {n} righe, da {start:yyyy-MM-dd HH:mm:ss} a {lines[^1].Utc:HH:mm:ss} UTC, {(lines[0].Is3A ? "canale 3A" : "canale 3B")}");
            try { images.AddRange(AvhrrCalibration.Process(lines, outDir, log).Images); } catch (Exception ex) { log?.Invoke("Calibrazione AVHRR non riuscita: " + ex.Message); }
            try { var t = tle?.Invoke(); if (t != null) images.AddRange(AvhrrGeo.Maps(lines, t.Value.L1, t.Value.L2, outDir, log, dtSeconds)); } catch (Exception ex) { log?.Invoke("Mappa AVHRR non riuscita: " + ex.Message); }
            if (words != null) try { var hirs = NoaaHirs.FromWordsTimed(words, start?.Year ?? DateTime.UtcNow.Year); images.AddRange(NoaaHirs.Save(hirs, outDir, log)); if (tle?.Invoke() is { } ht) images.AddRange(NoaaHirs.Maps(hirs, ht.L1, ht.L2, outDir, log)); } catch (Exception ex) { log?.Invoke("HIRS non riuscito: " + ex.Message); }
            var sc = lines.GroupBy(l => l.Scid).OrderByDescending(g => g.Count()).First().Key;
            if (words != null && sc is 119 or 118) try { var aset = sc == 118 ? AmsuCalibration.Noaa18 : null; images.AddRange(AmsuCalibration.SaveNoaa19A2(words, outDir, log, aset)); images.AddRange(AmsuCalibration.SaveNoaa19A1(words, outDir, log, aset)); } catch (Exception ex) { log?.Invoke("Calibrazione AMSU-A non riuscita: " + ex.Message); }
            if (words != null && sc is 119 or 118) try { images.AddRange(NoaaHirsCalibration.Save(NoaaHirsCalibration.Lines(NoaaHirs.InstrumentFramesTimed(words, 1), start?.Year ?? DateTime.UtcNow.Year), outDir, log, sc == 118 ? NoaaHirsCalibration.Noaa18 : null, tle?.Invoke())); } catch (Exception ex) { log?.Invoke("Calibrazione HIRS non riuscita: " + ex.Message); }
            if (words != null && sc is 119 or 118) try { images.AddRange(MhsCalibration.Save(NoaaMhs.PacketsTimed(words, start?.Year ?? DateTime.UtcNow.Year), outDir, log, sc == 118 ? MhsCalibration.Noaa18 : null, sc == 118 ? "MHS NOAA-18" : "MHS")); } catch (Exception ex) { log?.Invoke("Calibrazione MHS non riuscita: " + ex.Message); }
            if (words != null) try { images.AddRange(MetopAmsuA.Save(NoaaAmsuA.FromWords(words), outDir, log)); if (tle?.Invoke() is { } at) images.AddRange(NoaaAmsuA.Maps(NoaaAmsuA.FromWordsTimed(words, start?.Year ?? DateTime.UtcNow.Year), at.L1, at.L2, outDir, log)); } catch (Exception ex) { log?.Invoke("AMSU-A non riuscito: " + ex.Message); }
            if (words != null) try { images.AddRange(MetopMhs.Save(NoaaMhs.FromWords(words), outDir, log)); if (tle?.Invoke() is { } mt) images.AddRange(NoaaMhs.Maps(NoaaMhs.FromWordsTimed(words, start?.Year ?? DateTime.UtcNow.Year), mt.L1, mt.L2, outDir, log)); } catch (Exception ex) { log?.Invoke("MHS non riuscito: " + ex.Message); }
            if (words != null) try { NoaaSem.Save(NoaaSem.FromWords(words), outDir, log); } catch (Exception ex) { log?.Invoke("SEM non riuscito: " + ex.Message); }
            return new Result(n, lines, start, images);
        }
    }
}
