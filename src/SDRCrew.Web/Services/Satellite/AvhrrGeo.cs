using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using One_Sgp4;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Geolocation of AVHRR scan lines and map projection. For every line: UTC from the packet header (CDS day since 2000-01-01 and milliseconds), satellite position and velocity from
    /// SGP4 (One_Sgp4, MIT) and a TLE, scan ray in the (along-track, cross-track, nadir) frame at +-55.4 degrees over 2048 samples, intersection with the WGS84 ellipsoid, Earth rotation by
    /// the Greenwich sidereal angle. The picture is then resampled onto an equirectangular grid (longitude scaled by the cosine of the mean latitude), holes between scan lines are filled
    /// and the coastlines (Natural Earth, public domain) can be drawn on top. A TLE a few days from the pass gives errors of a few kilometres; <c>dtSeconds</c> shifts the time along the track.
    /// </summary>
    public static class AvhrrGeo
    {
        public sealed record Map(string Png, double LatMin, double LatMax, double LonMin, double LonMax, int Width, int Height);
        private const double A = 6378.137, F = 1 / 298.257223563, B = A * (1 - F), E2 = F * (2 - F);

        internal static double Gmst(DateTime utc)
        {
            var jd = utc.ToUniversalTime().Subtract(new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays + 2451545.0; var d = jd - 2451545.0; var t = d / 36525.0;
            var g = 280.46061837 + 360.98564736629 * d + 0.000387933 * t * t; g %= 360; if (g < 0) g += 360; return g * Math.PI / 180;
        }

        // flip = true: sample 0 is on the left of the ground track direction. Measured on a real MetOp-B pass (coastline contrast fit: a sharp maximum near zero shift only with this direction).
        /// <summary>Latitude and longitude (degrees) of the samples px = 0, step, 2*step ... of every line. Returns [line][sample] arrays and the sample indices.</summary>
        public static (double[][] Lat, double[][] Lon, int[] Px) Locate(IReadOnlyList<AvhrrLine> lines, string tle1, string tle2, int step = 8, double dtSeconds = 0, bool flip = true, double halfScanDeg = 55.4)
        {
            var tle = ParserTLE.parseTle(tle1, tle2, "SAT"); var px = new List<int>(); for (var p = 0; p < 2048; p += step) px.Add(p); if (px[^1] != 2047) px.Add(2047);
            var lat = new double[lines.Count][]; var lon = new double[lines.Count][]; var dtheta = 2 * halfScanDeg * Math.PI / 180 / 2047;
            for (var li = 0; li < lines.Count; li++)
            {
                var L = lines[li]; var utc = (L.Utc ?? new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(L.Day).AddMilliseconds(L.Ms)).AddSeconds(dtSeconds);
                var d = SatFunctions.getSatPositionAtTime(tle, new EpochTime(utc), Sgp4.wgsConstant.WGS_84);
                double rx = d.getX(), ry = d.getY(), rz = d.getZ(), vx = d.getXDot(), vy = d.getYDot(), vz = d.getZDot();
                var rn = Math.Sqrt(rx * rx + ry * ry + rz * rz); double nx = -rx / rn, ny = -ry / rn, nz = -rz / rn;
                var vdn = vx * nx + vy * ny + vz * nz; double ax = vx - vdn * nx, ay = vy - vdn * ny, az = vz - vdn * nz; var an = Math.Sqrt(ax * ax + ay * ay + az * az); ax /= an; ay /= an; az /= an;
                double cx = ny * az - nz * ay, cy = nz * ax - nx * az, cz = nx * ay - ny * ax;       // right = nadir x along-track
                var g = Gmst(utc); var cg = Math.Cos(g); var sg = Math.Sin(g);
                lat[li] = new double[px.Count]; lon[li] = new double[px.Count];
                for (var k = 0; k < px.Count; k++)
                {
                    var th = (px[k] - 1023.5) * dtheta * (flip ? -1 : 1); double ct = Math.Cos(th), st = Math.Sin(th);
                    double dx = ct * nx + st * cx, dy = ct * ny + st * cy, dz = ct * nz + st * cz;
                    // x^2/A^2 + y^2/A^2 + z^2/B^2 = 1 along r + t d
                    double qa = (dx * dx + dy * dy) / (A * A) + dz * dz / (B * B), qb = 2 * ((rx * dx + ry * dy) / (A * A) + rz * dz / (B * B)), qc = (rx * rx + ry * ry) / (A * A) + rz * rz / (B * B) - 1;
                    var disc = qb * qb - 4 * qa * qc; if (disc < 0) { lat[li][k] = double.NaN; lon[li][k] = double.NaN; continue; }
                    var t = (-qb - Math.Sqrt(disc)) / (2 * qa); double hx = rx + t * dx, hy = ry + t * dy, hz = rz + t * dz;
                    // to Earth-fixed: rotate by -GMST about z
                    var ex = hx * cg + hy * sg; var ey = -hx * sg + hy * cg;
                    lat[li][k] = Math.Atan2(hz / (1 - E2), Math.Sqrt(ex * ex + ey * ey)) * 180 / Math.PI; lon[li][k] = Math.Atan2(ey, ex) * 180 / Math.PI;
                }
            }
            return (lat, lon, px.ToArray());
        }

        /// <summary>Projects an 8-bit picture (2048 pixels per line) onto an equirectangular map and writes a PNG (RGB when coastlines are drawn).</summary>
        public static Map? Project(IReadOnlyList<AvhrrLine> lines, byte[] image, string tle1, string tle2, string outPng, string? coastlineGeoJson = null, double dtSeconds = 0, bool flip = true, double maxWidthPx = 4200, Action<byte[], int, int, double, double, double, double>? onGray = null, double dLat = 0, double dLon = 0)
        {
            var n = lines.Count; if (n < 10 || image.Length < 2048 * n) return null;
            var (lat, lon, px) = Locate(lines, tle1, tle2, 8, dtSeconds, flip); if (dLat != 0 || dLon != 0) for (var i = 0; i < lat.Length; i++) for (var k = 0; k < lat[i].Length; k++) { lat[i][k] += dLat; lon[i][k] += dLon; }
            double latMin = 90, latMax = -90, lonMin = 180, lonMax = -180;
            for (var i = 0; i < n; i++) for (var k = 0; k < px.Length; k++) { var la = lat[i][k]; var lo = lon[i][k]; if (double.IsNaN(la)) continue; latMin = Math.Min(latMin, la); latMax = Math.Max(latMax, la); lonMin = Math.Min(lonMin, lo); lonMax = Math.Max(lonMax, lo); }
            if (lonMax - lonMin > 180 || latMax <= latMin) return null;      // crosses the date line or no valid samples
            var cosMid = Math.Cos((latMin + latMax) / 2 * Math.PI / 180); var res = Math.Max(0.01, (lonMax - lonMin) * cosMid / maxWidthPx);
            var w = (int)((lonMax - lonMin) * cosMid / res) + 1; var h = (int)((latMax - latMin) / res) + 1;
            var map = new byte[w * h]; var set = new bool[w * h];
            for (var i = 0; i < n; i++)
                for (var k = 0; k + 1 < px.Length; k++)
                {
                    double la0 = lat[i][k], la1 = lat[i][k + 1], lo0 = lon[i][k], lo1 = lon[i][k + 1]; if (double.IsNaN(la0) || double.IsNaN(la1)) continue;
                    for (var p = px[k]; p < px[k + 1]; p++)
                    {
                        var f = (p - px[k]) / (double)(px[k + 1] - px[k]); var la = la0 + (la1 - la0) * f; var lo = lo0 + (lo1 - lo0) * f;
                        var x = (int)((lo - lonMin) * cosMid / res); var y = (int)((latMax - la) / res); if (x < 0 || x >= w || y < 0 || y >= h) continue;
                        map[y * w + x] = image[i * 2048 + p]; set[y * w + x] = true;
                    }
                }
            // fill the small gaps between scan lines (two passes of neighbour averaging)
            for (var pass = 0; pass < 3; pass++)
            {
                var add = new List<(int, byte)>();
                for (var y = 1; y < h - 1; y++) for (var x = 1; x < w - 1; x++)
                {
                    if (set[y * w + x]) continue; var s = 0; var c = 0;
                    for (var dy = -1; dy <= 1; dy++) for (var dx = -1; dx <= 1; dx++) if (set[(y + dy) * w + x + dx]) { s += map[(y + dy) * w + x + dx]; c++; }
                    if (c >= 3) add.Add((y * w + x, (byte)(s / c)));
                }
                foreach (var (i, v) in add) { map[i] = v; set[i] = true; }
            }
            onGray?.Invoke(map, w, h, lonMin, latMax, cosMid, res);
            var rgb = new byte[w * h * 3]; for (var i = 0; i < w * h; i++) { rgb[3 * i] = rgb[3 * i + 1] = rgb[3 * i + 2] = map[i]; }
            if (coastlineGeoJson != null && File.Exists(coastlineGeoJson))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(coastlineGeoJson));
                void Draw(JsonElement coords)
                {
                    (int X, int Y)? prev = null;
                    foreach (var c in coords.EnumerateArray())
                    {
                        var lo = c[0].GetDouble(); var la = c[1].GetDouble(); var x = (int)((lo - lonMin) * cosMid / res); var y = (int)((latMax - la) / res);
                        if (prev != null) Line(rgb, w, h, prev.Value.X, prev.Value.Y, x, y); prev = (x, y);
                    }
                }
                foreach (var feat in doc.RootElement.GetProperty("features").EnumerateArray())
                {
                    var g = feat.GetProperty("geometry"); var type = g.GetProperty("type").GetString();
                    if (type == "LineString") Draw(g.GetProperty("coordinates")); else if (type == "MultiLineString") foreach (var part in g.GetProperty("coordinates").EnumerateArray()) Draw(part);
                }
            }
            PngWriter.Save(outPng, rgb, w, h, 3);
            try { GeoTiff.Write(System.IO.Path.ChangeExtension(outPng, ".tif"), rgb, w, h, 3, lonMin, latMax, res / cosMid, res); } catch { /* the PNG is the main result */ }
            return new Map(outPng, latMin, latMax, lonMin, lonMax, w, h);
        }

        /// <summary>Projection with the coastlines embedded in the application (convenience for sensors other than AVHRR that only need times and an 8-bit picture).</summary>
        public static Map? ProjectWithCoast(IReadOnlyList<AvhrrLine> times, byte[] image, string tle1, string tle2, string outPng, double dtSeconds = 0, bool flip = true)
        {
            var tmp = Path.Combine(Path.GetTempPath(), "sdrcrew_ne_50m_coastline.geojson");
            try { using var s = typeof(AvhrrGeo).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Satellite.Data.ne_50m_coastline.geojson"); if (s != null) { using var f = File.Create(tmp); s.CopyTo(f); } } catch { }
            return Project(times, image, tle1, tle2, outPng, File.Exists(tmp) ? tmp : null, dtSeconds, flip);
        }

        /// <summary>Map pictures (channels 2 and 4, contrast stretched, with the coastlines embedded in the application) of a decoded pass; empty when the pass is too short.</summary>
        public static IReadOnlyList<string> Maps(IReadOnlyList<AvhrrLine> lines, string tle1, string tle2, string outDir, Action<string>? log = null, double dtSeconds = 0, double dLat = 0, double dLon = 0)
        {
            var res = new List<string>(); var n = lines.Count; if (n < 100) return res;
            var tmp = Path.Combine(Path.GetTempPath(), "sdrcrew_ne_50m_coastline.geojson");
            try { using var s = typeof(AvhrrGeo).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Satellite.Data.ne_50m_coastline.geojson"); if (s != null) { using var f = File.Create(tmp); s.CopyTo(f); } } catch { }
            foreach (var (idx, name) in new[] { (1, "ch2"), (3, "ch4") })
            {
                var img = new byte[2048 * n]; for (var li = 0; li < n; li++) for (var p = 0; p < 2048; p++) img[li * 2048 + p] = (byte)(lines[li].Earth[idx][p] >> 2);
                var hist = new int[256]; foreach (var b in img) hist[b]++; long acc = 0; int lo = 0, hi = 255;
                for (var i = 0; i < 256; i++) { acc += hist[i]; if (acc >= img.Length * 0.01) { lo = i; break; } } acc = 0; for (var i = 255; i >= 0; i--) { acc += hist[i]; if (acc >= img.Length * 0.01) { hi = i; break; } }
                if (hi - lo < 8) continue; for (var i = 0; i < img.Length; i++) img[i] = (byte)Math.Clamp((img[i] - lo) * 255 / (hi - lo), 0, 255);
                var m = Project(lines, img, tle1, tle2, Path.Combine(outDir, $"mappa_{name}.png"), File.Exists(tmp) ? tmp : null, dtSeconds, true, 4200, null, dLat, dLon);
                if (m != null) { res.Add(m.Png); log?.Invoke($"Mappa {name}: lat {m.LatMin:0.0}..{m.LatMax:0.0}, lon {m.LonMin:0.0}..{m.LonMax:0.0}"); }
            }
            return res;
        }

        internal static void Line(byte[] rgb, int w, int h, int x0, int y0, int x1, int y1)
        {
            if (Math.Abs(x1 - x0) > 4000 || Math.Abs(y1 - y0) > 4000) return;
            int dx = Math.Abs(x1 - x0), dy = -Math.Abs(y1 - y0), sx = x0 < x1 ? 1 : -1, sy = y0 < y1 ? 1 : -1, err = dx + dy;
            while (true)
            {
                if (x0 >= 0 && x0 < w && y0 >= 0 && y0 < h) { var i = 3 * (y0 * w + x0); rgb[i] = 255; rgb[i + 1] = 40; rgb[i + 2] = 40; }
                if (x0 == x1 && y0 == y1) break; var e2 = 2 * err; if (e2 >= dy) { err += dy; x0 += sx; } if (e2 <= dx) { err += dx; y0 += sy; }
            }
        }
    }
}
