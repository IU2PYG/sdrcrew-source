using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace SDRCrew.Web.Services
{
    // Minimal 8-bit truecolor (no alpha, no filtering) PNG writer - just enough to save SSTV
    // receptions without pulling in System.Drawing.Common (Windows-only, awkward outside the WPF
    // shell) or a third-party imaging package for a one-shot "write this RGB buffer" job.
    public static class PngEncoder
    {
        private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

        // rgb must be width*height*3 bytes, row-major, 3 bytes (R,G,B) per pixel.
        public static void WriteRgb24(Stream output, int width, int height, byte[] rgb)
        {
            if (rgb.Length != width * height * 3) throw new ArgumentException("buffer size doesn't match width*height*3");

            WriteChunk(output, "IHDR", BuildIhdr(width, height));

            using (var idat = new MemoryStream())
            {
                using (var zlib = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
                {
                    var stride = width * 3;
                    var row = new byte[stride + 1]; // leading filter-type byte (0 = None) per scanline
                    for (var y = 0; y < height; y++)
                    {
                        row[0] = 0;
                        Buffer.BlockCopy(rgb, y * stride, row, 1, stride);
                        zlib.Write(row, 0, row.Length);
                    }
                }
                WriteChunk(output, "IDAT", idat.ToArray());
            }

            WriteChunk(output, "IEND", Array.Empty<byte>());
        }

        public static void Write(string path, int width, int height, byte[] rgb)
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
            fs.Write(Signature);
            WriteRgb24(fs, width, height, rgb);
        }

        private static byte[] BuildIhdr(int width, int height)
        {
            var buf = new byte[13];
            WriteU32(buf, 0, (uint)width);
            WriteU32(buf, 4, (uint)height);
            buf[8] = 8;  // bit depth
            buf[9] = 2;  // color type 2 = truecolor (RGB)
            buf[10] = 0; // compression method (deflate, only valid value)
            buf[11] = 0; // filter method (only valid value)
            buf[12] = 0; // interlace: none
            return buf;
        }

        private static void WriteChunk(Stream output, string type, byte[] data)
        {
            var lenBuf = new byte[4];
            WriteU32(lenBuf, 0, (uint)data.Length);
            output.Write(lenBuf);

            var typeBytes = Encoding.ASCII.GetBytes(type);
            output.Write(typeBytes);
            output.Write(data);

            var crc = Crc32(typeBytes, data);
            var crcBuf = new byte[4];
            WriteU32(crcBuf, 0, crc);
            output.Write(crcBuf);
        }

        private static void WriteU32(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value >> 24);
            buf[offset + 1] = (byte)(value >> 16);
            buf[offset + 2] = (byte)(value >> 8);
            buf[offset + 3] = (byte)value;
        }

        // Standard PNG/zlib CRC-32 (polynomial 0xEDB88320), computed over type+data.
        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                var c = n;
                for (var k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        private static uint Crc32(byte[] type, byte[] data)
        {
            var c = 0xFFFFFFFFu;
            foreach (var b in type) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
            foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFFu;
        }
    }
}
