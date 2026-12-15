using System;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Re-projects a plate carrée picture (the kind <see cref="AvhrrGeo"/> makes: longitude and latitude on a regular grid, the pixel sizes may differ) into Web Mercator, a stereographic
    /// projection centred on the picture, or an orthographic view of the globe from above the picture's centre. Every output pixel is traced back to a longitude / latitude and sampled
    /// bilinearly, so there are no holes.
    /// </summary>
    public static class MapProjection
    {
        public enum Kind { Mercator, Stereographic, Orthographic, TransverseMercator }

        public sealed record Source(byte[] Pixels, int Width, int Height, int Channels, double LonWest, double LatNorth, double DegPerPixelX, double DegPerPixelY)
        {
            public double LonEast => LonWest + Width * DegPerPixelX;
            public double LatSouth => LatNorth - Height * DegPerPixelY;
            public double CenterLon => (LonWest + LonEast) / 2;
            public double CenterLat => (LatNorth + LatSouth) / 2;
        }

        /// <summary>The result: pixels (same channel count, black where the source has no data), size, and a function from output pixel to (lat, lon) for checking.</summary>
        public sealed record Result(byte[] Pixels, int Width, int Height, Func<int, int, (double Lat, double Lon)?> ToGeo);

        private const double D2R = Math.PI / 180, R2D = 180 / Math.PI;

        public static Result Reproject(Source s, Kind kind, int maxWidth = 2400)
        {
            switch (kind)
            {
                case Kind.Mercator:
                {
                    var x0 = s.LonWest * D2R; var x1 = s.LonEast * D2R; var y0 = Merc(s.LatSouth); var y1 = Merc(s.LatNorth);
                    var w = Math.Min(maxWidth, s.Width); var h = Math.Max(1, (int)Math.Round(w * (y1 - y0) / (x1 - x0)));
                    return Render(s, w, h, (px, py) => { var lon = x0 + (px + 0.5) / w * (x1 - x0); var y = y1 - (py + 0.5) / h * (y1 - y0); return (InvMerc(y), lon * R2D); });
                }
                case Kind.Stereographic:
                {
                    // projection plane centred on the picture; the scale is chosen so that the picture's corners fit
                    var lat0 = s.CenterLat * D2R; var lon0 = s.CenterLon * D2R; double ext = 0;
                    foreach (var (la, lo) in new[] { (s.LatNorth, s.LonWest), (s.LatNorth, s.LonEast), (s.LatSouth, s.LonWest), (s.LatSouth, s.LonEast), (s.LatNorth, s.CenterLon), (s.LatSouth, s.CenterLon) })
                    { var (x, y) = Stereo(la * D2R, lo * D2R, lat0, lon0); ext = Math.Max(ext, Math.Max(Math.Abs(x), Math.Abs(y))); }
                    var n = Math.Min(maxWidth, Math.Max(s.Width, s.Height)); ext *= 1.02;
                    return Render(s, n, n, (px, py) => { var x = ((px + 0.5) / n * 2 - 1) * ext; var y = (1 - (py + 0.5) / n * 2) * ext; return InvStereo(x, y, lat0, lon0); });
                }
                case Kind.TransverseMercator:
                {
                    // spherical transverse Mercator: the cylinder touches the central meridian of the picture, so north-south strips stay true in shape
                    var lon0 = s.CenterLon * D2R; double xe = 0, yn = 0, ys = 0;
                    foreach (var (la, lo) in new[] { (s.LatNorth, s.LonWest), (s.LatNorth, s.LonEast), (s.LatSouth, s.LonWest), (s.LatSouth, s.LonEast), (s.LatNorth, s.CenterLon), (s.LatSouth, s.CenterLon) })
                    { var (x, y) = TransverseMerc(la * D2R, lo * D2R, lon0); xe = Math.Max(xe, Math.Abs(x)); yn = Math.Max(yn, y); ys = Math.Min(ys, y); }
                    var w = Math.Min(maxWidth, Math.Max(s.Width, s.Height)); var h = Math.Max(1, (int)Math.Round(w * (yn - ys) / (2 * xe)));
                    return Render(s, w, h, (px, py) => { var x = ((px + 0.5) / w * 2 - 1) * xe; var y = yn - (py + 0.5) / h * (yn - ys); return InvTransverseMerc(x, y, lon0); });
                }
                default:
                {
                    var lat0 = s.CenterLat * D2R; var lon0 = s.CenterLon * D2R; var n = Math.Min(maxWidth, Math.Max(s.Width, s.Height));
                    return Render(s, n, n, (px, py) =>
                    {
                        var x = (px + 0.5) / n * 2 - 1; var y = 1 - (py + 0.5) / n * 2; var rho = Math.Sqrt(x * x + y * y); if (rho > 1) return (double.NaN, double.NaN);
                        var c = Math.Asin(rho); if (rho < 1e-12) return (lat0 * R2D, lon0 * R2D);
                        var lat = Math.Asin(Math.Cos(c) * Math.Sin(lat0) + y * Math.Sin(c) * Math.Cos(lat0) / rho);
                        var lon = lon0 + Math.Atan2(x * Math.Sin(c), rho * Math.Cos(lat0) * Math.Cos(c) - y * Math.Sin(lat0) * Math.Sin(c));
                        return (lat * R2D, lon * R2D);
                    });
                }
            }
        }

        /// <summary>Spherical transverse Mercator (unit sphere, radians): x along the equator of the rotated cylinder, y along the central meridian.</summary>
        public static (double X, double Y) TransverseMerc(double lat, double lon, double lon0)
        {
            var b = Math.Cos(lat) * Math.Sin(lon - lon0); return (0.5 * Math.Log((1 + b) / (1 - b)), Math.Atan2(Math.Tan(lat), Math.Cos(lon - lon0)));
        }

        /// <summary>Inverse of <see cref="TransverseMerc"/>: result in degrees.</summary>
        public static (double Lat, double Lon) InvTransverseMerc(double x, double y, double lon0)
        {
            var lat = Math.Asin(Math.Sin(y) / Math.Cosh(x)); var lon = lon0 + Math.Atan2(Math.Sinh(x), Math.Cos(y)); return (lat * R2D, lon * R2D);
        }

        private static double Merc(double latDeg) => Math.Log(Math.Tan(Math.PI / 4 + latDeg * D2R / 2));
        private static double InvMerc(double y) => (2 * Math.Atan(Math.Exp(y)) - Math.PI / 2) * R2D;

        /// <summary>Forward stereographic projection on the unit sphere, centred on (lat0, lon0), all in radians.</summary>
        public static (double X, double Y) Stereo(double lat, double lon, double lat0, double lon0)
        {
            var k = 2 / (1 + Math.Sin(lat0) * Math.Sin(lat) + Math.Cos(lat0) * Math.Cos(lat) * Math.Cos(lon - lon0));
            return (k * Math.Cos(lat) * Math.Sin(lon - lon0), k * (Math.Cos(lat0) * Math.Sin(lat) - Math.Sin(lat0) * Math.Cos(lat) * Math.Cos(lon - lon0)));
        }

        /// <summary>Inverse of <see cref="Stereo"/>: the centre is given in radians, the result in degrees.</summary>
        public static (double Lat, double Lon) InvStereo(double x, double y, double lat0, double lon0)
        {
            var rho = Math.Sqrt(x * x + y * y); if (rho < 1e-12) return (lat0 * R2D, lon0 * R2D);
            var c = 2 * Math.Atan(rho / 2);
            var lat = Math.Asin(Math.Cos(c) * Math.Sin(lat0) + y * Math.Sin(c) * Math.Cos(lat0) / rho);
            var lon = lon0 + Math.Atan2(x * Math.Sin(c), rho * Math.Cos(lat0) * Math.Cos(c) - y * Math.Sin(lat0) * Math.Sin(c));
            return (lat * R2D, lon * R2D);
        }

        private static Result Render(Source s, int w, int h, Func<int, int, (double Lat, double Lon)> inverse)
        {
            var o = new byte[w * h * s.Channels];
            for (var py = 0; py < h; py++)
                for (var px = 0; px < w; px++)
                {
                    var (lat, lon) = inverse(px, py); if (double.IsNaN(lat)) continue;
                    while (lon < s.LonWest - 180) lon += 360;
                    while (lon > s.LonWest + 180) lon -= 360;
                    var fx = (lon - s.LonWest) / s.DegPerPixelX - 0.5; var fy = (s.LatNorth - lat) / s.DegPerPixelY - 0.5;
                    if (fx < -0.5 || fy < -0.5 || fx > s.Width - 0.5 || fy > s.Height - 0.5) continue;
                    var x0 = (int)Math.Floor(fx); var y0 = (int)Math.Floor(fy); var ax = fx - x0; var ay = fy - y0;
                    for (var c = 0; c < s.Channels; c++)
                    {
                        double V(int xx, int yy) { xx = Math.Clamp(xx, 0, s.Width - 1); yy = Math.Clamp(yy, 0, s.Height - 1); return s.Pixels[(yy * s.Width + xx) * s.Channels + c]; }
                        var v = V(x0, y0) * (1 - ax) * (1 - ay) + V(x0 + 1, y0) * ax * (1 - ay) + V(x0, y0 + 1) * (1 - ax) * ay + V(x0 + 1, y0 + 1) * ax * ay;
                        o[(py * w + px) * s.Channels + c] = (byte)Math.Clamp(Math.Round(v), 0, 255);
                    }
                }
            return new Result(o, w, h, (px, py) => { var (la, lo) = inverse(px, py); return double.IsNaN(la) ? null : (la, lo); });
        }
    }
}
