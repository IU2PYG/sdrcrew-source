using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MTVZA-GY, the microwave scanner/sounder of the Meteor-M satellites, from the HRPT frames: 8 bytes at offsets 14, 270, 526 and 782 of every 1024-byte
    /// frame make a stream of 248-byte blocks starting with 38 FB 45 6A. Byte 4 is the place in the scan (2..26 carry data), byte 5 is FF; samples are
    /// big-endian 16-bit words offset by 32768, from byte 8 and from byte 128. A scan has 200 samples of 30 channels. Layout as documented by SatDump's reader.
    /// Verified on a public Meteor-M2-3 recording: the first 100 samples of all 126 scans and 30 channels are identical to the Sat Archive's reference pictures,
    /// which hold only those (the second hundred is overwritten there by the next scan), so the second half is not checked. Raw counts only.
    /// </summary>
    public static class MeteorMtvza
    {
        public const int Channels = 30, Width = 200, BlockBytes = 248;

        /// <summary>One scan as [channel][sample].</summary>
        public static List<ushort[][]> Scans(IEnumerable<byte[]> frames) => ScansWithFrames(frames).Select(x => x.Scan).ToList();

        /// <summary>The scans, each with the number of the frame (0-based, in the order given) that completed it.</summary>
        public static List<(ushort[][] Scan, int Frame)> ScansWithFrames(IEnumerable<byte[]> frames)
        {
            var stream = new List<byte>();
            foreach (var f in frames)
                for (var k = 0; k < 4; k++)
                    for (var i = 0; i < 8; i++) stream.Add(f[14 + 256 * k + i]);

            var scans = new List<(ushort[][] Scan, int Frame)>();
            var scan = NewScan();
            for (var p = 0; p + BlockBytes <= stream.Count;)
            {
                if (stream[p] != 0x38 || stream[p + 1] != 0xFB || stream[p + 2] != 0x45 || stream[p + 3] != 0x6A) { p++; continue; }
                int place = stream[p + 4];
                if (stream[p + 5] == 0xFF && place is >= 2 and <= 26)
                {
                    var at = (place - 2) * 8;
                    // 5 channels with one sample every four, 2 with four, 23 with two
                    Put(scan, stream, p, at, first: 0, offset: 0, count: 5, perBlock: 1);
                    Put(scan, stream, p, at, first: 5, offset: 5, count: 2, perBlock: 4);
                    Put(scan, stream, p, at, first: 7, offset: 13, count: 23, perBlock: 2);
                    if (place == 26) { scans.Add((scan, p / 32)); scan = NewScan(); }
                }
                p += BlockBytes;
            }
            return scans;
        }

        private static ushort[][] NewScan() => Enumerable.Range(0, Channels).Select(_ => new ushort[Width]).ToArray();

        private static void Put(ushort[][] scan, List<byte> s, int p, int at, int first, int offset, int count, int perBlock)
        {
            for (var c = 0; c < count; c++)
                for (var i = 0; i < 4; i++)
                {
                    var sample = c * perBlock + offset + (perBlock == 2 ? i / 2 : perBlock == 4 ? i : 0);
                    for (var half = 0; half < 2; half++)
                    {
                        var b = p + (half == 0 ? 8 : 128) + 2 * sample;
                        scan[first + c][at + 4 * half + i] = (ushort)(((s[b] << 8) | s[b + 1]) - 32768);
                    }
                }
        }

        /// <summary>One PNG per channel (mtvza_01.png ... mtvza_30.png).</summary>
        public static IReadOnlyList<string> Save(IReadOnlyList<ushort[][]> scans, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            if (scans.Count < 8) return files;
            for (var c = 0; c < Channels; c++)
                files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"mtvza_{c + 1:00}.png"), scans.Select(s => s[c]).ToList(), zeroIsMissing: true));
            log?.Invoke($"MTVZA: {scans.Count} scansioni, {Channels} canali (conteggi grezzi)");
            return files;
        }

        public const double FramesPerSecond = 665400.0 / 8192, ScanSeconds = 2.512;
        /// <summary>Angle of the conical scan from nadir (degrees: 65 degrees incidence on the ground from a 830 km orbit) and the half width of the Earth view in azimuth (found on the coast).</summary>
        public static double NadirDeg = 53.3, HalfAzimuthDeg = 55, TimeOffsetSeconds = 0;

        /// <summary>
        /// UTC of every scan. The frames carry no date and the MSU-MR clock is Moscow time with glitches: the day comes from the caller (<paramref name="day"/>) and the time of day from the
        /// median of the lines' clocks against their frame number (frames come at 81.2 per second), minus three hours.
        /// </summary>
        public static List<DateTime> Times(IReadOnlyList<(ushort[][] Scan, int Frame)> scans, IReadOnlyList<MeteorHrpt.Line> lines, DateTime day)
        {
            if (MeteorMsuMap.ClockOffset(lines) is not { } off) return new List<DateTime>();
            var d0 = DateTime.SpecifyKind(day.Date, DateTimeKind.Utc); return scans.Select(s => d0.AddSeconds(off(s.Frame) - 3 * 3600 + s.Frame / FramesPerSecond)).ToList();
        }

        /// <summary>
        /// Maps of some channels (mappa_mtvza_NN.png). The 200 samples of a scan are equal steps of azimuth across the Earth view of a conical scan; the half width, the scan time
        /// offset and the side are taken from the coast (<see cref="SwathGeo"/>), because no document with the geometry could be read.
        /// </summary>
        public static IReadOnlyList<string> Maps(IReadOnlyList<(ushort[][] Scan, int Frame)> scans, IReadOnlyList<DateTime> times, string tle1, string tle2, string outDir, Action<string>? log = null, int[]? channels = null, bool search = true)
        {
            var files = new List<string>(); channels ??= new[] { 16, 12, 7 };
            if (scans.Count < 20 || times.Count != scans.Count) return files;
            if (SwathGeo.TleEpoch(tle1) is { } ep && Math.Abs((times[times.Count / 2] - ep).TotalDays) > SwathGeo.MaxTleAgeDays) { log?.Invoke("MTVZA: orbita troppo lontana dal passaggio, mappa non fatta"); return files; }
            var coast = SwathGeo.Coastlines(); if (coast.Count == 0) return files;
            Directory.CreateDirectory(outDir);
            var nadir = Enumerable.Repeat(NadirDeg, Width).ToArray();
            (double[][] Lat, double[][] Lon) Place(double half, double dt, int side)
            {
                var az = Enumerable.Range(0, Width).Select(i => side * (i - (Width - 1) / 2.0) * 2 * half / (Width - 1)).ToArray();
                return SwathGeo.Locate(times, tle1, tle2, nadir, dt, false, null, az);
            }
            if (search)
            {
                var img = SwathGeo.Stretch(scans.Select(s => s.Scan[channels[0]]).ToList()); (double Score, double Half, double Dt, int Side)? best = null;
                foreach (var half in new[] { 30.0, 35, 40, 45, 50 })
                    foreach (var dt in new[] { -2.0, 0, 2, 3, 4, 5, 6, 7, 8, 10 })
                        foreach (var side in new[] { 1, -1 })
                        {
                            var (lat, lon) = Place(half, dt, side); var g = SwathGeo.MakeGrid(lat, lon, 1200); if (g == null) continue;
                            var (map, set) = SwathGeo.Rasterize(g, lat, lon, img, Width); var sc = SwathGeo.CoastScore(g, map, set, coast);
                            if (!double.IsNaN(sc) && (best == null || sc > best.Value.Score)) best = (sc, half, dt, side);
                        }
                if (best == null) { log?.Invoke("MTVZA: poca costa nel passaggio, mappa non fatta"); return files; }
                HalfAzimuthDeg = best.Value.Half; TimeOffsetSeconds = best.Value.Dt; Side = best.Value.Side; LastScore = best.Value.Score;
                log?.Invoke($"MTVZA: semi-ampiezza {HalfAzimuthDeg:0}°, ritardo {TimeOffsetSeconds:0.0} s, lato {(Side > 0 ? "normale" : "specchiato")}, punteggio {best.Value.Score:0.00}");
            }
            var (la, lo) = Place(HalfAzimuthDeg, TimeOffsetSeconds, Side);
            foreach (var c in channels)
            {
                var m = SwathGeo.ProjectLocated(la, lo, SwathGeo.Stretch(scans.Select(s => s.Scan[c]).ToList()), Width, Path.Combine(outDir, $"mappa_mtvza_{c + 1:00}.png"));
                if (m != null) { files.Add(m.Png); log?.Invoke($"Mappa MTVZA canale {c + 1}: lat {m.LatMin:0.0}..{m.LatMax:0.0}, lon {m.LonMin:0.0}..{m.LonMax:0.0}"); }
            }
            return files;
        }

        public static int Side = 1;
        /// <summary>Coast score of the last search (used to pick between two candidate spacecraft).</summary>
        public static double LastScore = double.NaN;

        /// <summary>
        /// Maps for a Meteor-M HRPT file. The pass day comes from the file name (yyyy-mm-dd or yyyymmdd) or else from the file's date; the spacecraft from the name (M2-3 / M2-4)
        /// or else both are tried and the one whose orbit fits the coast better is kept.
        /// </summary>
        public static IReadOnlyList<string> MapsForFile(string path, IReadOnlyList<(ushort[][] Scan, int Frame)> scans, IReadOnlyList<MeteorHrpt.Line> lines, string outDir,
            Func<int, (string L1, string L2)?> tleByNorad, Action<string>? log = null)
        {
            var name = path.Replace('\\', '/');
            var m = System.Text.RegularExpressions.Regex.Match(name, @"(20\d\d)[-_]?(0[1-9]|1[0-2])[-_]?(0[1-9]|[12]\d|3[01])");
            var day = m.Success ? new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), 0, 0, 0, DateTimeKind.Utc) : File.GetLastWriteTimeUtc(path).Date;
            var times = Times(scans, lines, day);
            if (times.Count == 0) return new List<string>();
            log?.Invoke($"MTVZA: giorno del passaggio {day:yyyy-MM-dd} ({(m.Success ? "dal nome del file" : "dalla data del file")})");
            var cand = System.Text.RegularExpressions.Regex.IsMatch(name, @"M2[-_ ]?3", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? new[] { 57166 }
                : System.Text.RegularExpressions.Regex.IsMatch(name, @"M2[-_ ]?4", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? new[] { 59051 } : new[] { 57166, 59051 };
            string? bestDir = null; var bestScore = double.NegativeInfinity; IReadOnlyList<string> bestFiles = new List<string>();
            foreach (var n in cand)
            {
                if (tleByNorad(n) is not { } t) continue;
                var dir = Path.Combine(outDir, "mtvza_" + n); LastScore = double.NaN;
                var f = Maps(scans, times, t.L1, t.L2, dir, log);
                if (f.Count > 0 && !double.IsNaN(LastScore) && LastScore > bestScore) { bestScore = LastScore; bestDir = dir; bestFiles = f; }
            }
            if (bestDir == null) return new List<string>();
            var res = new List<string>();
            foreach (var f in bestFiles) { var dst = Path.Combine(outDir, Path.GetFileName(f)); File.Move(f, dst, true); res.Add(dst); }
            foreach (var n in cand) { var d = Path.Combine(outDir, "mtvza_" + n); try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { } }
            return res;
        }
    }
}
