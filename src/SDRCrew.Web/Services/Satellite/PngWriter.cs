using System;
using System.IO;
using System.IO.Compression;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>Minimal PNG writer: 8-bit grayscale or RGB, no dependencies.</summary>
    public static class PngWriter
    {
        private static readonly uint[] Table = BuildTable();
        private static uint[] BuildTable() { var t = new uint[256]; for (uint n = 0; n < 256; n++) { var c = n; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; t[n] = c; } return t; }
        private static uint Crc(byte[] type, byte[] data)
        {
            var c = 0xFFFFFFFFu;
            foreach (var b in type) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
            foreach (var b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFFu;
        }
        private static void Chunk(Stream s, string type, byte[] data)
        {
            var t = System.Text.Encoding.ASCII.GetBytes(type);
            var len = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length); s.Write(len, 0, 4);
            s.Write(t, 0, t.Length); s.Write(data, 0, data.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, Crc(t, data)); s.Write(len, 0, 4);
        }

        /// <param name="pixels">width*height*channels bytes, row by row; channels is 1 (gray) or 3 (RGB)</param>
        public static void Save(string path, byte[] pixels, int width, int height, int channels = 1)
        {
            using var fs = File.Create(path);
            fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
            var ihdr = new byte[13];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0), (uint)width);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)height);
            ihdr[8] = 8; ihdr[9] = (byte)(channels == 3 ? 2 : 0);
            Chunk(fs, "IHDR", ihdr);
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, true))
            {
                var row = new byte[width * channels + 1];
                for (var y = 0; y < height; y++) { row[0] = 0; Buffer.BlockCopy(pixels, y * width * channels, row, 1, width * channels); z.Write(row, 0, row.Length); }
            }
            Chunk(fs, "IDAT", ms.ToArray());
            Chunk(fs, "IEND", Array.Empty<byte>());
        }
        /// <summary>16-bit gray or RGB, row by row (<paramref name="pixels"/> holds width*height*channels values; channels is 1 or 3, interleaved for RGB).</summary>
        public static void Save16(string path, ushort[] pixels, int width, int height, int channels = 1)
        {
            using var fs = File.Create(path);
            fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
            var ihdr = new byte[13];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0), (uint)width);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)height);
            ihdr[8] = 16; ihdr[9] = (byte)(channels == 3 ? 2 : 0);
            Chunk(fs, "IHDR", ihdr);
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, true))
            {
                var n = width * channels; var row = new byte[n * 2 + 1];
                for (var y = 0; y < height; y++)
                {
                    row[0] = 0; var o = y * n;
                    for (var i = 0; i < n; i++) { var v = pixels[o + i]; row[1 + 2 * i] = (byte)(v >> 8); row[2 + 2 * i] = (byte)v; }
                    z.Write(row, 0, row.Length);
                }
            }
            Chunk(fs, "IDAT", ms.ToArray());
            Chunk(fs, "IEND", Array.Empty<byte>());
        }
    }
}
