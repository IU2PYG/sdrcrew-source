using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Maps of the Meteor-M MSU-MR HRPT picture. The time of every line comes from the instrument clock (Moscow time, median over the pass so that glitches do not count) plus its
    /// position in the stream; the day from the file name or date. The half width of the scan, a small time offset and the sideways tilt of the satellite are taken from the coast (the direction of the scan is fixed), and a map is only made with an
    /// orbit (TLE) close to the day of the pass.
    /// </summary>
    public static class MeteorMsuMap
    {
        private const double FramesPerSecond = 665_400.0 / (MeteorHrpt.FrameBytes * 8);
        public sealed record Fit(int Norad, double HalfDeg, double Dt, bool Flip, double Score, double RollDeg = 0);

        /// <summary>
        /// Moscow time of day (seconds) minus position in the stream, around a given frame: constant while no frame is lost, a step after a gap. The running median over the neighbouring
        /// lines follows the steps and drops the clock glitches. Null when the clock is unreadable.
        /// </summary>
        public static Func<int, double>? ClockOffset(IReadOnlyList<MeteorHrpt.Line> lines)
        {
            var good = lines.Where(l => l.Hour < 24 && l.Minute < 60 && l.Second < 60).Select(l => (l.Frame, Off: l.Hour * 3600 + l.Minute * 60 + l.Second + l.Fraction - l.Frame / FramesPerSecond)).ToArray();
            if (good.Length < 20) return null;
            var frames = good.Select(g => g.Frame).ToArray();
            return frame =>
            {
                var i = Array.BinarySearch(frames, frame); if (i < 0) i = ~i;
                var from = Math.Clamp(i - 25, 0, Math.Max(0, good.Length - 51));
                var near = good.Skip(from).Take(51).Select(g => g.Off).OrderBy(v => v).ToArray();
                return near[near.Length / 2];
            };
        }

        public static List<DateTime> Times(IReadOnlyList<MeteorHrpt.Line> lines, DateTime day)
        {
            if (ClockOffset(lines) is not { } off) return new List<DateTime>();
            var d0 = DateTime.SpecifyKind(day.Date, DateTimeKind.Utc);
            return lines.Select(l => d0.AddSeconds(off(l.Frame) - 3 * 3600 + l.Frame / FramesPerSecond)).ToList();
        }

        private static double[] Scan(double half, int step, int pixels, double roll) => Enumerable.Range(0, (pixels - 1) / step + 1).Select(i => roll + (i * step - (pixels - 1) / 2.0) * 2 * half / (pixels - 1)).ToArray();

        /// <summary>Scan geometry that puts the coast best on the picture (null when there is too little coast to tell).</summary>
        public static Fit? Search(IReadOnlyList<DateTime> times, byte[] image, int width, int norad, string tle1, string tle2)
        {
            var coast = SwathGeo.Coastlines(); if (coast.Count == 0) return null;
            const int Step = 4;
            var columns = (width - 1) / Step + 1; var rows = (times.Count - 1) / Step + 1;
            var small = new byte[columns * rows]; var t = new List<DateTime>(rows);
            for (var r = 0; r < rows; r++) { t.Add(times[r * Step]); for (var x = 0; x < columns; x++) small[r * columns + x] = image[r * Step * width + x * Step]; }
            // the direction of the scan belongs to the instrument (seen on HRPT and LRPT recordings): leaving it to the coast let a wrong time with a mirrored picture win
            const bool side = true;
            double Score(double half, double dt, double roll)
            {
                var (lat, lon) = SwathGeo.Locate(t, tle1, tle2, Scan(half, Step, width, roll), dt, side);
                var g = SwathGeo.MakeGrid(lat, lon, 1200); if (g == null) return double.NaN;
                var (map, set) = SwathGeo.Rasterize(g, lat, lon, small, columns);
                return SwathGeo.CoastScore(g, map, set, coast);
            }
            Fit? best = null;
            void Try(double half, double dt, double roll) { var s = Score(half, dt, roll); if (!double.IsNaN(s) && (best == null || s > best.Score)) best = new Fit(norad, half, dt, side, s, roll); }
            // the satellite does not always look where its orbit says: M2-3 is tilted sideways by some degrees, so the roll is looked for first
            for (var roll = -10.0; roll <= 10.0; roll += 2) Try(55, 0, roll);
            if (best == null) return null;
            for (var dt = -12.0; dt <= 12.0; dt += 2) Try(55, dt, best.RollDeg);
            for (var dt = best.Dt - 1; dt <= best.Dt + 1; dt += 0.5) Try(55, dt, best.RollDeg);
            for (var roll = best.RollDeg - 1.5; roll <= best.RollDeg + 1.5; roll += 0.5) Try(55, best.Dt, roll);
            for (var half = 54.0; half <= 56.0; half += 0.5) Try(half, best.Dt, best.RollDeg);
            for (var dt = best.Dt - 0.6; dt <= best.Dt + 0.6; dt += 0.3) Try(best.HalfDeg, dt, best.RollDeg);
            return best;
        }

        private static DateTime DayOf(string path)
        {
            var m = System.Text.RegularExpressions.Regex.Match(path, @"(20\d\d)[-_]?(0[1-9]|1[0-2])[-_]?(0[1-9]|[12]\d|3[01])");
            return m.Success ? new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), 0, 0, 0, DateTimeKind.Utc) : File.GetLastWriteTimeUtc(path).Date;
        }

        /// <summary>Writes mappa_meteor_msumr_chN.png for the HRPT channels that carry a picture. Returns the files.</summary>
        public static IReadOnlyList<string> MapsForFile(string path, IReadOnlyList<MeteorHrpt.Line> lines, string outDir, Func<int, (string L1, string L2)?> tleByNorad, Action<string>? log = null)
        {
            if (lines.Count < 100) return new List<string>();
            var day = DayOf(path.Replace('\\', '/'));
            var times = Times(lines, day); if (times.Count == 0) return new List<string>();
            var channels = Enumerable.Range(0, 6).Where(c => lines.Count(l => l.Channels[c].Any(v => v > 0)) >= lines.Count / 2)          // channels not transmitted are left out
                .Select(c => ($"ch{c + 1}", SwathGeo.Stretch(lines.Select(l => l.Channels[c]).ToList()))).ToList();
            channels.AddRange(MeteorMsuCalibration.Pictures(lines, log));
            var visible = SwathGeo.Stretch(lines.Select(l => l.Channels[1]).ToList());
            return Make(path, day, new[] { times }, channels, visible, MeteorHrpt.Pixels, outDir, "msumr", tleByNorad, log);
        }

        /// <summary>The same for the LRPT picture (APID 64..69 = channels 1..6): mappa_meteor_lrpt_chN.png.</summary>
        public static IReadOnlyList<string> MapsForLrpt(string path, LrptImage image, string outDir, Func<int, (string L1, string L2)?> tleByNorad, Action<string>? log = null)
        {
            var found = image.Apids.Where(a => a >= 64 && a <= 69).OrderBy(a => a).Select(a => (Apid: a, Picture: image.Channel(a))).Where(x => x.Picture != null).ToList();
            if (found.Count == 0 || image.FirstStripMs < 0) return new List<string>();
            var height = found.Max(x => x.Picture!.Value.height); if (height < 100) return new List<string>();
            var day = DayOf(path.Replace('\\', '/'));
            // the packet clock was seen both as UTC and as Moscow time: the one that puts the coast on the picture is used
            var times = new[] { 0, -3 }.Select(hours => Enumerable.Range(0, height).Select(r => day.AddSeconds(image.FirstStripMs / 1000.0 + hours * 3600 + r * LrptImage.StripMilliseconds / 8000.0)).ToList()).ToArray();
            var channels = found.Select(x => { var px = new byte[LrptImage.Width * height]; Buffer.BlockCopy(x.Picture!.Value.pixels, 0, px, 0, x.Picture.Value.pixels.Length); return ($"ch{x.Apid - 63}", px); }).ToList();
            var visible = channels.FirstOrDefault(c => c.Item1 == "ch2").Item2 ?? channels[0].Item2;
            return Make(path, day, times, channels, visible, LrptImage.Width, outDir, "lrpt", tleByNorad, log);
        }

        private static IReadOnlyList<string> Make(string path, DateTime day, IReadOnlyList<List<DateTime>> clocks, List<(string Name, byte[] Image)> channels, byte[] visible, int width, string outDir, string kind,
            Func<int, (string L1, string L2)?> tleByNorad, Action<string>? log)
        {
            var files = new List<string>(); var name = path.Replace('\\', '/');
            var cand = System.Text.RegularExpressions.Regex.IsMatch(name, @"M2[-_ ]?3", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? new[] { 57166 }
                : System.Text.RegularExpressions.Regex.IsMatch(name, @"M2[-_ ]?4", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? new[] { 59051 } : new[] { 57166, 59051 };
            Fit? best = null; (string L1, string L2) orbit = default; var times = clocks[0];
            foreach (var n in cand)
            {
                if (tleByNorad(n) is not { } t) continue;
                if (SwathGeo.TleEpoch(t.L1) is { } ep && Math.Abs((clocks[0][clocks[0].Count / 2] - ep).TotalDays) > SwathGeo.MaxTleAgeDays)
                { log?.Invoke($"MSU-MR: orbita (TLE del {ep:yyyy-MM-dd}) troppo lontana dalla data del passaggio ({day:yyyy-MM-dd}), mappa non fatta"); continue; }
                foreach (var clock in clocks)
                {
                    var fit = Search(clock, visible, width, n, t.L1, t.L2);
                    if (fit != null && (best == null || fit.Score > best.Score)) { best = fit; orbit = t; times = clock; }
                }
            }
            if (best == null) return files;
            log?.Invoke($"MSU-MR: passaggio dalle {times[0]:HH:mm} UTC, giorno {day:yyyy-MM-dd}, satellite {best.Norad}, scansione ±{best.HalfDeg:0.0} gradi, correzione {best.Dt:+0.0;-0.0;0} s, inclinazione {best.RollDeg:+0.0;-0.0;0} gradi, costa {best.Score:0.00}");
            Directory.CreateDirectory(outDir);
            var (lat, lon) = SwathGeo.Locate(times, orbit.L1, orbit.L2, Scan(best.HalfDeg, 1, width, best.RollDeg), best.Dt, best.Flip);
            // lines lost in reception: do not stretch the picture across the hole
            for (var i = 1; i < times.Count; i++) if ((times[i] - times[i - 1]).TotalSeconds > 2) Array.Fill(lat[i - 1], double.NaN);
            // every channel is put on the grid once; the colour composites are made from those maps
            var grid = SwathGeo.MakeGrid(lat, lon, 2400); if (grid == null) return files;
            // for the composites: the same positions, every 16th column
            var columns = Enumerable.Range(0, width / 16 + 1).Select(i => Math.Min(width - 1, i * 16)).Distinct().ToArray();
            GeoRef.FromPass(width, columns, lat.Select(r => columns.Select(c => r[c]).ToArray()).ToArray(), lon.Select(r => columns.Select(c => r[c]).ToArray()).ToArray(), times)
                .Save(outDir, "scena_msu_mr");
            var maps = new Dictionary<string, byte[]>();
            void Save(string label, byte[] rgb) { var path = Path.Combine(outDir, $"mappa_meteor_{kind}_{label}.png"); SwathGeo.SaveMap(grid, rgb, path); files.Add(path); }
            foreach (var (channel, image) in channels)
            {
                var map = maps[channel] = SwathGeo.Rasterize(grid, lat, lon, image, width).Map;
                var rgb = new byte[map.Length * 3]; for (var i = 0; i < map.Length; i++) rgb[3 * i] = rgb[3 * i + 1] = rgb[3 * i + 2] = map[i];
                Save(channel, rgb);
            }
            foreach (var preset in ColorComposites.MsuMr.Where(p => p.Id is "221" or "321" or "124" or "125"))
                if (ColorComposites.Build(preset, maps, grid.Width, grid.Height) is { } colour) Save("rgb_" + preset.Id, colour);
            return files;
        }
    }
}
