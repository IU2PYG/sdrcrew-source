using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using One_Sgp4;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Geolocation and map projection for any cross-track scanner whose lines are a fixed number of views at fixed scan angles (the microwave sounders MHS, AMSU-A, ATMS, the
    /// scanners of the FY-3 and MODIS/VIIRS class, ...). Same geometry as <see cref="AvhrrGeo"/>: UTC of the line, satellite position and velocity from SGP4 and a TLE, the ray in the
    /// (along-track, cross-track, nadir) frame at the scan angle of every view, intersection with the WGS84 ellipsoid, rotation by the Greenwich sidereal angle. The picture is written
    /// onto an equirectangular grid by filling the quadrilaterals between neighbouring views of neighbouring lines, so low resolution sounders have no gaps. The side of the track on which
    /// view 0 lies is not assumed: <see cref="PickFlip"/> tries both and keeps the one whose coastline fits the brightness edges of the picture.
    /// </summary>
    public static class SwathGeo
    {
        /// <summary>How far from the pass the epoch of a TLE may be before a map is refused (days); a test harness may widen it to check the geometry with an old TLE.</summary>
        public static double MaxTleAgeDays = 14;

        private const double A = 6378.137, F = 1 / 298.257223563, B = A * (1 - F), E2 = F * (2 - F);

        /// <summary>Scan angles (degrees from nadir) of <paramref name="views"/> views spaced <paramref name="stepDeg"/> apart and centred on nadir.</summary>
        public static double[] Angles(int views, double stepDeg) => Enumerable.Range(0, views).Select(i => (i - (views - 1) / 2.0) * stepDeg).ToArray();

        /// <summary>Latitude and longitude [line][view] in degrees (NaN when the ray misses the Earth). <paramref name="flip"/> mirrors the scan across the track.</summary>
        public static (double[][] Lat, double[][] Lon) Locate(IReadOnlyList<DateTime> utc, string tle1, string tle2, double[] anglesDeg, double dtSeconds = 0, bool flip = false, double[]? viewDt = null, double[]? azimuthDeg = null)
        {
            var tle = ParserTLE.parseTle(tle1, tle2, "SAT");
            var lat = new double[utc.Count][]; var lon = new double[utc.Count][];
            for (var li = 0; li < utc.Count; li++)
            {
                var t0 = utc[li].AddSeconds(dtSeconds);
                // a scanner whose mirror takes a good part of a second to sweep the swath (VIIRS): the satellite moves while the views are taken, so each view has its own time
                const int Chunk = 40; var states = viewDt == null ? 1 : (anglesDeg.Length + Chunk - 1) / Chunk;     // one SGP4 state per run of views, not per view
                for (var ks = 0; ks < states; ks++)
                {
                if (viewDt != null) t0 = utc[li].AddSeconds(dtSeconds + viewDt[Math.Min(anglesDeg.Length - 1, ks * Chunk + Chunk / 2)]);
                var d = SatFunctions.getSatPositionAtTime(tle, new EpochTime(t0), Sgp4.wgsConstant.WGS_84);
                double rx = d.getX(), ry = d.getY(), rz = d.getZ(), vx = d.getXDot(), vy = d.getYDot(), vz = d.getZDot();
                var rn = Math.Sqrt(rx * rx + ry * ry + rz * rz); double nx = -rx / rn, ny = -ry / rn, nz = -rz / rn;
                var vdn = vx * nx + vy * ny + vz * nz; double ax = vx - vdn * nx, ay = vy - vdn * ny, az = vz - vdn * nz; var an = Math.Sqrt(ax * ax + ay * ay + az * az); ax /= an; ay /= an; az /= an;
                double cx = ny * az - nz * ay, cy = nz * ax - nx * az, cz = nx * ay - ny * ax;       // right = nadir x along-track
                var g = AvhrrGeo.Gmst(t0); var cg = Math.Cos(g); var sg = Math.Sin(g);
                if (ks == 0) { lat[li] = new double[anglesDeg.Length]; lon[li] = new double[anglesDeg.Length]; }
                for (var k = viewDt == null ? 0 : ks * Chunk; k < (viewDt == null ? anglesDeg.Length : Math.Min(anglesDeg.Length, (ks + 1) * Chunk)); k++)
                {
                    var th = anglesDeg[k] * Math.PI / 180 * (flip && azimuthDeg == null ? -1 : 1); double ct = Math.Cos(th), st = Math.Sin(th);
                    double sa = 0, ca = 1; if (azimuthDeg != null) { var ph = azimuthDeg[k] * Math.PI / 180 * (flip ? -1 : 1); sa = Math.Sin(ph); ca = Math.Cos(ph); }
                    // azimuthDeg given: anglesDeg are angles from nadir and the look direction turns by the azimuth from the flight direction towards the right; otherwise the ray is in the cross-track plane
                    double dx, dy, dz; if (azimuthDeg == null) { dx = ct * nx + st * cx; dy = ct * ny + st * cy; dz = ct * nz + st * cz; } else { dx = ct * nx + st * (ca * ax + sa * cx); dy = ct * ny + st * (ca * ay + sa * cy); dz = ct * nz + st * (ca * az + sa * cz); }
                    double qa = (dx * dx + dy * dy) / (A * A) + dz * dz / (B * B), qb = 2 * ((rx * dx + ry * dy) / (A * A) + rz * dz / (B * B)), qc = (rx * rx + ry * ry) / (A * A) + rz * rz / (B * B) - 1;
                    var disc = qb * qb - 4 * qa * qc; if (disc < 0) { lat[li][k] = double.NaN; lon[li][k] = double.NaN; continue; }
                    var t = (-qb - Math.Sqrt(disc)) / (2 * qa); double hx = rx + t * dx, hy = ry + t * dy, hz = rz + t * dz;
                    var ex = hx * cg + hy * sg; var ey = -hx * sg + hy * cg;
                    lat[li][k] = Math.Atan2(hz / (1 - E2), Math.Sqrt(ex * ex + ey * ey)) * 180 / Math.PI; lon[li][k] = Math.Atan2(ey, ex) * 180 / Math.PI;
                }
                }
            }
            return (lat, lon);
        }

        /// <summary>Raw counts [line][view] to an 8-bit picture stretched between the 1st and 99th percentile (zero counts are ignored).</summary>
        public static byte[] Stretch(IReadOnlyList<ushort[]> rows)
        {
            var width = rows[0].Length; var all = new ushort[rows.Count * width];
            for (var r = 0; r < rows.Count; r++) Array.Copy(rows[r], 0, all, r * width, width);
            var sorted = Array.FindAll(all, v => v != 0); if (sorted.Length == 0) sorted = new ushort[1]; Array.Sort(sorted);
            double lo = sorted[sorted.Length / 100], hi = sorted[sorted.Length - 1 - sorted.Length / 100];
            var img = new byte[all.Length];
            for (var i = 0; i < img.Length; i++) img[i] = (byte)Math.Clamp((int)Math.Round((all[i] - lo) * 255 / Math.Max(1, hi - lo)), 0, 255);
            return img;
        }

        /// <summary>The grid a pass is drawn on: equirectangular, longitude scaled by the cosine of the mean latitude.</summary>
        public sealed record Grid(double LatMin, double LatMax, double LonMin, double CosMid, double Res, int Width, int Height);

        public static Grid? MakeGrid(double[][] lat, double[][] lon, double maxWidthPx = 2400)
        {
            double latMin = 90, latMax = -90, lonMin = 180, lonMax = -180;
            for (var i = 0; i < lat.Length; i++) for (var k = 0; k < lat[i].Length; k++) { var la = lat[i][k]; if (double.IsNaN(la)) continue; var lo = lon[i][k]; latMin = Math.Min(latMin, la); latMax = Math.Max(latMax, la); lonMin = Math.Min(lonMin, lo); lonMax = Math.Max(lonMax, lo); }
            if (lonMax - lonMin > 180 || latMax <= latMin) return null;      // crosses the date line or no valid view
            var cosMid = Math.Cos((latMin + latMax) / 2 * Math.PI / 180); var res = Math.Max(0.01, (lonMax - lonMin) * cosMid / maxWidthPx);
            return new Grid(latMin, latMax, lonMin, cosMid, res, (int)((lonMax - lonMin) * cosMid / res) + 1, (int)((latMax - latMin) / res) + 1);
        }

        /// <summary>Draws the picture on the grid, filling the quadrilateral between every view and its neighbours; returns the grey map and which cells were set.</summary>
        public static (byte[] Map, bool[] Set) Rasterize(Grid g, double[][] lat, double[][] lon, byte[] image, int width)
        {
            var map = new byte[g.Width * g.Height]; var set = new bool[map.Length]; var n = lat.Length;
            double X(double lo) => (lo - g.LonMin) * g.CosMid / g.Res; double Y(double la) => (g.LatMax - la) / g.Res;
            void Tri(double x0, double y0, double x1, double y1, double x2, double y2, byte v)
            {
                var minX = Math.Max(0, (int)Math.Floor(Math.Min(x0, Math.Min(x1, x2)))); var maxX = Math.Min(g.Width - 1, (int)Math.Ceiling(Math.Max(x0, Math.Max(x1, x2))));
                var minY = Math.Max(0, (int)Math.Floor(Math.Min(y0, Math.Min(y1, y2)))); var maxY = Math.Min(g.Height - 1, (int)Math.Ceiling(Math.Max(y0, Math.Max(y1, y2))));
                var den = (y1 - y2) * (x0 - x2) + (x2 - x1) * (y0 - y2); if (Math.Abs(den) < 1e-9) return;
                for (var y = minY; y <= maxY; y++) for (var x = minX; x <= maxX; x++)
                {
                    double px = x + 0.5, py = y + 0.5;
                    var a = ((y1 - y2) * (px - x2) + (x2 - x1) * (py - y2)) / den; var b = ((y2 - y0) * (px - x2) + (x0 - x2) * (py - y2)) / den; var c = 1 - a - b;
                    if (a >= -0.02 && b >= -0.02 && c >= -0.02) { map[y * g.Width + x] = v; set[y * g.Width + x] = true; }
                }
            }
            for (var i = 0; i + 1 < n; i++)
                for (var k = 0; k + 1 < lat[i].Length; k++)
                {
                    double la00 = lat[i][k], la01 = lat[i][k + 1], la10 = lat[i + 1][k], la11 = lat[i + 1][k + 1];
                    if (double.IsNaN(la00) || double.IsNaN(la01) || double.IsNaN(la10) || double.IsNaN(la11)) continue;
                    double x00 = X(lon[i][k]), y00 = Y(la00), x01 = X(lon[i][k + 1]), y01 = Y(la01), x10 = X(lon[i + 1][k]), y10 = Y(la10), x11 = X(lon[i + 1][k + 1]), y11 = Y(la11);
                    if (Math.Abs(x00 - x10) > 300 || Math.Abs(y00 - y10) > 300) continue;      // a gap in the pass (lost lines), do not smear across it
                    var v = image[i * width + k];
                    Tri(x00, y00, x01, y01, x10, y10, v); Tri(x01, y01, x11, y11, x10, y10, v);
                }
            return (map, set);
        }

        /// <summary>The embedded Natural Earth coastlines as polylines of (lon, lat).</summary>
        public static List<List<(double Lon, double Lat)>> Coastlines()
        {
            var res = new List<List<(double, double)>>();
            using var s = typeof(AvhrrGeo).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Satellite.Data.ne_50m_coastline.geojson"); if (s == null) return res;
            using var doc = JsonDocument.Parse(s);
            void Add(JsonElement coords) { var l = new List<(double, double)>(); foreach (var c in coords.EnumerateArray()) l.Add((c[0].GetDouble(), c[1].GetDouble())); res.Add(l); }
            foreach (var feat in doc.RootElement.GetProperty("features").EnumerateArray())
            {
                var g = feat.GetProperty("geometry"); var type = g.GetProperty("type").GetString();
                if (type == "LineString") Add(g.GetProperty("coordinates")); else if (type == "MultiLineString") foreach (var part in g.GetProperty("coordinates").EnumerateArray()) Add(part);
            }
            return res;
        }

        /// <summary>
        /// How well the coastline sits on the brightness edges of the map: mean gradient on the coastline cells divided by the mean gradient of all the cells that were drawn (about 1 when
        /// the coastline is unrelated to the picture, clearly above 1 when it follows the land/sea edges).
        /// </summary>
        public static double CoastScore(Grid g, byte[] map, bool[] set, List<List<(double Lon, double Lat)>> coast)
        {
            var grad = new float[map.Length]; double sumAll = 0; long cnt = 0;
            for (var y = 1; y < g.Height - 1; y++) for (var x = 1; x < g.Width - 1; x++)
            {
                var i = y * g.Width + x; if (!set[i] || !set[i - 1] || !set[i + 1] || !set[i - g.Width] || !set[i + g.Width]) continue;
                var gx = map[i + 1] - map[i - 1]; var gy = map[i + g.Width] - map[i - g.Width]; var m = (float)Math.Sqrt(gx * gx + gy * gy); grad[i] = m; sumAll += m; cnt++;
            }
            if (cnt < 500) return double.NaN;
            double sumC = 0; long cc = 0;
            foreach (var line in coast)
                for (var j = 0; j + 1 < line.Count; j++)
                {
                    var (lo0, la0) = line[j]; var (lo1, la1) = line[j + 1];
                    if (Math.Max(la0, la1) < g.LatMin || Math.Min(la0, la1) > g.LatMax) continue;
                    var steps = (int)Math.Max(1, Math.Max(Math.Abs(lo1 - lo0) * g.CosMid, Math.Abs(la1 - la0)) / g.Res);
                    for (var s = 0; s <= steps; s++)
                    {
                        var f = s / (double)steps; var x = (int)((lo0 + (lo1 - lo0) * f - g.LonMin) * g.CosMid / g.Res); var y = (int)((g.LatMax - (la0 + (la1 - la0) * f)) / g.Res);
                        if (x < 2 || x >= g.Width - 2 || y < 2 || y >= g.Height - 2) continue;
                        // the strongest gradient within one cell: a coastline is only known to a few kilometres
                        float best = 0; for (var dy = -2; dy <= 2; dy++) for (var dx = -2; dx <= 2; dx++) best = Math.Max(best, grad[(y + dy) * g.Width + x + dx]);
                        if (set[y * g.Width + x]) { sumC += best; cc++; }
                    }
                }
            if (cc < 50) return double.NaN;
            return (sumC / cc) / (sumAll / cnt);
        }

        /// <summary>Tries both scan directions and returns the one whose coastline fits the picture better (null when there is not enough coast in the pass to tell).</summary>
        public static (bool Flip, double ScoreFalse, double ScoreTrue)? PickFlip(IReadOnlyList<DateTime> utc, byte[] image, int width, string tle1, string tle2, double[] angles, double dtSeconds = 0, double[]? viewDt = null)
        {
            var coast = Coastlines(); if (coast.Count == 0) return null;
            var score = new double[2];
            for (var f = 0; f < 2; f++)
            {
                var (lat, lon) = Locate(utc, tle1, tle2, angles, dtSeconds, f == 1, viewDt);
                var g = MakeGrid(lat, lon, 1200); if (g == null) return null;
                var (map, set) = Rasterize(g, lat, lon, image, width);
                score[f] = CoastScore(g, map, set, coast);
            }
            if (double.IsNaN(score[0]) || double.IsNaN(score[1])) return null;
            return (score[1] > score[0], score[0], score[1]);
        }

        /// <summary>Writes the map PNG (and GeoTIFF) of one channel with the coastlines drawn on top; null when the pass is too short or crosses the date line.</summary>
        public static AvhrrGeo.Map? Project(IReadOnlyList<DateTime> utc, byte[] image, int width, string tle1, string tle2, double[] angles, string outPng, double dtSeconds = 0, bool flip = false, double maxWidthPx = 2400, double[]? viewDt = null)
        {
            if (utc.Count < 10 || image.Length < width * utc.Count) return null;
            var (lat, lon) = Locate(utc, tle1, tle2, angles, dtSeconds, flip, viewDt);
            return ProjectLocated(lat, lon, image, width, outPng, maxWidthPx);
        }

        /// <summary>Like <see cref="Project"/> for positions already worked out.</summary>
        public static AvhrrGeo.Map? ProjectLocated(double[][] lat, double[][] lon, byte[] image, int width, string outPng, double maxWidthPx = 2400)
        {
            var g = MakeGrid(lat, lon, maxWidthPx); if (g == null) return null;
            var map = Rasterize(g, lat, lon, image, width).Map;
            var rgb = new byte[g.Width * g.Height * 3]; for (var i = 0; i < map.Length; i++) rgb[3 * i] = rgb[3 * i + 1] = rgb[3 * i + 2] = map[i];
            return SaveMap(g, rgb, outPng);
        }

        /// <summary>Draws the coastlines on a picture already on the grid and writes it (PNG and GeoTIFF).</summary>
        public static AvhrrGeo.Map SaveMap(Grid g, byte[] rgb, string outPng)
        {
            foreach (var line in Coastlines())
            {
                (int X, int Y)? prev = null;
                foreach (var (lo, la) in line) { var x = (int)((lo - g.LonMin) * g.CosMid / g.Res); var y = (int)((g.LatMax - la) / g.Res); if (prev != null) AvhrrGeo.Line(rgb, g.Width, g.Height, prev.Value.X, prev.Value.Y, x, y); prev = (x, y); }
            }
            PngWriter.Save(outPng, rgb, g.Width, g.Height, 3);
            try { GeoTiff.Write(Path.ChangeExtension(outPng, ".tif"), rgb, g.Width, g.Height, 3, g.LonMin, g.LatMax, g.Res / g.CosMid, g.Res); } catch { /* the PNG is the main result */ }
            return new AvhrrGeo.Map(outPng, g.LatMin, g.LatMax, g.LonMin, g.LonMin + g.Width * g.Res / g.CosMid, g.Width, g.Height);
        }

        /// <summary>
        /// Maps of some channels of one sounder: stretches the counts, finds the scan direction with <see cref="PickFlip"/> on the first channel (default direction when the pass has too
        /// little coast to tell) and writes <c>mappa_{name}_{channel}.png</c> for every wanted channel. Returns the files.
        /// </summary>
        public static IReadOnlyList<string> MapChannels(string name, IReadOnlyList<DateTime> utc, IReadOnlyList<IReadOnlyList<ushort[]>> channels, int[] wanted, double stepDeg, string tle1, string tle2, string outDir, Action<string>? log = null, int firstChannel = 1, int rowsPerScan = 1, double rowSpacingSec = 0, double[]? anglesOverride = null, double[]? viewDt = null, double dtSeconds = 0, double maxWidthPx = 2400)
        {
            var files = new List<string>(); Directory.CreateDirectory(outDir); if (utc.Count < 20 / Math.Max(1, rowsPerScan / 2) || wanted.Length == 0) return files;
            if (TleEpoch(tle1) is { } ep && Math.Abs((utc[utc.Count / 2] - ep).TotalDays) > MaxTleAgeDays)
            {
                log?.Invoke($"{name}: orbita (TLE del {ep:yyyy-MM-dd}) troppo lontana dalla data del passaggio ({utc[utc.Count / 2]:yyyy-MM-dd}), mappa non fatta");
                return files;
            }
            var views = channels[wanted[0]][0].Length; var angles = anglesOverride ?? Angles(views, stepDeg);
            // the detectors of one scan (rowsPerScan lines) are rowSpacingSec apart along the track; which way is not assumed, like the side of the scan
            List<DateTime> Times(int sign)
            {
                var l = new List<DateTime>(utc.Count * rowsPerScan);
                foreach (var u in utc) for (var r = 0; r < rowsPerScan; r++) l.Add(u.AddSeconds(sign * (r - (rowsPerScan - 1) / 2.0) * rowSpacingSec));
                return l;
            }
            var sign = 1; var flip = false; var decided = false; var times = Times(1);
            foreach (var c in wanted)
            {
                var img = Stretch(channels[c]);
                if (!decided)
                {
                    decided = true; (bool Flip, double Best, int Sign)? best = null;
                    foreach (var s in rowsPerScan > 1 ? new[] { 1, -1 } : new[] { 1 })
                    {
                        var pick = PickFlip(Times(s), img, views, tle1, tle2, angles, dtSeconds, viewDt);
                        if (pick == null) continue;
                        var sc = Math.Max(pick.Value.ScoreFalse, pick.Value.ScoreTrue);
                        if (best == null || sc > best.Value.Best) best = (pick.Value.Flip, sc, s);
                        log?.Invoke($"{name}: prova {(rowsPerScan > 1 ? $"rivelatori {(s > 0 ? "in avanti" : "indietro")}, " : "")}punteggi {pick.Value.ScoreFalse:0.00} / {pick.Value.ScoreTrue:0.00}");
                    }
                    if (best != null) { flip = best.Value.Flip; sign = best.Value.Sign; times = Times(sign); log?.Invoke($"{name}: direzione della scansione dalla costa, {(flip ? "specchiata" : "normale")}"); }
                    else log?.Invoke($"{name}: poca costa nel passaggio, direzione della scansione non verificata");
                }
                var m = Project(times, img, views, tle1, tle2, angles, Path.Combine(outDir, $"mappa_{name}_{c + firstChannel}.png"), dtSeconds, flip, maxWidthPx, viewDt);
                if (m != null) { files.Add(m.Png); log?.Invoke($"Mappa {name} canale {c + firstChannel}: lat {m.LatMin:0.0}..{m.LatMax:0.0}, lon {m.LonMin:0.0}..{m.LonMax:0.0}"); }
            }
            return files;
        }

        /// <summary>Epoch of a TLE (first line: two-digit year and day of the year with fraction), or null if the line cannot be read.</summary>
        public static DateTime? TleEpoch(string line1)
        {
            if (line1.Length < 32 || !int.TryParse(line1.AsSpan(18, 2), out var yy) || !double.TryParse(line1.AsSpan(20, 12), NumberStyles.Float, CultureInfo.InvariantCulture, out var day)) return null;
            return new DateTime(yy < 57 ? 2000 + yy : 1900 + yy, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day - 1);
        }

        /// <summary>CCSDS packet (primary header included) of a MetOp instrument to its UTC: CDS day since 2000-01-01 and milliseconds in the first six bytes after the primary header.</summary>
        public static DateTime? MetopTime(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < 12) return null;
            var day = (packet[6] << 8) | packet[7]; long ms = ((long)packet[8] << 24) | ((long)packet[9] << 16) | ((long)packet[10] << 8) | packet[11];
            if (day <= 0 || day > 20000 || ms >= 86_400_000) return null;
            return new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day).AddMilliseconds(ms);
        }
    }
}
