using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// PROBA-V VEGETATION images from the S-band dump (uncompressed): space packets on virtual channel 4, one packet = one scan line of one channel of one of the three cameras.
    /// Facts (from the layout of real packets and from public descriptions of the instrument): channels 1..6 of camera 1/2/3 use APIDs 289/273/321/281/297/329, 290/274/322/282/298/330, 292/276/324/284/300/332 (the recording only holds camera 2);
    /// channels 1-3 are 5200 pixels wide (packet payload 7818 bytes), channels 4-6 1024 pixels (1554 bytes); pixel data start 18 bytes after the primary header, 12 bits big-endian two pixels per three bytes;
    /// lines are in arrival order. Verified on a real S-band recording: channel 1 and 4 of camera 2 equal the pictures decoded by the archive owners (12-bit values identical on 99.7 % / 97.4 % of the pixels, the rest being lines shifted by lost packets). The compressed X-band variant (CCSDS 122) is not handled.
    /// </summary>
    public static class ProbaVSband
    {
        private static readonly int[][] Apids = { new[] { 289, 273, 321, 281, 297, 329 }, new[] { 290, 274, 322, 282, 298, 330 }, new[] { 292, 276, 324, 284, 300, 332 } };

        public sealed record Result(IReadOnlyList<string> Images, int Lines);

        /// <summary>Pixels (16-bit scaled 12-bit values) of one packet of channel width <paramref name="w"/>, or null when the payload is too short.</summary>
        public static ushort[]? Line(byte[] packet, int w)
        {
            var need = 6 + 18 + w * 3 / 2; if (packet.Length < need) return null; var o = new ushort[w];
            for (var i = 0; i < w; i += 2) { var p = 24 + i / 2 * 3; o[i] = (ushort)(((packet[p] << 4) | (packet[p + 1] >> 4)) << 4); o[i + 1] = (ushort)((((packet[p + 1] & 15) << 8) | packet[p + 2]) << 4); }
            return o;
        }

        /// <summary>Space packets of virtual channel 4 (concatenated, as written by <see cref="CcsdsDump"/>) → one PNG per camera/channel present.</summary>
        public static Result Assemble(IEnumerable<byte[]> packets, string outDir, Action<string>? log = null)
        {
            Directory.CreateDirectory(outDir); var rows = new Dictionary<int, List<ushort[]>>();
            foreach (var pk in packets)
            {
                if (pk.Length < 8) continue; var apid = ((pk[0] & 7) << 8) | pk[1];
                for (var cam = 0; cam < 3; cam++) { var ch = Array.IndexOf(Apids[cam], apid); if (ch < 0) continue; var l = Line(pk, ch < 3 ? 5200 : 1024); if (l == null) break; if (!rows.TryGetValue(apid, out var list)) rows[apid] = list = new(); list.Add(l); break; }
            }
            var images = new List<string>(); var lines = 0;
            foreach (var (apid, list) in rows.OrderBy(k => k.Key))
            {
                if (list.Count < 4) continue; var cam = Array.FindIndex(Apids, a => a.Contains(apid)); var ch = Array.IndexOf(Apids[cam], apid); var w = list[0].Length; var n = list.Count;
                var all = new List<ushort>(w * n); foreach (var r in list) all.AddRange(r); var sorted = all.ToArray(); Array.Sort(sorted);
                double lo = sorted[(int)(sorted.Length * 0.01)], hi = sorted[(int)(sorted.Length * 0.99)]; if (hi - lo < 16) hi = lo + 16;
                var img = new byte[w * n]; for (var r = 0; r < n; r++) for (var x = 0; x < w; x++) img[r * w + x] = (byte)Math.Clamp((list[r][x] - lo) * 255 / (hi - lo), 0, 255);
                var png = Path.Combine(outDir, $"probav_cam{cam + 1}_ch{ch + 1}.png"); PngWriter.Save(png, img, w, n, 1); images.Add(png); lines = Math.Max(lines, n);
                log?.Invoke($"PROBA-V camera {cam + 1} canale {ch + 1} (APID {apid}): {n} righe x {w} pixel");
            }
            return new Result(images, lines);
        }

        /// <summary>Reads a packet file written by <see cref="CcsdsDump"/> (vcN_apidM.bin, packets back to back).</summary>
        public static IEnumerable<byte[]> ReadPacketFile(string path)
        {
            var d = File.ReadAllBytes(path); var p = 0;
            while (p + 6 <= d.Length) { var l = ((d[p + 4] << 8) | d[p + 5]) + 7; if (p + l > d.Length) break; yield return d.AsSpan(p, l).ToArray(); p += l; }
        }
    }
}
