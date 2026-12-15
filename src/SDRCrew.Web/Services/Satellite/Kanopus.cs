using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>Kanopus-V X band: the recorder stream (3056 bytes a frame) and the PSS / MSS camera pictures inside it. Ported from SatDump's kanopus plugin (GPL-3).</summary>
    public static class Kanopus
    {
        public const int StreamBytes = 3056;
        private static readonly byte[] Noise =
        {
            0x55, 0xE2, 0xA4, 0x6A, 0x30, 0xA7, 0xDA, 0x16, 0x24, 0x86, 0x39, 0x07, 0x0D, 0x1D, 0xEC, 0x64, 0xF0, 0x3D, 0xD7, 0x66, 0x98, 0x08, 0x15, 0x94,
            0xA0, 0xBA, 0x5B, 0x22, 0x3E, 0x67, 0x40, 0x1B, 0x54, 0x3A, 0xB7, 0x2B, 0x9E, 0xB0, 0x4B, 0xD3, 0xB6, 0xF3, 0x8D, 0xF1, 0xE5, 0xC4, 0x27, 0x36
        };
        private static readonly int[] Order = { 1, 0, 3, 2, 5, 4, 7, 6 };

        /// <summary>One 3072-byte air frame (eight interleaved blocks of 384 bytes) to its 3056 bytes of stream.</summary>
        public static byte[] Unframe(ReadOnlySpan<byte> frame)
        {
            var blocks = new byte[8][];
            for (var f = 0; f < 8; f++) blocks[f] = new byte[384];
            for (var i = 0; i < 3072 * 8; i++) { var bit = frame[i >> 3] >> (7 - (i & 7)) & 1; blocks[i & 7][i / 64] |= (byte)(bit << (7 - (i / 8 & 7))); }
            for (var f = 0; f < 8; f++) for (var i = 0; i < 384; i++) blocks[f][i] ^= Noise[i % 48];
            var o = new byte[StreamBytes]; var y = 0;
            for (var i = 0; i < 8; i++)
                for (var k = 0; k < 48; k++)
                    foreach (var f in Order)
                        if (!(f < 2 && k == 0)) o[y++] = blocks[f][i * 48 + k];
            return o;
        }

        /// <summary>Reads soft symbols (signed bytes, pairs) and writes the stream.</summary>
        public static int Decode(string softFile, string outFile, Action<string>? progress = null)
        {
            using var f = File.OpenRead(softFile); using var o = File.Create(outFile);
            var buffer = new byte[1 << 17]; var data = new List<byte>(); var previous = 0; var synced = false; var bad = 0; var found = 0; var frame = new byte[3072];
            int n;
            while ((n = f.ReadAtLeast(buffer, buffer.Length, false)) > 1)
            {
                for (var i = 0; i + 1 < n; i += 2)
                {
                    var s = ((sbyte)buffer[i] >= 0 ? 2 : 0) | ((sbyte)buffer[i + 1] >= 0 ? 1 : 0);
                    var d = previous ^ s; var ou = ((s >> 1) ^ (s & 1)) == 1 ? (d & 1) << 1 | d >> 1 : d; previous = s;
                    data.Add((byte)(ou >> 1)); data.Add((byte)(1 - (ou & 1)));
                }
                var p = 0;
                while (p + 3072 * 8 <= data.Count)
                {
                    var errors = 0;
                    for (var sync = 0; sync < 4 && errors < 10; sync++)
                    {
                        var expected = sync switch { 0 => 0x04, 1 => 0xB3, 2 => 0xE3, _ => 0x75 };
                        for (var stream = 0; stream < 2; stream++)
                        {
                            var v = 0; for (var k = 0; k < 8; k++) v = v << 1 | data[p + (sync * 384 + k) * 8 + stream];
                            errors += System.Numerics.BitOperations.PopCount((uint)(v ^ expected));
                        }
                    }
                    var take = synced ? errors < 10 : errors == 0;
                    if (!take)
                    {
                        if (synced && ++bad > 10) synced = false;
                        p++; continue;
                    }
                    synced = true; bad = 0; Array.Clear(frame);
                    for (var k = 0; k < 3072 * 8; k++) frame[k >> 3] |= (byte)(data[p + k] << (7 - (k & 7)));
                    o.Write(Unframe(frame)); found++; p += 3072 * 8;
                }
                data.RemoveRange(0, p);
                progress?.Invoke($"Kanopus-V {100.0 * f.Position / Math.Max(1, f.Length):0}%, {found} frames");
            }
            return found;
        }

        /// <summary>
        /// The camera frames of the stream (1960 bytes after a 16-byte sync word) put back into CCD segments of 1928x495, and these into one panchromatic strip
        /// (six CCDs) and four multispectral ones.
        /// </summary>
        public static List<string> Images(string streamFile, string outDir, Action<string>? log = null)
        {
            const int Step = 495 - 32, Width = 1920;
            var pss = new List<byte[]?[]>(); var mss = new List<byte[]?[]>(); pss.Add(new byte[]?[6]); mss.Add(new byte[]?[4]);
            var work = new byte[1928 * 495]; var ids = new int[16];
            var counter = 0; var locked = false; var invalid = 0; var segments = 0;

            void Segment()
            {
                var id = 0; for (var i = 1; i < 16; i++) if (ids[i] > ids[id]) id = i;
                Array.Clear(ids);
                var crop = new byte[Width * (493 - 30)];
                for (var y = 30; y < 493; y++) Array.Copy(work, y * 1928 + 4, crop, (y - 30) * Width, Width);
                Array.Clear(work);
                if (id is >= 1 and <= 6) { if (id == 1) pss.Add(new byte[]?[6]); pss[^1][id - 1] = crop; segments++; }
                else if (id is >= 7 and <= 10) { if (id == 7) mss.Add(new byte[]?[4]); mss[^1][id - 7] = crop; segments++; }
            }

            void Frame(byte[] frm)
            {
                var count = ((frm[1946] & 0xF) << 8 | frm[1945]) >> 1;
                if (!locked) { if (count == (counter + 1) % 495) locked = true; else counter = count; }
                if (locked)
                {
                    var original = count; count = counter + 1; counter = count;
                    if (original != counter) invalid++; else invalid = 0;
                    if (invalid > 2) locked = false;
                }
                counter = count % 495;
                if (!locked) return;
                var line = counter;
                Array.Copy(frm, 16, work, 1928 * line, 1928); ids[frm[1944] & 0xF]++;
                if (line == 494) Segment();
            }

            using (var f = File.OpenRead(streamFile))
            {
                var buffer = new byte[65536]; var shifter = new byte[16]; var frm = new byte[1960]; var left = 0; var skip = 0; var synced = false;
                int n;
                while ((n = f.Read(buffer, 0, buffer.Length)) > 0)
                    for (var b = 0; b < n; b++)
                    {
                        Array.Copy(shifter, 1, shifter, 0, 15); shifter[15] = buffer[b];
                        if (left > 0) { frm[1960 - left] = buffer[b]; if (--left == 0) Frame(frm); continue; }
                        if (skip > 0) { skip--; continue; }
                        var errors = 0;
                        for (var i = 0; i < 16 && errors < 8; i++) errors += System.Numerics.BitOperations.PopCount((uint)(shifter[i] ^ ((i & 1) == 0 ? 0xF5 : 0x0A)));
                        if (synced ? errors < 8 : errors == 0)
                        {
                            left = 1960 - 16; skip = 15; Array.Copy(shifter, frm, 16);
                            if (errors == 0) synced = true;
                        }
                        else synced = false;
                    }
            }

            var files = new List<string>(); if (segments == 0) return files;
            Directory.CreateDirectory(outDir);
            void Strip(string name, int width, int rows, Action<byte[]> draw)
            {
                var pixels = new byte[width * rows * Step]; draw(pixels);
                var path = Path.Combine(outDir, name); PngWriter.Save(path, pixels, width, rows * Step); files.Add(path);
            }
            void Put(byte[] target, int width, byte[] segment, int x0, int y0)
            {
                var height = segment.Length / Width; var total = target.Length / width;
                for (var y = Math.Max(0, -y0); y < height && y0 + y < total; y++)
                    for (var x = Math.Max(0, -x0); x < Width && x0 + x < width; x++) target[(y0 + y) * width + x0 + x] = segment[y * Width + x];
            }
            int[] offsetY = { 0, -19, 0, -19, 0, -19 }, offsetX = { 0, -75, -141, -213, -280, -350 };
            Strip("pss.png", 6 * Width, pss.Count + 2, o =>
            {
                for (var y = 0; y < pss.Count; y++)
                    for (var x = 0; x < 6; x++)
                        if (pss[y][5 - x] is { } s) Put(o, 6 * Width, s, x * Width + offsetX[x], (y + (x % 2 == 1 ? 2 : 0)) * Step + offsetY[x]);
            });
            for (var c = 0; c < 4; c++)
                Strip($"mss_{c + 1}.png", Width, mss.Count + 2, o => { for (var y = 0; y < mss.Count; y++) if (mss[y][c] is { } s) Put(o, Width, s, 0, y * Step); });
            log?.Invoke($"Kanopus-V: {segments} segmenti CCD");
            return files;
        }
    }
}
