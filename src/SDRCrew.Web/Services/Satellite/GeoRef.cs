using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Where the pixels of a picture are on the Earth, and when they were taken. Saved next to a channel picture as <c>name.geo.json</c> (or, for all the
    /// channels of one pass, as <c>scena_instrument.geo.json</c>). Either the view of a geostationary satellite (the CGMS normalised projection that LRIT/HRIT
    /// files state in their navigation header) or a grid of latitudes and longitudes along a polar pass. It can also say how a sample becomes a radiance.
    /// </summary>
    public sealed class GeoRef
    {
        /// <summary>Scan angle in degrees = (pixel + 1 - off) * 65536 / fac, columns eastward, lines southward.</summary>
        public sealed record Geostationary(double SubLon, double Cfac, double Lfac, double Coff, double Loff);

        /// <summary>Positions every <see cref="LineStep"/> lines, at the columns <see cref="Columns"/>.</summary>
        public sealed record PassGrid(int[] Columns, int LineStep, double[][] Lat, double[][] Lon, double[]? LineUnix);

        /// <summary>radiance = Offset + Gain * sample, the sample being 0..1 of the picture <see cref="From"/> ("raw" or "albedo").</summary>
        public sealed record LinearRadiance(double Gain, double Offset, string From = "raw");

        public int Width { get; set; }
        public int Height { get; set; }
        public DateTime? Utc { get; set; }
        public Geostationary? Geos { get; set; }
        public PassGrid? Grid { get; set; }
        public LinearRadiance? Radiance { get; set; }

        private const double D2R = Math.PI / 180, R2D = 180 / Math.PI;
        private const double Orbit = 42164.0, Polar = 6356.5838, Flattening = 0.00675701, Ratio = 1.006803, Sd = 1737122264.0;

        // ---- geostationary, CGMS LRIT/HRIT global specification, 4.4 ----

        public (double Lat, double Lon)? Inverse(double column, double line)
        {
            var g = Geos!;
            var x = (column + 1 - g.Coff) * 65536.0 / g.Cfac * D2R;
            var y = (line + 1 - g.Loff) * 65536.0 / g.Lfac * D2R;
            double cx = Math.Cos(x), cy = Math.Cos(y), sx = Math.Sin(x), sy = Math.Sin(y);
            var k = cy * cy + Ratio * sy * sy;
            var d = Orbit * cx * cy * (Orbit * cx * cy) - k * Sd;
            if (d < 0) return null;                          // looking past the edge of the Earth
            var sn = (Orbit * cx * cy - Math.Sqrt(d)) / k;
            double s1 = Orbit - sn * cx * cy, s2 = sn * sx * cy, s3 = -sn * sy;
            var lon = Math.Atan2(s2, s1) * R2D + g.SubLon;
            var lat = Math.Atan(Ratio * s3 / Math.Sqrt(s1 * s1 + s2 * s2)) * R2D;
            return (lat, Wrap(lon));
        }

        public (double Column, double Line)? Forward(double lat, double lon)
        {
            var g = Geos!;
            var c = Math.Atan(0.993243 * Math.Tan(lat * D2R));
            var rl = Polar / Math.Sqrt(1 - Flattening * Math.Cos(c) * Math.Cos(c));
            var dl = (lon - g.SubLon) * D2R;
            double r1 = Orbit - rl * Math.Cos(c) * Math.Cos(dl), r2 = -rl * Math.Cos(c) * Math.Sin(dl), r3 = rl * Math.Sin(c);
            // behind the limb: the satellite is not above the local horizon
            if ((Orbit - r1) * r1 - r2 * r2 - Ratio * r3 * r3 <= 0) return null;
            var x = Math.Atan(-r2 / r1) * R2D;
            var y = Math.Asin(-r3 / Math.Sqrt(r1 * r1 + r2 * r2 + r3 * r3)) * R2D;
            return (g.Coff - 1 + x * g.Cfac / 65536.0, g.Loff - 1 + y * g.Lfac / 65536.0);
        }

        /// <summary>Latitude and longitude of pixel (x, y) of this reference's own width and height; null off the Earth.</summary>
        public (double Lat, double Lon)? Locate(double x, double y)
        {
            if (Geos != null) return Inverse(x, y);
            var g = Grid; if (g == null || g.Lat.Length == 0 || g.Columns.Length < 2) return null;
            var fy = Math.Clamp(y / g.LineStep, 0, g.Lat.Length - 1);
            var r = (int)fy; var r1 = Math.Min(r + 1, g.Lat.Length - 1); var ty = fy - r;
            var k = Array.BinarySearch(g.Columns, (int)x); if (k < 0) k = ~k - 1;
            k = Math.Clamp(k, 0, g.Columns.Length - 2);
            var tx = (x - g.Columns[k]) / Math.Max(1, g.Columns[k + 1] - g.Columns[k]);
            double a = g.Lon[r][k], b = g.Lon[r][k + 1], c = g.Lon[r1][k], d = g.Lon[r1][k + 1];
            b = Near(b, a); c = Near(c, a); d = Near(d, a);
            var lat = (g.Lat[r][k] * (1 - tx) + g.Lat[r][k + 1] * tx) * (1 - ty) + (g.Lat[r1][k] * (1 - tx) + g.Lat[r1][k + 1] * tx) * ty;
            var lon = (a * (1 - tx) + b * tx) * (1 - ty) + (c * (1 - tx) + d * tx) * ty;
            return double.IsNaN(lat) || double.IsNaN(lon) ? null : (lat, Wrap(lon));
        }

        public DateTime? TimeOfLine(double y)
        {
            var t = Grid?.LineUnix;
            if (t == null || t.Length == 0) return Utc;
            var i = Math.Clamp((int)(y / Grid!.LineStep), 0, t.Length - 1);
            return DateTime.UnixEpoch.AddSeconds(t[i]);
        }

        private static double Wrap(double lon) => lon > 180 ? lon - 360 : lon < -180 ? lon + 360 : lon;
        private static double Near(double v, double to) => v - to > 180 ? v - 360 : to - v > 180 ? v + 360 : v;

        // ---- files ----

        private static readonly JsonSerializerOptions Options = new() { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };

        public static string PathFor(string folder, string name) => Path.Combine(folder, name + ".geo.json");

        public void Save(string folder, string name) => File.WriteAllText(PathFor(folder, name), JsonSerializer.Serialize(this, Options));

        public static GeoRef? Load(string path)
        {
            if (!File.Exists(path)) return null;
            try { return JsonSerializer.Deserialize<GeoRef>(File.ReadAllText(path), Options); }
            catch (Exception e) when (e is JsonException or IOException) { return null; }
        }

        /// <summary>The reference that sits beside a picture (name.png → name.geo.json, ignoring suffixes like _16bit); null when there is none.</summary>
        public static GeoRef? For(string picture)
        {
            var folder = Path.GetDirectoryName(picture) ?? ".";
            var name = Regex.Replace(Path.GetFileNameWithoutExtension(picture), @"(_16bit|_temperatura|_albedo|_calibrato|_bt)$", "");
            return Load(PathFor(folder, name));
        }

        /// <summary>A grid from positions computed at some columns of every line: keeps one line in <paramref name="lineStep"/>.</summary>
        public static GeoRef FromPass(int width, int[] columns, double[][] lat, double[][] lon, IReadOnlyList<DateTime> utc, int lineStep = 8)
        {
            var rows = new List<int>();
            for (var i = 0; i < lat.Length; i += lineStep) rows.Add(i);
            static double[] Round(double[] v) => v.Select(a => Math.Round(a, 4)).ToArray();
            return new GeoRef
            {
                Width = width, Height = lat.Length, Utc = utc.Count > 0 ? utc[utc.Count / 2] : null,
                Grid = new PassGrid(columns, lineStep, rows.Select(i => Round(lat[i])).ToArray(), rows.Select(i => Round(lon[i])).ToArray(),
                    utc.Count == lat.Length ? rows.Select(i => Math.Round((utc[i] - DateTime.UnixEpoch).TotalSeconds, 1)).ToArray() : null),
            };
        }

        /// <summary>The navigation header (type 2) of an LRIT/HRIT picture file: 32 characters of projection name such as GEOS(140.70), then CFAC, LFAC, COFF, LOFF.</summary>
        public static GeoRef? FromXritNavigation(byte[] header, int width, int height, DateTime? utc)
        {
            if (header.Length < 48) return null;
            var name = System.Text.Encoding.ASCII.GetString(header, 0, 32);
            var m = Regex.Match(name, @"GEOS\s*\(\s*([-+]?[\d.]+)\s*\)", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            int I(int at) => header[at] << 24 | header[at + 1] << 16 | header[at + 2] << 8 | header[at + 3];
            int cfac = I(32), lfac = I(36), coff = I(40), loff = I(44);
            if (cfac == 0 || lfac == 0) return null;
            return new GeoRef
            {
                Width = width, Height = height, Utc = utc,
                Geos = new Geostationary(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), cfac, lfac, coff, loff),
            };
        }

        /// <summary>The time stamp header (type 5): CCSDS day segmented time, days from 1958 and milliseconds of the day.</summary>
        public static DateTime? XritTime(byte[] header)
        {
            if (header.Length < 7) return null;
            var days = header[1] << 8 | header[2];
            var ms = (uint)(header[3] << 24 | header[4] << 16 | header[5] << 8 | header[6]);
            return days == 0 ? null : new DateTime(1958, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(days).AddMilliseconds(ms);
        }

        /// <summary>
        /// Radiance calibration of the reflective channels (1-3) of Meteor-M's MSU-MR, SatDump's coefficients: <paramref name="count"/> = first + step * sample,
        /// the sample being 0..1 of the picture.
        /// </summary>
        public static GeoRef MsuMrLight(int channel, int width, int height, double first, double step, bool m23)
        {
            var (min, max) = (channel, m23) switch
            {
                (1, true) => (1.553822, 14.682910), (2, true) => (1.247534, 12.183343), (3, true) => (0.158958, 1.475636),
                (1, false) => (0.041256, 14.648602), (2, false) => (0.033260, 12.122190), _ => (0.003260, 1.511627),
            };
            var dark = m23 ? 104 : 47;
            var k = (max - min) / (573 - 1 - dark) * new[] { 0.6, 0.9, 1.7 }[channel - 1];
            return new GeoRef { Width = width, Height = height, Radiance = new(step * k, (first - dark) * k) };
        }

        // ---- the general reprojection: a geostationary view onto a plain latitude / longitude map ----

        /// <summary>
        /// Draws a geostationary picture on an equirectangular map covering the part of the Earth it shows, with coastlines, as PNG and GeoTIFF;
        /// the other projections are then made from the GeoTIFF. Returns the PNG path, or null when nothing of the Earth is in the picture.
        /// </summary>
        public string? ToMap(byte[] pixels, int width, int height, int channels, string outPng, int maxWidth = 3600)
        {
            if (Geos == null) return null;
            var sx = (double)Width / width; var sy = (double)Height / height;
            // the area: walk the picture and take the extent of what lands on the Earth; longitudes are counted from the sub-satellite point
            double latMin = 90, latMax = -90, lonMin = 180, lonMax = -180;
            for (var j = 0; j <= 200; j++)
                for (var i = 0; i <= 200; i++)
                {
                    if (Inverse(i / 200.0 * (width - 1) * sx, j / 200.0 * (height - 1) * sy) is not { } p) continue;
                    var dl = Wrap(p.Lon - Geos.SubLon);
                    latMin = Math.Min(latMin, p.Lat); latMax = Math.Max(latMax, p.Lat); lonMin = Math.Min(lonMin, dl); lonMax = Math.Max(lonMax, dl);
                }
            if (latMax <= latMin || lonMax <= lonMin) return null;
            var w = Math.Min(maxWidth, Math.Max(width, height));
            var res = (lonMax - lonMin) / w;
            var h = Math.Max(1, (int)Math.Round((latMax - latMin) / res));
            var rgb = new byte[w * h * 3];
            var west = Geos.SubLon + lonMin;
            System.Threading.Tasks.Parallel.For(0, h, py =>
            {
                var lat = latMax - (py + 0.5) * res;
                for (var px = 0; px < w; px++)
                {
                    if (Forward(lat, west + (px + 0.5) * res) is not { } p) continue;
                    var x = (int)Math.Round(p.Column / sx); var y = (int)Math.Round(p.Line / sy);
                    if (x < 0 || y < 0 || x >= width || y >= height) continue;
                    for (var c = 0; c < 3; c++) rgb[(py * w + px) * 3 + c] = pixels[(y * width + x) * channels + (channels >= 3 ? c : 0)];
                }
            });
            foreach (var line in SwathGeo.Coastlines())
            {
                (int X, int Y)? prev = null;
                foreach (var (lo, la) in line)
                {
                    var x = (int)(Wrap(lo - west) / res); var y = (int)((latMax - la) / res);
                    if (prev is { } q && Math.Abs(x - q.X) < w / 2) AvhrrGeo.Line(rgb, w, h, q.X, q.Y, x, y);
                    prev = (x, y);
                }
            }
            PngWriter.Save(outPng, rgb, w, h, 3);
            try { GeoTiff.Write(Path.ChangeExtension(outPng, ".tif"), rgb, w, h, 3, Wrap(west), latMax, res, res); } catch (IOException) { /* the PNG is the main result */ }
            return outPng;
        }
    }
}
