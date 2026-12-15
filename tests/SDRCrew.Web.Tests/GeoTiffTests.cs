using System;
using System.IO;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class GeoTiffTests
{
    private static ushort U16(byte[] b, int o) => BitConverter.ToUInt16(b, o);
    private static uint U32(byte[] b, int o) => BitConverter.ToUInt32(b, o);

    [Fact]
    public void Writes_a_readable_georeferenced_tiff()
    {
        var w = 40; var h = 30; var px = new byte[w * h * 3]; for (var i = 0; i < px.Length; i++) px[i] = (byte)(i * 7);
        var path = Path.Combine(Path.GetTempPath(), "geotiff_test_" + Guid.NewGuid().ToString("N") + ".tif");
        try
        {
            GeoTiff.Write(path, px, w, h, 3, 8.5, 46.25, 0.02, 0.015);
            var b = File.ReadAllBytes(path);
            Assert.Equal((byte)'I', b[0]); Assert.Equal(42, U16(b, 2));
            var ifd = (int)U32(b, 4); var n = U16(b, ifd); var tags = new System.Collections.Generic.Dictionary<int, (int Type, uint Count, uint Value)>();
            for (var i = 0; i < n; i++) { var o = ifd + 2 + i * 12; tags[U16(b, o)] = (U16(b, o + 2), U32(b, o + 4), U32(b, o + 8)); }
            Assert.Equal((uint)w, tags[256].Value); Assert.Equal((uint)h, tags[257].Value); Assert.Equal(3u, tags[277].Count == 1 ? (uint)(tags[277].Value & 0xFFFF) : 0);
            // image data where the strip offset says
            var off = (int)tags[273].Value; Assert.Equal(px[0], b[off]); Assert.Equal(px[^1], b[off + px.Length - 1]);
            // pixel scale and tiepoint
            var sc = (int)tags[33550].Value; Assert.Equal(0.02, BitConverter.ToDouble(b, sc), 12); Assert.Equal(0.015, BitConverter.ToDouble(b, sc + 8), 12);
            var tp = (int)tags[33922].Value; Assert.Equal(8.5, BitConverter.ToDouble(b, tp + 24), 12); Assert.Equal(46.25, BitConverter.ToDouble(b, tp + 32), 12);
            // geokeys: geographic, pixel is area, EPSG 4326
            var gk = (int)tags[34735].Value; Assert.Equal(4326, U16(b, gk + 8 + 2 * 8 + 6));
            File.Copy(path, Path.Combine(Path.GetTempPath(), "geotiff_check.tif"), true);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void Read_gives_back_what_Write_wrote()
    {
        var w = 25; var h = 17; var px = new byte[w * h * 3]; for (var i = 0; i < px.Length; i++) px[i] = (byte)(i * 11);
        var path = Path.Combine(Path.GetTempPath(), "geotiff_rt_" + Guid.NewGuid().ToString("N") + ".tif");
        try
        {
            GeoTiff.Write(path, px, w, h, 3, -12.25, 60.5, 0.031, 0.022);
            var r = GeoTiff.Read(path)!; Assert.NotNull(r);
            Assert.Equal(w, r.Width); Assert.Equal(h, r.Height); Assert.Equal(3, r.Channels); Assert.Equal(-12.25, r.LonWest, 12); Assert.Equal(60.5, r.LatNorth, 12);
            Assert.Equal(0.031, r.DegPerPixelX, 12); Assert.Equal(0.022, r.DegPerPixelY, 12); Assert.Equal(px, r.Pixels);
            Assert.Null(GeoTiff.Read(Path.ChangeExtension(path, ".nonexistent")));
        }
        finally { try { File.Delete(path); } catch { } }
    }
}
