using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MHS, the Microwave Humidity Sounder of the MetOp satellites: virtual channel 12, APID 34, one 1308-byte space packet per scan line (every 8/3 s).
    /// From byte 71 of the packet (header included) there are 90 views of 6 big-endian 16-bit words each; the first five words are the counts of the
    /// channels H1..H5 (89, 157, 183±1, 183±3, 190 GHz). The layout was found by looking for the counts of the reference product of a public MetOp-B
    /// recording (Sat Archive), and all its 283 packets give the same numbers. Raw counts only: no brightness temperature calibration, no map.
    /// </summary>
    public static class MetopMhs
    {
        public const int Vc = 12, Apid = 34, PacketBytes = 1308, Views = 90, Channels = 5;
        private const int FirstView = 71, ViewBytes = 12;

        /// <summary>One scan line as [channel][column] (column 0 is the last view of the scan, as in the reference pictures); null if it is not an MHS science packet.</summary>
        public static ushort[][]? Row(ReadOnlySpan<byte> packet)
        {
            if (packet.Length != PacketBytes) return null;
            var row = new ushort[Channels][];
            for (var c = 0; c < Channels; c++)
            {
                row[c] = new ushort[Views];
                for (var v = 0; v < Views; v++)
                {
                    var at = FirstView + v * ViewBytes + 2 * c;
                    row[c][Views - 1 - v] = (ushort)((packet[at] << 8) | packet[at + 1]);
                }
            }
            return row;
        }

        /// <summary>One PNG per channel, contrast stretched between the 1st and 99th percentile of the counts.</summary>
        public static IReadOnlyList<string> Save(IReadOnlyList<ushort[][]> rows, string outDir, Action<string>? log = null)
        {
            var files = new List<string>(); var n = rows.Count;
            if (n < 8) return files;
            for (var c = 0; c < Channels; c++) files.Add(SaveChannel(Path.Combine(outDir, $"mhs_h{c + 1}.png"), rows.Select(r => r[c]).ToList()));
            log?.Invoke($"MHS: {n} righe, {Channels} canali (conteggi grezzi)");
            return files;
        }

        /// <summary>Lines of counts to an 8-bit PNG, contrast stretched between the 1st and 99th percentile.</summary>
        internal static string SaveChannel(string path, IReadOnlyList<ushort[]> rows, bool zeroIsMissing = false)
        {
            var width = rows[0].Length;
            var all = new ushort[rows.Count * width];
            for (var r = 0; r < rows.Count; r++) Array.Copy(rows[r], 0, all, r * width, width);
            var sorted = zeroIsMissing ? Array.FindAll(all, v => v != 0) : (ushort[])all.Clone(); Array.Sort(sorted);
            if (sorted.Length == 0) sorted = new ushort[1];
            double lo = sorted[sorted.Length / 100], hi = sorted[sorted.Length - 1 - sorted.Length / 100];
            var img = new byte[all.Length];
            for (var i = 0; i < img.Length; i++) img[i] = (byte)Math.Clamp((int)Math.Round((all[i] - lo) * 255 / Math.Max(1, hi - lo)), 0, 255);
            PngWriter.Save(path, img, width, rows.Count, 1);
            return path;
        }

        /// <summary>The 892-byte VCDUs of a file of 1024-byte CADUs (already derandomised and corrected), as <see cref="AhrptNative.Assemble"/> wants them.</summary>
        public static IEnumerable<byte[]> ReadCadu(string path)
        {
            using var f = File.OpenRead(path);
            var cadu = new byte[1024];
            while (f.ReadAtLeast(cadu, cadu.Length, throwOnEndOfStream: false) == cadu.Length)
            {
                if (cadu[0] != 0x1A || cadu[1] != 0xCF || cadu[2] != 0xFC || cadu[3] != 0x1D) continue;
                yield return cadu.AsSpan(4, 892).ToArray();
            }
        }
    }
}
