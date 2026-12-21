using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// TUBIN (TU Berlin) X-band imagery, ported from SatDump's <c>tubsat_support</c> plugin (GPL-3, credited in the program): frames of 552 bytes (sync marker first), the visible-camera channel
    /// (byte 4 = 0x20) carries chunks of a file (file id in bytes 18-19, chunk counter in 21-24, 512 data bytes from byte 38), checked with a CRC-16 (CCITT, initial value FFFF) over bytes 8..549. The
    /// file is a PNG that noise often damages, so <see cref="RepairPng"/> rebuilds a valid one from the chunks whose CRC holds; when that fails the bytes are read as raw 16-bit pixels
    /// (912x688, or 3664x2748 for bigger files, starting 127 words in) and the Bayer mosaic (GBRG) is turned into colour by nearest neighbour.
    /// NOT verified on a real recording: the only TUBIN recording in the public archive is S-band and we could not decode it, so this has only been tested on frames built from the layout in the source.
    /// </summary>
    public static class TubinXband
    {
        private const int Frame = 552, Payload = 514 - 2;

        public static ushort Crc16(ReadOnlySpan<byte> d)
        {
            ushort c = 0xFFFF;
            foreach (var b in d) { c ^= (ushort)(b << 8); for (var i = 0; i < 8; i++) c = (c & 0x8000) != 0 ? (ushort)((c << 1) ^ 0x1021) : (ushort)(c << 1); }
            return c;
        }

        private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n => { var c = (uint)n; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; return c; }).ToArray();
        private static uint Crc32(ReadOnlySpan<byte> d) { var c = 0xFFFFFFFFu; foreach (var b in d) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8); return c ^ 0xFFFFFFFFu; }
        private static uint Be32(byte[] d, int i) => (uint)(d[i] << 24 | d[i + 1] << 16 | d[i + 2] << 8 | d[i + 3]);

        /// <summary>True when the frame passes its CRC (or the check is off) and carries visible imagery.</summary>
        public static bool Looks(byte[] f) => f.Length >= Frame && f[0] == 0x1A && f[1] == 0xCF && f[2] == 0xFC && f[3] == 0x1D && f[4] == 0x20;

        /// <summary>True when the file is made of 552-byte frames that mostly carry the TUBIN visible channel (looked at on its first 400 frames).</summary>
        public static bool LooksFile(string path)
        {
            try
            {
                using var fs = File.OpenRead(path); if (fs.Length < Frame * 20 || fs.Length % Frame != 0) return false;
                var f = new byte[Frame]; var n = 0; var ok = 0;
                while (n < 400 && fs.ReadAtLeast(f, Frame, throwOnEndOfStream: false) == Frame) { n++; if (Looks(f) && Crc16(f.AsSpan(8, Frame - 2 - 8)) == (ushort)((f[Frame - 2] << 8) | f[Frame - 1])) ok++; }
                return ok >= 10 && ok * 4 >= n;
            }
            catch { return false; }
        }

        /// <summary>Chunks of every file id from the frames of a file of 552-byte frames; the data of a missing chunk stays zero.</summary>
        public static Dictionary<int, byte[]> Files(string path, bool checkCrc = true)
        {
            var files = new Dictionary<int, byte[]>(); var f = new byte[Frame];
            using var fs = new BufferedStream(File.OpenRead(path), 1 << 20);
            while (fs.ReadAtLeast(f, Frame, throwOnEndOfStream: false) == Frame)
            {
                if (!Looks(f)) continue;
                if (checkCrc && Crc16(f.AsSpan(8, Frame - 2 - 8)) != (ushort)((f[Frame - 2] << 8) | f[Frame - 1])) continue;
                var chunk = (long)Be32(f, 21); var id = (f[18] << 8) | f[19];
                if (chunk * Payload > 67108864) continue;
                var need = (int)(chunk * Payload + Payload);
                if (!files.TryGetValue(id, out var buf)) files[id] = buf = new byte[need];
                else if (buf.Length < need) { Array.Resize(ref buf, need); files[id] = buf; }
                Buffer.BlockCopy(f, 38, buf, (int)(chunk * Payload), Payload);
            }
            return files;
        }

        /// <summary>SatDump's png_fix: keeps IHDR, tEXt, the IDAT chunks up to the first damaged one, and IEND, each only if its CRC-32 holds. Returns false (and the input as is) when the data is not a PNG; the second value says whether IHDR, IDAT and IEND were all found.</summary>
        public static (bool IsPng, bool Complete, byte[] Data) RepairPng(byte[] d)
        {
            byte[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            if (d.Length < 8 || !d.AsSpan(0, 8).SequenceEqual(sig)) return (false, true, d);
            var o = new List<byte>(d.Length); o.AddRange(sig);
            bool ihdr = false, idat = false, iend = false, bad = false;
            for (var i = 8; i + 12 <= d.Length; i++)
            {
                var len = Be32(d, i); if (len + 4 > (uint)(d.Length - i) || len > 2147483647u) continue;
                var type = System.Text.Encoding.ASCII.GetString(d, i + 4, 4);
                if (type is not ("IHDR" or "tEXt" or "IDAT" or "IEND")) continue;
                if (i + 12 + (long)len > d.Length) continue;
                var ok = len == 0 || Be32(d, i + 8 + (int)len) == Crc32(d.AsSpan(i + 4, 4 + (int)len));
                if (type == "IDAT") { if (ok && !bad) idat = true; else { bad = true; continue; } }
                else if (!ok) continue;
                if (type == "IHDR") ihdr = true; if (type == "IEND") iend = true;
                for (var k = 0; k < 12 + (int)len; k++) o.Add(d[i + k]);
            }
            return (true, ihdr && idat && iend, o.ToArray());
        }

        /// <summary>Plain PNG reader for non-interlaced grey (8/16 bit) and RGB images; returns 16-bit grey (luma of RGB not taken: the first channel).</summary>
        public static ushort[]? LoadPngGray(byte[] png, out int width, out int height)
        {
            width = height = 0;
            try
            {
                int bit = 0, ct = 0, p = 8; var idat = new MemoryStream();
                while (p + 12 <= png.Length)
                {
                    var len = (int)Be32(png, p); var type = System.Text.Encoding.ASCII.GetString(png, p + 4, 4);
                    if (len < 0 || p + 12 + len > png.Length) break;
                    if (type == "IHDR") { width = (int)Be32(png, p + 8); height = (int)Be32(png, p + 12); bit = png[p + 16]; ct = png[p + 17]; if (png[p + 20] != 0) return null; }
                    else if (type == "IDAT") idat.Write(png, p + 8, len);
                    else if (type == "IEND") break;
                    p += 12 + len;
                }
                if (width <= 0 || height <= 0 || width * (long)height > 64_000_000 || (bit != 8 && bit != 16)) return null;
                var ch = ct switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 }; if (ch == 0) return null;
                var bpp = ch * bit / 8; var stride = width * bpp; var raw = new byte[(stride + 1) * height];
                idat.Position = 0; using (var z = new ZLibStream(idat, CompressionMode.Decompress)) { var got = 0; int n; while (got < raw.Length && (n = z.Read(raw, got, raw.Length - got)) > 0) got += n; }
                var img = new byte[stride * height];
                for (var y = 0; y < height; y++)
                {
                    var f = raw[y * (stride + 1)]; var s = y * (stride + 1) + 1; var d = y * stride;
                    for (var x = 0; x < stride; x++)
                    {
                        int a = x >= bpp ? img[d + x - bpp] : 0, b = y > 0 ? img[d - stride + x] : 0, c = x >= bpp && y > 0 ? img[d - stride + x - bpp] : 0;
                        int v = raw[s + x];
                        v += f switch { 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, c), _ => 0 };
                        img[d + x] = (byte)v;
                    }
                }
                var o = new ushort[width * height];
                for (var i = 0; i < o.Length; i++) o[i] = bit == 16 ? (ushort)((img[i * bpp] << 8) | img[i * bpp + 1]) : (ushort)(img[i * bpp] * 257);
                return o;
            }
            catch { return null; }
        }
        private static int Paeth(int a, int b, int c) { var p = a + b - c; var pa = Math.Abs(p - a); var pb = Math.Abs(p - b); var pc = Math.Abs(p - c); return pa <= pb && pa <= pc ? a : pb <= pc ? b : c; }

        /// <summary>libdc1394 nearest-neighbour demosaic for the GBRG mosaic (as SatDump calls it): interleaved RGB, the last row and column black.</summary>
        public static ushort[] DebayerGbrg(ushort[] bayer, int sx, int sy)
        {
            var rgb = new ushort[sx * sy * 3]; var blue = -1; var startWithGreen = true; var step = sx;
            var bi = 0; var ri = 1; var width = sx - 1; var height = sy - 1;
            for (; height-- > 0; bi += step, ri += 3 * sx)
            {
                var end = bi + width;
                if (startWithGreen) { rgb[ri - blue] = bayer[bi + 1]; rgb[ri] = bayer[bi + step + 1]; rgb[ri + blue] = bayer[bi + step]; bi++; ri += 3; }
                if (blue > 0)
                    for (; bi <= end - 2; bi += 2, ri += 6)
                    { rgb[ri - 1] = bayer[bi]; rgb[ri] = bayer[bi + 1]; rgb[ri + 1] = bayer[bi + step + 1]; rgb[ri + 2] = bayer[bi + 2]; rgb[ri + 3] = bayer[bi + step + 2]; rgb[ri + 4] = bayer[bi + step + 1]; }
                else
                    for (; bi <= end - 2; bi += 2, ri += 6)
                    { rgb[ri + 1] = bayer[bi]; rgb[ri] = bayer[bi + 1]; rgb[ri - 1] = bayer[bi + step + 1]; rgb[ri + 4] = bayer[bi + 2]; rgb[ri + 3] = bayer[bi + step + 2]; rgb[ri + 2] = bayer[bi + step + 1]; }
                if (bi < end) { rgb[ri - blue] = bayer[bi]; rgb[ri] = bayer[bi + 1]; rgb[ri + blue] = bayer[bi + step + 1]; bi++; ri += 3; }
                bi -= width; ri -= width * 3; blue = -blue; startWithGreen = !startWithGreen;
            }
            return rgb;
        }

        /// <summary>Rebuilds the pictures of every file in a file of TUBIN X-band frames.</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null, bool checkCrc = true)
        {
            var saved = new List<string>(); Directory.CreateDirectory(outDir);
            foreach (var (id, data0) in Files(path, checkCrc))
            {
                var data = data0; if (data.Length <= 512 * 4) continue;
                var (isPng, complete, fixedPng) = RepairPng(data);
                ushort[]? img = null; int w = 0, h = 0;
                if (isPng && complete) img = LoadPngGray(fixedPng, out w, out h);
                if (img == null)
                {
                    log?.Invoke($"TUBIN {id}: raw");
                    var big = data.Length > (int)(912 * 688 * 2 * 1.3); (w, h) = big ? (3664, 2748) : (912, 688);
                    var need = (127 + w * h) * 2; if (data.Length < need) Array.Resize(ref data, need);
                    img = new ushort[w * h]; for (var i = 0; i < img.Length; i++) img[i] = (ushort)(data[(127 + i) * 2] | (data[(127 + i) * 2 + 1] << 8));   // little-endian words, as the C++ cast reads them
                }
                var dir = Path.Combine(outDir, "VIS_" + id); Directory.CreateDirectory(dir);
                PngWriter.Save16(Path.Combine(dir, "TUBIN_RAW.png"), img, w, h);
                PngWriter.Save16(Path.Combine(dir, "TUBIN_DEBAYER_RGB.png"), DebayerGbrg(img, w, h), w, h, 3);
                saved.Add(dir);
            }
            return saved;
        }
    }
}
