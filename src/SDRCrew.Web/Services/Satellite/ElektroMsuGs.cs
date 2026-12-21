using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MSU-GS, the imager of Elektro-L and Arktika-M, from a file of RDAS frames (the X-band direct broadcast, 1024-byte records that start with 1ACFFC1D): the virtual
    /// channel (bits 1-3 of byte 5) tells the stream: 2, 5 and 3 carry the three visible channels as lines of 15 210 bytes, 4 carries the seven infrared channels as
    /// segments of 1820 bytes. Each stream is the bytes 24-1023 of its records, in which a 64-bit pattern (0x0218A7A392DD9ABF) starts a line; nothing is compressed:
    /// samples are 10 bits, five bytes for four. Layout as documented by SatDump's reader and checked on a real recording (facts only).
    /// Raw counts: no calibration, no geolocation.
    /// </summary>
    public static class ElektroMsuGs
    {
        public const int VisWidth = 6004, VisLines = 17200, IrWidth = 183 * 18, IrLines = 3400, IrChannels = 7;
        private const ulong Asm = 0x0218A7A392DD9ABFUL;
        private const int VisBytes = 15210, IrBytes = 1820;

        public static bool Looks(string path)
        {
            if (!File.Exists(path)) return false;
            using var f = File.OpenRead(path);
            var b = new byte[1024];
            int vis = 0, n = 0, other = 0;
            var vc2 = new MemoryStream();
            for (; n < 400000 && vc2.Length < 300_000 && f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length; n++)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D) { other++; continue; }
                var vc = (b[5] >> 1) & 7;
                if (vc == 2) { vc2.Write(b, 24, 1000); vis++; }
            }
            if (vis < 100 || other > n / 10) return false;
            return Frames(vc2.ToArray(), VisBytes).Count() >= 5;
        }

        private static IEnumerable<byte[]> Records(string path)
        {
            using var f = new BufferedStream(File.OpenRead(path), 1 << 20);
            var b = new byte[1024];
            while (f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D) continue;
                yield return b;
            }
        }

        // The virtual channel may be written in byte 5 or in byte 11; a record belongs to the first of 2, 5, 3, 4 that either one names.
        private static int ChannelOf(byte[] r)
        {
            int a = (r[5] >> 1) & 7, b = (r[11] >> 1) & 7;
            foreach (var vc in new[] { 2, 5, 3, 4 })
                if (a == vc || b == vc) return vc;
            return -1;
        }

        private static byte[] Stream(string path, int vc)
        {
            var ms = new MemoryStream();
            foreach (var r in Records(path))
                if (ChannelOf(r) == vc) ms.Write(r, 24, 1000);
            return ms.ToArray();
        }

        /// <summary>Lines of <paramref name="length"/> bytes that start, on a byte boundary, with the 64-bit pattern (up to nine bits wrong).
        /// A pattern found before a line is complete ends it (the missing part is zero) and starts the next one. The pattern bytes of
        /// a line are written as the ideal pattern. The rules are those of SatDump's deframer (GPL-3.0, credited).</summary>
        public static IEnumerable<byte[]> Frames(byte[] data, int length)
        {
            ulong reg = 0;
            byte[]? cur = null; var at = 0;
            foreach (var by in data)
            {
                reg = (reg << 8) | by;
                if (cur != null)
                {
                    cur[at++] = by;
                    if (at == length) { yield return cur; cur = null; }
                }
                if (BitOperations.PopCount(reg ^ Asm) < 10)
                {
                    if (cur != null) yield return cur; // cut short: the rest stays zero
                    cur = new byte[length];
                    for (var i = 0; i < 8; i++) cur[i] = (byte)(Asm >> (56 - 8 * i));
                    at = 8;
                }
            }
        }

        /// <summary>Four samples of 10 bits from five bytes.</summary>
        private static void Unpack(byte[] f, int at, int groups, int[] dst)
        {
            for (var g = 0; g < groups; g++)
            {
                var p = at + g * 5;
                dst[g * 4] = (f[p] << 2) | (f[p + 1] >> 6);
                dst[g * 4 + 1] = ((f[p + 1] & 0x3F) << 4) | (f[p + 2] >> 4);
                dst[g * 4 + 2] = ((f[p + 2] & 0x0F) << 6) | (f[p + 3] >> 2);
                dst[g * 4 + 3] = ((f[p + 3] & 3) << 8) | f[p + 4];
            }
        }

        /// <summary>One visible channel from its virtual channel (2, 5 or 3): [0] the even samples of each line, [1] the odd ones, as 6004 x 17200 16-bit rows (10-bit counts shifted left by 6); a row without data is null.</summary>
        public static ushort[]?[][] Visible(string path, int vc)
        {
            var even = new ushort[]?[VisLines]; var odd = new ushort[]?[VisLines];
            var samples = new int[3002 * 4];
            foreach (var f in Frames(Stream(path, vc), VisBytes))
            {
                var line = ((f[8] << 8) | f[9]) & 0x7FFF;
                if (line >= VisLines) continue;
                Unpack(f, 190, 3002, samples);
                var e = new ushort[VisWidth]; var o = new ushort[VisWidth];
                for (var i = 0; i < VisWidth; i++) { e[i] = (ushort)(samples[2 * i] << 6); o[i] = (ushort)(samples[2 * i + 1] << 6); }
                even[line] = e; odd[line] = o;
            }
            return new[] { even, odd };
        }

        /// <summary>The seven infrared channels as 3294 x 3400 rows of counts times 60; only the even segments (blocks of 183 pixels) are used.</summary>
        public static ushort[][][] Infrared(string path)
        {
            var img = new ushort[IrChannels][][];
            for (var c = 0; c < IrChannels; c++) img[c] = new ushort[IrLines][];
            var samples = new int[362 * 4];
            foreach (var f in Frames(Stream(path, 4), IrBytes))
            {
                int line = ((f[8] & 0x1F) << 8) | f[9], segment = f[10] & 0x3F;
                if (line >= IrLines || (segment & 1) != 0 || segment >= 36) continue;
                Unpack(f, 5, 362, samples);
                var block = segment / 2;
                for (var c = 0; c < IrChannels; c++)
                {
                    var row = img[c][line] ??= new ushort[IrWidth];
                    for (var x = 0; x < 183; x++) row[block * 183 + x] = (ushort)(samples[113 + c * 192 + x] * 60);
                }
            }
            return img;
        }

        private static List<ushort[]> Fill(ushort[]?[] rows, int width, int lastLine)
        {
            var list = new List<ushort[]>(lastLine + 1);
            for (var i = 0; i <= lastLine; i++) list.Add(rows[i] ?? new ushort[width]);
            return list;
        }

        /// <summary>PNGs: msugs_vis1_a.png (even samples) and msugs_vis1_b.png (odd) for each of the three visible channels, msugs_ir4.png ... msugs_ir10.png.</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            Directory.CreateDirectory(outDir);
            foreach (var (vc, ch) in new[] { (2, 1), (5, 2), (3, 3) })
            {
                var v = Visible(path, vc);
                for (var k = 0; k < 2; k++)
                {
                    var last = Array.FindLastIndex(v[k], r => r != null);
                    if (last < 8) continue;
                    files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"msugs_vis{ch}_{(k == 0 ? "a" : "b")}.png"), Fill(v[k], VisWidth, last), zeroIsMissing: true));
                    v[k] = new ushort[]?[0];
                }
                log?.Invoke($"MSU-GS visibile {ch}: fatto");
            }
            var ir = Infrared(path);
            for (var c = 0; c < IrChannels; c++)
            {
                var last = Array.FindLastIndex(ir[c], r => r != null);
                if (last < 8) continue;
                files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"msugs_ir{c + 4}.png"), Fill(ir[c], IrWidth, last), zeroIsMissing: true));
            }
            log?.Invoke($"MSU-GS: {files.Count} immagini (conteggi grezzi)");
            return files;
        }
    }
}
