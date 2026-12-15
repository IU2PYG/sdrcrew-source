using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// ESRI shapefile (.shp) reader for map overlays (coastlines, borders, rivers): polylines and polygons (shape types 3, 5, 13, 15, 23, 25) and points (1, 8, 11, 18), as lists of
    /// (longitude, latitude) in degrees. Written from the published ESRI technical description; the coordinates are taken as they are (WGS84 geographic files, like Natural Earth).
    /// </summary>
    public static class Shapefile
    {
        public sealed record Shape(int Type, IReadOnlyList<IReadOnlyList<(double Lon, double Lat)>> Parts);

        public static List<Shape> Read(string path)
        {
            var b = File.ReadAllBytes(path); var shapes = new List<Shape>();
            if (b.Length < 100 || BigEndianInt(b, 0) != 9994) throw new InvalidDataException("not a shapefile");
            var pos = 100;
            while (pos + 8 <= b.Length)
            {
                var contentBytes = BigEndianInt(b, pos + 4) * 2; var rec = pos + 8; pos = rec + contentBytes;
                if (contentBytes < 4 || pos > b.Length) break;
                var type = BitConverter.ToInt32(b, rec);
                switch (type)
                {
                    case 0: break;
                    case 1: case 11: case 21: shapes.Add(new Shape(type, new[] { (IReadOnlyList<(double, double)>)new[] { (BitConverter.ToDouble(b, rec + 4), BitConverter.ToDouble(b, rec + 12)) } })); break;
                    case 3: case 5: case 13: case 15: case 23: case 25:
                    {
                        var nParts = BitConverter.ToInt32(b, rec + 36); var nPoints = BitConverter.ToInt32(b, rec + 40);
                        var partsAt = rec + 44; var ptsAt = partsAt + 4 * nParts; if (nParts < 0 || nPoints < 0 || ptsAt + 16 * nPoints > b.Length) break;
                        var parts = new List<IReadOnlyList<(double, double)>>();
                        for (var p = 0; p < nParts; p++)
                        {
                            var from = BitConverter.ToInt32(b, partsAt + 4 * p); var to = p + 1 < nParts ? BitConverter.ToInt32(b, partsAt + 4 * (p + 1)) : nPoints;
                            if (from < 0 || to > nPoints || to < from) continue;
                            var pts = new (double, double)[to - from]; for (var i = from; i < to; i++) pts[i - from] = (BitConverter.ToDouble(b, ptsAt + 16 * i), BitConverter.ToDouble(b, ptsAt + 16 * i + 8));
                            parts.Add(pts);
                        }
                        shapes.Add(new Shape(type, parts)); break;
                    }
                    case 8: case 18: case 28:
                    {
                        var n = BitConverter.ToInt32(b, rec + 36); if (n < 0 || rec + 40 + 16 * n > b.Length) break; var pts = new (double, double)[n];
                        for (var i = 0; i < n; i++) pts[i] = (BitConverter.ToDouble(b, rec + 40 + 16 * i), BitConverter.ToDouble(b, rec + 48 + 16 * i)); shapes.Add(new Shape(type, new[] { (IReadOnlyList<(double, double)>)pts })); break;
                    }
                }
            }
            return shapes;
        }

        private static int BigEndianInt(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];

        /// <summary>
        /// Draws the lines of <paramref name="shapes"/> (and the points) on a picture whose pixels are placed by <paramref name="toPixel"/> (longitude, latitude to pixel, or null when off the picture),
        /// in the given colour. Segments with a jump of more than half the picture width (the date line) are not joined.
        /// </summary>
        public static void Overlay(byte[] pixels, int width, int height, int channels, IEnumerable<Shape> shapes, Func<double, double, (double X, double Y)?> toPixel, byte r, byte g, byte bl)
        {
            void Plot(int x, int y) { if (x < 0 || y < 0 || x >= width || y >= height) return; var o = (y * width + x) * channels; if (channels >= 3) { pixels[o] = r; pixels[o + 1] = g; pixels[o + 2] = bl; } else pixels[o] = (byte)((r + g + bl) / 3); }
            foreach (var s in shapes)
                foreach (var part in s.Parts)
                {
                    (double X, double Y)? prev = null;
                    foreach (var (lon, lat) in part)
                    {
                        var p = toPixel(lon, lat);
                        if (p == null) { prev = null; continue; }
                        if (part.Count == 1) Plot((int)Math.Round(p.Value.X), (int)Math.Round(p.Value.Y));
                        else if (prev != null && Math.Abs(p.Value.X - prev.Value.X) < width / 2.0)
                        {
                            var (x0, y0) = prev.Value; var (x1, y1) = p.Value; var n = (int)Math.Ceiling(Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0))); if (n < 1) n = 1;
                            for (var i = 0; i <= n; i++) Plot((int)Math.Round(x0 + (x1 - x0) * i / n), (int)Math.Round(y0 + (y1 - y0) * i / n));
                        }
                        prev = p;
                    }
                }
        }
    }
}
