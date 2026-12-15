using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// KMSS (MSU-100) of Meteor-M2-x from a file of frames of the X-band BPSK direct broadcast ("meteor_m_kmss_bpsk_db.frm", the format used by the Sat Archive and by
    /// SatDump's recordings): sub-frames of 15 040 bytes, two per half-record; the 15 000 bytes after a 40-byte header hold 12 000 samples of 10 bits (most significant
    /// bit first). Two half-records of 30 080 bytes make a line of one camera head: the first goes to the first MSU-100 product (even half-records), the second to
    /// the other. In each, three channels get 8000 pixels interleaved from the two sub-frames. Layout from public descriptions (facts only). Raw counts, no calibration, no geolocation.
    /// </summary>
    public static class MeteorKmss
    {
        public const int Half = 30080, SubFrame = 15040, HeaderBytes = 40, Samples = 12000, Width = 8000, Channels = 3;

        public static bool Looks(string path)
        {
            if (!File.Exists(path)) return false;
            var len = new FileInfo(path).Length;
            if (len < Half * 40L || len % Half != 0) return false;
            using var f = File.OpenRead(path);
            var b = new byte[Half];
            int hits = 0, n = 0;
            for (; n < 60 && f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length; n++)
                if (b[0] == 0x76 && b[1] == 0x70) hits++;
            return n >= 40 && hits >= n * 9 / 10;
        }

        private static int Sample(byte[] f, int at, int i)
        {
            var bit = i * 10; var p = at + (bit >> 3);
            var v = (f[p] << 16) | (f[p + 1] << 8) | (p + 2 < f.Length ? f[p + 2] : 0);
            return (v >> (14 - (bit & 7))) & 0x3FF;
        }

        /// <summary>The pictures as [product (0/1)][channel (0-2)][line], 16-bit values (10-bit counts shifted left by 6), at most maxLines per product.</summary>
        public static List<ushort[]>[][] Read(string path, int maxLines = int.MaxValue, int onlyProduct = -1)
        {
            var result = new List<ushort[]>[2][];
            for (var p = 0; p < 2; p++) { result[p] = new List<ushort[]>[Channels]; for (var c = 0; c < Channels; c++) result[p][c] = new List<ushort[]>(); }
            using var fs = new BufferedStream(File.OpenRead(path), 1 << 20);
            var b = new byte[Half];
            var half = 0;
            while (fs.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length)
            {
                var product = half++ & 1;
                if (onlyProduct >= 0 && product != onlyProduct) continue;
                if (result[product][0].Count >= maxLines) { if (half > 2 * maxLines + 2) break; continue; }
                var rows = new ushort[Channels][];
                for (var c = 0; c < Channels; c++) rows[c] = new ushort[Width];
                for (var x = 0; x < Width / 2; x++)
                {
                    int a0 = Sample(b, HeaderBytes, 3 * x), a1 = Sample(b, HeaderBytes, 3 * x + 1), a2 = Sample(b, HeaderBytes, 3 * x + 2);
                    int c0 = Sample(b, SubFrame + HeaderBytes, 3 * x), c1 = Sample(b, SubFrame + HeaderBytes, 3 * x + 1), c2 = Sample(b, SubFrame + HeaderBytes, 3 * x + 2);
                    rows[0][2 * x] = (ushort)(a0 << 6); rows[0][2 * x + 1] = (ushort)(c1 << 6);
                    rows[1][2 * x] = (ushort)(a1 << 6); rows[1][2 * x + 1] = (ushort)(c2 << 6);
                    rows[2][2 * x] = (ushort)(c0 << 6); rows[2][2 * x + 1] = (ushort)(a2 << 6);
                }
                for (var c = 0; c < Channels; c++) result[product][c].Add(rows[c]);
            }
            return result;
        }

        /// <summary>Six PNGs: kmss1_1.png ... kmss2_3.png (camera head, channel).</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            Directory.CreateDirectory(outDir);
            for (var p = 0; p < 2; p++)                                               // one camera head at a time: a whole pass is some 800 MB of lines
            {
                var img = Read(path, onlyProduct: p)[p];
                for (var c = 0; c < Channels; c++)
                {
                    if (img[c].Count < 8) continue;
                    files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"kmss{p + 1}_{c + 1}.png"), img[c]));
                    img[c] = new List<ushort[]>();
                }
            }
            log?.Invoke($"KMSS: {files.Count} immagini (conteggi grezzi)");
            return files;
        }
    }
}
