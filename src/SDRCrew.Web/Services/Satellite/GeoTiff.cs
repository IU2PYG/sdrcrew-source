using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Minimal GeoTIFF writer (uncompressed 8-bit, gray or RGB, geographic WGS 84 / EPSG:4326, pixel-is-area) so that a projected satellite picture opens in QGIS and other GIS programs
    /// in the right place. The pixel size may differ in the two directions (the pictures here are plate carrée stretched by the cosine of the middle latitude).
    /// </summary>
    public static class GeoTiff
    {
        public static void Write(string path, byte[] pixels, int width, int height, int channels, double lonWest, double latNorth, double degPerPixelX, double degPerPixelY)
        {
            if (channels != 1 && channels != 3) throw new ArgumentException("1 or 3 channels");
            if (pixels.Length < width * height * channels) throw new ArgumentException("pixels too short");
            using var fs = File.Create(path); using var bw = new BinaryWriter(fs);
            // layout: header (8) | image data | extra values (bits per sample, scale, tiepoint, geokeys) | IFD
            var dataLen = (long)width * height * channels;
            bw.Write((byte)'I'); bw.Write((byte)'I'); bw.Write((ushort)42); bw.Write(0u); // IFD offset patched below
            bw.Write(pixels, 0, (int)dataLen);
            if ((fs.Position & 1) != 0) bw.Write((byte)0);
            var bpsOff = (uint)fs.Position; for (var i = 0; i < channels; i++) bw.Write((ushort)8);
            var scaleOff = (uint)fs.Position; bw.Write(degPerPixelX); bw.Write(degPerPixelY); bw.Write(0.0);
            var tieOff = (uint)fs.Position; bw.Write(0.0); bw.Write(0.0); bw.Write(0.0); bw.Write(lonWest); bw.Write(latNorth); bw.Write(0.0);
            var keyOff = (uint)fs.Position;
            ushort[] keys = { 1, 1, 0, 3, 1024, 0, 1, 2, 1025, 0, 1, 1, 2048, 0, 1, 4326 }; foreach (var k in keys) bw.Write(k);
            var ifdOff = (uint)fs.Position;
            var entries = new List<(ushort Tag, ushort Type, uint Count, uint Value)>
            {
                (256, 4, 1, (uint)width), (257, 4, 1, (uint)height),
                (258, 3, (uint)channels, channels == 1 ? 8u : bpsOff),
                (259, 3, 1, 1), (262, 3, 1, channels == 1 ? 1u : 2u),
                (273, 4, 1, 8), (277, 3, 1, (uint)channels), (278, 3, 1, (uint)height),
                (279, 4, 1, (uint)dataLen), (284, 3, 1, 1),
                (33550, 12, 3, scaleOff), (33922, 12, 6, tieOff), (34735, 3, (uint)keys.Length, keyOff),
            };
            bw.Write((ushort)entries.Count);
            foreach (var (tag, type, count, value) in entries)
            {
                bw.Write(tag); bw.Write(type); bw.Write(count);
                if (type == 3 && count == 1) { bw.Write((ushort)value); bw.Write((ushort)0); } else bw.Write(value);
            }
            bw.Write(0u);
            fs.Position = 4; bw.Write(ifdOff);
        }

        public sealed record Raster(byte[] Pixels, int Width, int Height, int Channels, double LonWest, double LatNorth, double DegPerPixelX, double DegPerPixelY);

        /// <summary>Reads a file written by <see cref="Write"/> (uncompressed 8-bit, single strip); null for anything else.</summary>
        public static Raster? Read(string path)
        {
            try
            {
                var b = File.ReadAllBytes(path); if (b.Length < 16 || b[0] != 'I' || b[1] != 'I' || BitConverter.ToUInt16(b, 2) != 42) return null;
                var ifd = (int)BitConverter.ToUInt32(b, 4); var n = BitConverter.ToUInt16(b, ifd); var t = new Dictionary<int, (int Type, uint Count, uint Value)>();
                for (var i = 0; i < n; i++) { var o = ifd + 2 + i * 12; t[BitConverter.ToUInt16(b, o)] = (BitConverter.ToUInt16(b, o + 2), BitConverter.ToUInt32(b, o + 4), BitConverter.ToUInt32(b, o + 8)); }
                if (!t.TryGetValue(256, out var w) || !t.TryGetValue(257, out var h) || !t.TryGetValue(277, out var spp) || !t.TryGetValue(273, out var off) || !t.TryGetValue(33550, out var sc) || !t.TryGetValue(33922, out var tp)) return null;
                if (!t.TryGetValue(259, out var comp) || (comp.Value & 0xFFFF) != 1) return null;
                var ch = (int)(spp.Value & 0xFFFF); var len = (int)(w.Value * h.Value) * ch; if (off.Value + len > b.Length) return null;
                var px = new byte[len]; Buffer.BlockCopy(b, (int)off.Value, px, 0, len);
                return new Raster(px, (int)w.Value, (int)h.Value, ch, BitConverter.ToDouble(b, (int)tp.Value + 24), BitConverter.ToDouble(b, (int)tp.Value + 32), BitConverter.ToDouble(b, (int)sc.Value), BitConverter.ToDouble(b, (int)sc.Value + 8));
            }
            catch { return null; }
        }
    }
}
