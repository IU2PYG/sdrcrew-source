using System;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class MapProjectionTests
{
    /// <summary>A picture whose red channel is the longitude and green the latitude (scaled to 0..255), so that after any projection each pixel can be checked against where it claims to be.</summary>
    private static MapProjection.Source Grid(double lonW, double latN, double dLon, double dLat, int w, int h)
    {
        var px = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var lon = lonW + (x + 0.5) * dLon; var lat = latN - (y + 0.5) * dLat;
                px[(y * w + x) * 3] = (byte)Math.Round((lon - lonW) / (w * dLon) * 255); px[(y * w + x) * 3 + 1] = (byte)Math.Round((latN - lat) / (h * dLat) * 255);
            }
        return new MapProjection.Source(px, w, h, 3, lonW, latN, dLon, dLat);
    }

    [Theory]
    [InlineData(MapProjection.Kind.Mercator)]
    [InlineData(MapProjection.Kind.Stereographic)]
    [InlineData(MapProjection.Kind.Orthographic)]
    [InlineData(MapProjection.Kind.TransverseMercator)]
    public void Every_output_pixel_shows_the_value_of_the_place_it_claims_to_be(MapProjection.Kind kind)
    {
        var s = Grid(5, 50, 0.05, 0.04, 400, 300); var r = MapProjection.Reproject(s, kind, 400); var bad = 0; var tested = 0;
        for (var y = 3; y < r.Height - 3; y += 2)
            for (var x = 3; x < r.Width - 3; x += 2)
            {
                var g = r.ToGeo(x, y); if (g == null) continue; var (lat, lon) = g.Value;
                if (lon < s.LonWest + 0.2 || lon > s.LonEast - 0.2 || lat > s.LatNorth - 0.2 || lat < s.LatSouth + 0.2) continue;
                tested++;
                var expR = (lon - s.LonWest) / (s.Width * s.DegPerPixelX) * 255; var expG = (s.LatNorth - lat) / (s.Height * s.DegPerPixelY) * 255;
                if (Math.Abs(r.Pixels[(y * r.Width + x) * 3] - expR) > 2.5 || Math.Abs(r.Pixels[(y * r.Width + x) * 3 + 1] - expG) > 2.5) bad++;
            }
        Assert.True(tested > 100, $"tested {tested}");
        Assert.Equal(0, bad);
    }

    [Fact]
    public void Mercator_rows_follow_the_projection_formula()
    {
        var s = Grid(0, 60, 0.1, 0.05, 200, 400); var r = MapProjection.Reproject(s, MapProjection.Kind.Mercator, 200);
        // the middle row of a Mercator picture is not the middle latitude: it is the latitude whose Mercator ordinate is halfway
        var (lat, _) = r.ToGeo(100, r.Height / 2)!.Value;
        var yN = Math.Log(Math.Tan(Math.PI / 4 + 60 * Math.PI / 360)); var yS = Math.Log(Math.Tan(Math.PI / 4 + 40 * Math.PI / 360)); var yMid = (yN + yS) / 2;
        Assert.Equal((2 * Math.Atan(Math.Exp(yMid)) - Math.PI / 2) * 180 / Math.PI, lat, 1);
        Assert.True(lat > 50.5 && lat < 51.5);
    }

    [Fact]
    public void Stereographic_round_trip()
    {
        var lat0 = 45 * Math.PI / 180; var lon0 = 10 * Math.PI / 180;
        foreach (var (la, lo) in new[] { (50.0, 12.0), (40.0, 5.0), (60.0, 30.0), (45.0, 10.0) })
        {
            var (x, y) = MapProjection.Stereo(la * Math.PI / 180, lo * Math.PI / 180, lat0, lon0); var (la2, lo2) = MapProjection.InvStereo(x, y, lat0, lon0);
            Assert.Equal(la, la2, 9);
            Assert.Equal(lo, lo2, 9);
        }
    }

    [Fact]
    public void Transverse_mercator_matches_known_points_and_inverts()
    {
        // on the central meridian x = 0 and y = latitude; on the equator x = longitude offset (spherical formulas, Snyder 8-1..8-4)
        var (x0, y0) = MapProjection.TransverseMerc(40 * Math.PI / 180, 10 * Math.PI / 180, 10 * Math.PI / 180); Assert.Equal(0, x0, 12); Assert.Equal(40 * Math.PI / 180, y0, 12);
        var (x1, y1) = MapProjection.TransverseMerc(0, 15 * Math.PI / 180, 10 * Math.PI / 180); Assert.Equal(0.5 * Math.Log((1 + Math.Sin(5 * Math.PI / 180)) / (1 - Math.Sin(5 * Math.PI / 180))), x1, 12); Assert.Equal(0, y1, 12);
        foreach (var (la, lo) in new[] { (45.0, 12.0), (-30.0, 8.5), (60.0, -5.0) })
        {
            var (x, y) = MapProjection.TransverseMerc(la * Math.PI / 180, lo * Math.PI / 180, 10 * Math.PI / 180); var (la2, lo2) = MapProjection.InvTransverseMerc(x, y, 10 * Math.PI / 180);
            Assert.Equal(la, la2, 9); Assert.Equal(lo, lo2, 9);
        }
    }
}
