using System;
using System.Collections.Generic;
using System.IO;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class ShapefileTests
{
    private static void BigEndian(BinaryWriter w, int v) { w.Write((byte)(v >> 24)); w.Write((byte)(v >> 16)); w.Write((byte)(v >> 8)); w.Write((byte)v); }

    /// <summary>A shapefile with one polyline of two parts and one point, built following the ESRI layout.</summary>
    private static byte[] Build()
    {
        var ms = new MemoryStream(); var w = new BinaryWriter(ms);
        BigEndian(w, 9994); for (var i = 0; i < 5; i++) BigEndian(w, 0); BigEndian(w, 0); w.Write(1000); w.Write(3); for (var i = 0; i < 8; i++) w.Write(0.0);
        // record 1: polyline, 2 parts (3 + 2 points)
        var pts = new[] { (10.0, 40.0), (11.0, 41.0), (12.0, 40.5), (20.0, 30.0), (21.0, 31.0) }; var len = 44 + 8 + 16 * pts.Length;
        BigEndian(w, 1); BigEndian(w, len / 2); w.Write(3); for (var i = 0; i < 4; i++) w.Write(0.0); w.Write(2); w.Write(pts.Length); w.Write(0); w.Write(3); foreach (var (x, y) in pts) { w.Write(x); w.Write(y); }
        // record 2: point
        BigEndian(w, 2); BigEndian(w, 20 / 2); w.Write(1); w.Write(15.5); w.Write(35.25);
        var b = ms.ToArray(); var total = b.Length / 2; b[24] = (byte)(total >> 24); b[25] = (byte)(total >> 16); b[26] = (byte)(total >> 8); b[27] = (byte)total; return b;
    }

    [Fact]
    public void Reads_polyline_parts_and_points()
    {
        var p = Path.Combine(Path.GetTempPath(), "shp_" + Guid.NewGuid().ToString("N") + ".shp"); File.WriteAllBytes(p, Build());
        try
        {
            var s = Shapefile.Read(p); Assert.Equal(2, s.Count);
            Assert.Equal(3, s[0].Type); Assert.Equal(2, s[0].Parts.Count); Assert.Equal(3, s[0].Parts[0].Count); Assert.Equal((12.0, 40.5), s[0].Parts[0][2]); Assert.Equal((21.0, 31.0), s[0].Parts[1][1]);
            Assert.Equal((15.5, 35.25), s[1].Parts[0][0]);
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public void Refuses_other_files() { var p = Path.Combine(Path.GetTempPath(), "shp_" + Guid.NewGuid().ToString("N")); File.WriteAllBytes(p, new byte[200]); try { Assert.Throws<InvalidDataException>(() => Shapefile.Read(p)); } finally { File.Delete(p); } }

    [Fact]
    public void Overlay_draws_lines_points_and_skips_the_date_line_jump()
    {
        var px = new byte[100 * 50 * 3]; (double, double)? Map(double lon, double lat) => lon < 0 || lon > 40 ? null : ((lon / 40) * 100, (50 - lat) );
        var shapes = new[] { new Shapefile.Shape(3, new[] { (IReadOnlyList<(double, double)>)new[] { (0.0, 25.0), (15.0, 25.0) } }), new Shapefile.Shape(1, new[] { (IReadOnlyList<(double, double)>)new[] { (30.0, 10.0) } }),
                             new Shapefile.Shape(3, new[] { (IReadOnlyList<(double, double)>)new[] { (1.0, 5.0), (39.0, 5.0) } }) };
        Shapefile.Overlay(px, 100, 50, 3, shapes, (lo, la) => Map(lo, la), 255, 0, 0);
        bool Red(int x, int y) => px[(y * 100 + x) * 3] == 255 && px[(y * 100 + x) * 3 + 1] == 0;
        Assert.True(Red(20, 25)); Assert.True(Red(75, 40));            // the line at lat 25 (row 25) and the point (30, 10) -> (75, 40)
        Assert.False(Red(60, 25));                                    // the first line ends at lon 15 = x 37
        Assert.False(Red(50, 45));                                    // the long segment jumps more than half the width: not drawn
    }
}
