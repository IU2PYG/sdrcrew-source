using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>A small reader of non-interlaced PNG pictures (grey, colour, palette, with or without alpha; 1 to 16 bit), samples scaled to 0..1.</summary>
    internal static class PngReader
    {
        public sealed record Picture(int Width, int Height, int Channels, float[] Samples);

        public static Picture Read(byte[] data)
        {
            if (data.Length < 33 || data[0] != 0x89 || data[1] != 'P') throw new InvalidDataException("not a PNG");
            int width = 0, height = 0, depth = 0, colour = 0; byte[]? palette = null;
            var packed = new MemoryStream();
            for (var at = 8; at + 8 <= data.Length;)
            {
                var length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
                var type = System.Text.Encoding.ASCII.GetString(data, at + 4, 4);
                if (length < 0 || at + 12L + length > data.Length) break;
                var body = data.AsSpan(at + 8, length);
                if (type == "IHDR")
                {
                    width = BinaryPrimitives.ReadInt32BigEndian(body); height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                    depth = body[8]; colour = body[9];
                    if (body[12] != 0) throw new InvalidDataException("interlaced PNG");
                }
                else if (type == "PLTE") palette = body.ToArray();
                else if (type == "IDAT") packed.Write(body);
                else if (type == "IEND") break;
                at += 12 + length;
            }
            var samples = colour switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
            if (width <= 0 || height <= 0 || (long)width * height > 250_000_000 || depth is not (1 or 2 or 4 or 8 or 16)) throw new InvalidDataException("unsupported PNG");
            var stride = (int)(((long)width * samples * depth + 7) / 8);
            var step = Math.Max(1, samples * depth / 8);
            packed.Position = 0;
            using var inflate = new ZLibStream(packed, CompressionMode.Decompress);
            var previous = new byte[stride]; var line = new byte[stride];
            var channels = colour == 3 ? 3 : samples;
            var result = new float[(long)width * height * channels];
            var max = (float)((1 << depth) - 1);
            for (var y = 0; y < height; y++)
            {
                var filter = inflate.ReadByte();
                inflate.ReadExactly(line);
                for (var i = 0; i < stride; i++)
                {
                    int a = i >= step ? line[i - step] : 0, b = previous[i], c = i >= step ? previous[i - step] : 0;
                    var add = filter switch { 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, c), _ => 0 };
                    line[i] = (byte)(line[i] + add);
                }
                for (var x = 0; x < width; x++)
                {
                    var o = ((long)y * width + x) * channels;
                    for (var s = 0; s < samples; s++)
                    {
                        var k = x * samples + s;
                        var v = depth == 16 ? line[2 * k] << 8 | line[2 * k + 1]
                            : depth == 8 ? line[k]
                            : (line[k * depth / 8] >> (8 - depth - k * depth % 8)) & ((1 << depth) - 1);
                        if (colour != 3) result[o + s] = v / max;
                        else for (var p = 0; p < 3; p++) result[o + p] = palette != null && v * 3 + p < palette.Length ? palette[v * 3 + p] / 255f : 0;
                    }
                }
                (previous, line) = (line, previous);
            }
            return new Picture(width, height, channels, result);
        }

        private static int Paeth(int a, int b, int c)
        {
            var p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }
    }
}
