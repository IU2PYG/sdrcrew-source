using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MERSI-2, the imager of FengYun-3D, from its AHRPT frames (1024-byte CADUs, virtual channel 3). Like VIRR it is a plain bit stream: the 882-byte data zones
    /// of consecutive frames concatenate. In it a 28-bit pattern (0x7FF8004) starts a line packet and a 48-bit pattern (0x55AA55AA55AA) a long header block
    /// (1 329 256 bits) that is skipped. A line packet holds a 10-bit number at bit 12 and 12-bit samples from bit 478 after it: numbers 0-239 are 250 m lines of
    /// 8192 pixels (channel = n / 40, detector = n % 40), 240-429 are 1 km lines of 2048 pixels (channel 7 + (n - 240) / 10, detector (n - 240) % 10).
    /// Layout as documented by SatDump's reader (facts only). Raw counts: no calibration, no bow-tie correction, no geolocation.
    /// </summary>
    public static class Fy3Mersi2
    {
        public const int Channels = 25, WideWidth = 8192, Width = 2048;
        private const ulong ScanSync = 0x7FF8004UL, ScanMask = 0xFFFFFFFUL, HeadSync = 0x55AA55AA55AAUL, HeadMask = 0xFFFFFFFFFFFFUL;
        private const int WideBits = 98856, NarrowBits = 25128, HeadBits = 1329256, MarkerAt = 12, DataAt = 59 * 8 + 6;

        public static bool Looks(string path)
        {
            if (!File.Exists(path)) return false;
            using var f = File.OpenRead(path);
            var b = new byte[1024];
            var stream = new List<byte>();
            for (var n = 0; n < 40000 && f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length; n++)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D || (b[5] & 0x3F) != 3) continue;
                for (var i = 14; i < 896; i++) stream.Add(b[i]);
            }
            if (stream.Count < 100000) return false;
            ulong reg = 0; var hits = 0;
            foreach (var by in stream)
                for (var k = 7; k >= 0; k--)
                {
                    reg = ((reg << 1) | (uint)((by >> k) & 1)) & ScanMask;
                    if (reg == ScanSync) hits++;
                }
            return hits >= 20;
        }

        private static IEnumerable<byte[]> Vcdus(string path, long[]? cursor = null)
        {
            using var f = new BufferedStream(File.OpenRead(path), 1 << 20);
            var b = new byte[1024];
            while (f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length)
            {
                if (cursor != null) cursor[0]++;
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D) continue;
                yield return b.AsSpan(4, 892).ToArray();
            }
        }

        /// <summary>The pictures as [channel][line][column], 12-bit counts; channels 1-6 have 40 lines per scan and 8192 columns, 7-25 have 10 lines and 2048.</summary>
        public static List<ushort[]>[] FromVcdus(IEnumerable<byte[]> vcdus, List<byte[]>? scanHeaders = null, long[]? cursor = null, List<long>? scanFrames = null)
        {
            var images = Enumerable.Range(0, Channels).Select(_ => new List<ushort[]>()).ToArray();
            var frame = new byte[WideBits / 8 + 8];
            var frameBits = 0; var active = false; var inHead = 0;
            var scan = -1;
            var reg = 0UL;
            var last = -1;

            void Close()
            {
                if (!active) return;
                active = false;
                if (frameBits < MarkerAt + 10) return;
                var marker = (frame[MarkerAt >> 3] << 8 | frame[(MarkerAt >> 3) + 1]) >> (16 - 10 - (MarkerAt & 7)) & 0x3FF;
                var wide = marker < 240;
                if (marker >= 430) return;
                if (marker == 0) { scan++; scanHeaders?.Add(frame.AsSpan(0, 60).ToArray()); }
                if (marker == 0 && scan >= 0) scanFrames?.Add(cursor?[0] ?? 0);
                if (scan < 0) return;
                var channel = wide ? marker / 40 : 6 + (marker - 240) / 10;
                var line = wide ? marker % 40 : (marker - 240) % 10;
                var lines = wide ? 40 : 10;
                var width = wide ? WideWidth : Width;
                var list = images[channel];
                while (list.Count < (scan + 1) * lines) list.Add(new ushort[width]);
                var row = list[scan * lines + line];
                var have = Math.Min(frameBits, wide ? WideBits : NarrowBits);
                for (var i = 0; i < width; i++)
                {
                    var bit = DataAt + 12 * i;
                    if (bit + 12 > have) break;
                    var at = bit >> 3;
                    var v = (frame[at] << 16) | (frame[at + 1] << 8) | frame[at + 2];
                    row[i] = (ushort)((v >> (12 - (bit & 7))) & 0xFFF);
                }
            }

            foreach (var v in vcdus)
            {
                if ((v[1] & 0x3F) != 3) continue;
                var count = (v[2] << 16) | (v[3] << 8) | v[4];
                var gap = last >= 0 ? (count - last - 1) & 0xFFFFFF : 0;
                last = count;
                if (gap is > 0 and < 200) { for (var g = 0; g < gap * 882 * 8; g++) PushBit(0); }
                for (var i = 10; i < 892; i++)
                    for (var k = 7; k >= 0; k--) PushBit((v[i] >> k) & 1);
            }
            Close();
            return images;

            void PushBit(int bit)
            {
                reg = (reg << 1) | (uint)bit;
                if (active)
                {
                    if (frameBits < frame.Length * 8) { if (bit != 0) frame[frameBits >> 3] |= (byte)(0x80 >> (frameBits & 7)); }
                    frameBits++;
                    if (frameBits == MarkerAt + 10)
                    {
                        var marker = (frame[MarkerAt >> 3] << 8 | frame[(MarkerAt >> 3) + 1]) >> (16 - 10 - (MarkerAt & 7)) & 0x3FF;
                        if (marker >= 240) { /* narrow frame: it ends sooner, but the next sync closes it anyway */ }
                    }
                }
                if (inHead > 0) { inHead--; return; }
                if ((reg & HeadMask) == HeadSync) { Close(); inHead = HeadBits - 1; return; }
                if ((reg & ScanMask) == ScanSync)
                {
                    Close();
                    Array.Clear(frame); frameBits = 0; active = true;
                }
            }
        }

        public static List<ushort[]>[] FromFile(string path, List<byte[]>? scanHeaders = null) => FromVcdus(Vcdus(path), scanHeaders);

        /// <summary>The pictures and, for every scan, the number of the 1024-byte frame of the file at which it was closed (a scan is closed when the next one starts, so a little after its own data).</summary>
        public static (List<ushort[]>[] Images, List<long> ScanFrames) FromFileWithFrames(string path)
        {
            var cursor = new long[1]; var frames = new List<long>();
            var images = FromVcdus(Vcdus(path, cursor), null, cursor, frames);
            return (images, frames);
        }

        /// <summary>Scan period of MERSI-2 (40 detector rows of 250 m, 10 of 1 km): 1.5 s.</summary>
        public const double ScanSeconds = 1.5;
        /// <summary>Half the swath in degrees from nadir for the 2048 views of the 1 km channels (about 2900 km on the ground).</summary>
        public const double HalfSwathDeg = 55.1;

        /// <summary>
        /// UTC of a time key of the FengYun-3D low rate instruments (two bytes of days, four of milliseconds, counted from 2000-01-01 12:00, the J2000 epoch). Checked by the coastline fit of the maps, which
        /// would be a day and a half off with any other origin.
        /// </summary>
        public static DateTime KeyUtc(ulong key) => new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddDays((double)(key >> 48)).AddMilliseconds((key >> 16) & 0xFFFFFFFF);

        /// <summary>
        /// Position of every scan on the 1.5 s grid of the scanner, from the frame of the file where it was found: scans are about the same number of frames apart, so a lost scan shows as a double gap and
        /// leaves a hole in the time instead of shifting every scan after it.
        /// </summary>
        public static int[] GridIndexes(IReadOnlyList<long> scanFrames)
        {
            var idx = new int[scanFrames.Count]; if (idx.Length < 2) return idx;
            var d = Enumerable.Range(1, idx.Length - 1).Select(i => scanFrames[i] - scanFrames[i - 1]).OrderBy(x => x).ToArray(); var per = Math.Max(1, d[d.Length / 2]);
            for (var i = 1; i < idx.Length; i++) idx[i] = idx[i - 1] + (int)Math.Max(1, Math.Round((double)(scanFrames[i] - scanFrames[i - 1]) / per));
            return idx;
        }

        /// <summary>
        /// The time window in which the first scan can lie. The MERSI-2 lines carry no public clock, and the clocks of the low rate instruments in the same file (MWTS-2) are delivered with a delay of
        /// minutes that varies along the file, so they only say roughly when the pass was: from a minute before the first to two minutes after the last time key.
        /// </summary>
        public static (DateTime From, DateTime To)? StartWindow(IReadOnlyList<(long Frame, ulong Key)> keys)
        {
            if (keys.Count < 3) return null;
            var t = keys.Select(k => KeyUtc(k.Key)).OrderBy(x => x).ToArray();
            if (t[^1] - t[0] > TimeSpan.FromMinutes(40)) return null;
            return (t[0].AddMinutes(-1), t[^1].AddMinutes(2));
        }

        /// <summary>
        /// When the first scan was taken, found from the coastline: for every start time of the window (and both sides of the track) the picture is laid on the Earth with the orbit and the coastline is
        /// compared with its brightness edges; the best fit wins. Returns null when no start stands out clearly (too little coast in the pass).
        /// </summary>
        public static (DateTime Start, double Score, double Median)? FitStart(IReadOnlyList<ushort[]> band, IReadOnlyList<int> grid, string tle1, string tle2, DateTime from, DateTime to, Action<string>? log = null, int firstScan = 0, int scanCount = int.MaxValue)
        {
            // a stretch of at most scanCount scans from firstScan: the start returned is that of the whole pass
            var n = Math.Min(scanCount, grid.Count - firstScan); var shift = grid[firstScan] * ScanSeconds; from = from.AddSeconds(shift); to = to.AddSeconds(shift);
            var g0 = grid[firstScan]; grid = Enumerable.Range(firstScan, n).Select(i => grid[i] - g0).ToArray(); band = band.Skip(firstScan * 10).Take(n * 10).ToList();
            var coast = SwathGeo.Coastlines(); if (coast.Count == 0 || grid.Count < 8) return null;
            // two rows of every scan and one view in 16 are enough for the coast
            const int Sub = 16; var views = (Width + Sub - 1) / Sub;
            var angles = Enumerable.Range(0, views).Select(k => (k * Sub - (Width - 1) / 2.0) * 2 * HalfSwathDeg / (Width - 1)).ToArray();
            var pick = new List<(int Scan, int Row)>(); for (var i = 0; i < grid.Count; i++) foreach (var r in new[] { 2, 7 }) if (i * 10 + r < band.Count) pick.Add((i, r));
            var rows = pick.Select(p => Enumerable.Range(0, views).Select(k => band[p.Scan * 10 + p.Row][k * Sub]).ToArray()).ToList();
            var img = SwathGeo.Stretch(rows); var flat = new byte[views * rows.Count]; Array.Copy(img, flat, flat.Length);
            double Score(DateTime start, bool flip)
            {
                var times = pick.Select(p => start.AddSeconds(grid[p.Scan] * ScanSeconds + (p.Row - 4.5) * ScanSeconds / 10)).ToList();
                var (lat, lon) = SwathGeo.Locate(times, tle1, tle2, angles, 0, flip);
                var g = SwathGeo.MakeGrid(lat, lon, 1200); if (g == null) return double.NaN;
                var (map, set) = SwathGeo.Rasterize(g, lat, lon, flat, views);
                return SwathGeo.CoastScore(g, map, set, coast);
            }
            var results = new List<(DateTime T, double S)>();
            for (var t = from; t <= to; t = t.AddSeconds(2)) { var s = Math.Max(Score(t, false), Score(t, true)); if (!double.IsNaN(s)) results.Add((t, s)); }
            if (results.Count < 20) return null;
            var top = results.OrderByDescending(r => r.S).First();
            // refine around the best one second at a time, then a quarter of a second
            var bestT = top.T; var bestS = top.S;
            foreach (var step in new[] { 0.5, 0.25 })
                for (var k = -4; k <= 4; k++) { var t = top.T.AddSeconds(k * step); var s = Math.Max(Score(t, false), Score(t, true)); if (!double.IsNaN(s) && s > bestS) { bestS = s; bestT = t; } }
            var med = results.Select(r => r.S).OrderBy(x => x).ToArray()[results.Count / 2];
            log?.Invoke($"MERSI-2: inizio della scansione dalla costa {bestT.AddSeconds(-shift):HH:mm:ss.f}, punteggio {bestS:0.00} contro {med:0.00} (mediana)");
            return (bestT.AddSeconds(-shift), bestS, med);
        }

        /// <summary>Maps (bands 8 and 24, 1 km) of the scans, placed with the TLE; one time per scan (scans lost on the way leave their place empty).</summary>
        public static IReadOnlyList<string> Maps(IReadOnlyList<DateTime> scanUtc, List<ushort[]>[] images, string tle1, string tle2, string outDir, Action<string>? log = null, double dtSeconds = 0)
        {
            var wanted = new[] { 7, 23 }.Where(c => images[c].Count >= scanUtc.Count * 10 - 10 && images[c].Count > 0).ToArray();
            if (wanted.Length == 0) return Array.Empty<string>();
            var rows = scanUtc.Count; var chans = Enumerable.Range(0, Channels).Select(c => (IReadOnlyList<ushort[]>)(wanted.Contains(c) ? images[c].Take(rows * 10).Concat(Enumerable.Range(0, Math.Max(0, rows * 10 - images[c].Count)).Select(_ => new ushort[Width])).ToList() : new List<ushort[]>())).ToList();
            var step = 2 * HalfSwathDeg / (Width - 1);
            return SwathGeo.MapChannels("mersi2", scanUtc, chans, wanted, step, tle1, tle2, outDir, log, firstChannel: 1, rowsPerScan: 10, rowSpacingSec: ScanSeconds / 10, dtSeconds: dtSeconds);
        }

        /// <summary>Maps of a file: the start time is looked for in the window the MWTS-2 clocks give (see <see cref="StartWindow"/>) and fitted on the coastline.</summary>
        public static IReadOnlyList<string> MapsOfFile(string path, List<ushort[]>[] images, IReadOnlyList<long> scanFrames, string tle1, string tle2, string outDir, Action<string>? log = null)
        {
            var window = StartWindow(Fy3dInstruments.Mwts2Keys(path));
            if (window == null) { log?.Invoke("MERSI-2: nessun orologio utilizzabile nel file, mappa non fatta"); return Array.Empty<string>(); }
            var grid = GridIndexes(scanFrames);
            if (SwathGeo.TleEpoch(tle1) is { } ep && Math.Abs((window.Value.From - ep).TotalDays) > SwathGeo.MaxTleAgeDays) { log?.Invoke($"MERSI-2: orbita (TLE del {ep:yyyy-MM-dd}) troppo lontana dal passaggio ({window.Value.From:yyyy-MM-dd}), mappa non fatta"); return Array.Empty<string>(); }
            // a long pass is fitted on a few stretches of 100 scans spread over it (the cost grows with the scans), the clearest one wins
            (DateTime Start, double Score, double Median)? fit = null; const int Chunk = 100;
            var starts = grid.Length <= Chunk ? new[] { 0 } : Enumerable.Range(0, Math.Min(5, grid.Length / Chunk)).Select(k => k * (grid.Length - Chunk) / Math.Max(1, Math.Min(5, grid.Length / Chunk) - 1)).Distinct().ToArray();
            foreach (var c0 in starts)
            {
                var f = FitStart(images[7], grid, tle1, tle2, window.Value.From, window.Value.To, log, c0, Chunk);
                if (f != null && (fit == null || f.Value.Score / f.Value.Median > fit.Value.Score / fit.Value.Median)) fit = f;
                if (fit != null && fit.Value.Score > 3 * fit.Value.Median) break;
            }
            if (fit == null || fit.Value.Score < 2.0 * fit.Value.Median) { log?.Invoke("MERSI-2: poca costa nel passaggio, ora della scansione non determinabile, mappa non fatta"); return Array.Empty<string>(); }
            var times = new List<DateTime>(); for (var i = 0; i < grid.Length; i++) times.Add(fit.Value.Start.AddSeconds(grid[i] * ScanSeconds));
            return Maps(times, images, tle1, tle2, outDir, log);
        }

        /// <summary>One PNG per channel (mersi2_1.png ... mersi2_25.png), and the maps when the orbit is known.</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null, Func<(string L1, string L2)?>? tle = null)
        {
            var (images, scanFrames) = FromFileWithFrames(path);
            var files = new List<string>();
            Directory.CreateDirectory(outDir);
            if (tle?.Invoke() is { } orbit)
            {
                try
                {
                    files.AddRange(MapsOfFile(path, images, scanFrames, orbit.L1, orbit.L2, outDir, log));
                }
                catch (Exception ex) { log?.Invoke("MERSI-2: mappa non riuscita: " + ex.Message); }
            }
            for (var c = 0; c < Channels; c++)
            {
                if (images[c].Count == 0 || !images[c].Any(r => r.AsSpan().IndexOfAnyExcept((ushort)0) >= 0)) continue;
                files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"mersi2_{c + 1}.png"), images[c], zeroIsMissing: true));
                images[c] = new List<ushort[]>();
            }
            log?.Invoke($"MERSI-2: {files.Count} bande (conteggi grezzi)");
            return files;
        }
    }
}
