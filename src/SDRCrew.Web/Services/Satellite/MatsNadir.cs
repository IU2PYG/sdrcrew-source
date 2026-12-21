using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MATS (Mesospheric Airglow/Aerosol Tomography and Spectroscopy) nadir imager from the S-band dump: space packets APID 100 on virtual channel 1, payload byte 0 = 16 (image data), byte 10 = channel
    /// (27 = nadir). A JPEG (12-bit, extended sequential, one component) is split over packets flagged first / continuation / last: the first packet contributes its bytes from payload offset 64 up to the last
    /// two, the others from offset 11 up to the last two. Layout from public descriptions of the downlink, confirmed on a real file (hundreds of strips that decode as 12-bit 56 x 14 JPEGs). The strips
    /// are stacked in arrival order. Channels 21-26 (the ultraviolet, infrared background and A-band limb cameras) use the same packing and are saved as one grid picture
    /// per channel; their frames were compared with the reference pictures of a real recording (2026-12-17): equal within one level of 4096. There is no reference picture for
    /// the nadir strips. Channel 30 is not handled.
    /// </summary>
    public static class MatsNadir
    {
        public sealed record Result(int Strips, int Decoded, IReadOnlyList<string> Images);

        public static IEnumerable<byte[]> Segments(IEnumerable<byte[]> packets, int channel)
        {
            List<byte>? cur = null; var ch = -1;
            foreach (var q in packets)
            {
                if (q.Length < 20 || q[6] != 16) continue; var flag = q[2] >> 6;
                if (flag == 1 || flag == 3) { if (q.Length <= 72) { cur = null; continue; } ch = q[16]; cur = ch == channel ? new List<byte>(q.AsSpan(70, q.Length - 72).ToArray()) : null; if (flag == 3 && cur != null) { yield return cur.ToArray(); cur = null; } }
                else if (cur != null) { cur.AddRange(q.AsSpan(17, q.Length - 19).ToArray()); if (flag == 2) { yield return cur.ToArray(); cur = null; } }
            }
        }

        private static readonly string[] LimbNames = { "uv1", "ir3", "ir4", "uv2", "ir1", "ir2" };   // channels 21..26
        private const int PerRow = 20;

        /// <summary>One picture per limb channel: the frames side by side in arrival order, twenty per row (frames of another size than the usual one are left out).</summary>
        public static IReadOnlyList<string> Limb(IReadOnlyList<byte[]> packets, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            for (var channel = 21; channel <= 26; channel++)
            {
                var frames = new List<Jpeg12.Image>();
                foreach (var seg in Segments(packets, channel)) { var im = Jpeg12.Decode(seg); if (im != null && im.Precision == 12) frames.Add(im); }
                if (frames.Count == 0) continue;
                var size = frames.GroupBy(i => (i.Width, i.Height)).OrderByDescending(g => g.Count()).First().Key;
                frames = frames.Where(i => i.Width == size.Width && i.Height == size.Height).ToList();
                var cols = Math.Min(PerRow, frames.Count); var rows = (frames.Count + cols - 1) / cols;
                int w = cols * (size.Width + 1) - 1, h = rows * (size.Height + 1) - 1;
                var all = frames.SelectMany(i => i.Pixels).ToArray(); Array.Sort(all);
                double lo = all[(int)(all.Length * 0.01)], hi = all[(int)(all.Length * 0.99)]; if (hi - lo < 16) hi = lo + 16;
                var img = new byte[w * h];
                for (var n = 0; n < frames.Count; n++)
                {
                    int x0 = n % cols * (size.Width + 1), y0 = n / cols * (size.Height + 1);
                    for (var y = 0; y < size.Height; y++)
                        for (var x = 0; x < size.Width; x++) img[(y0 + y) * w + x0 + x] = (byte)Math.Clamp((frames[n].Pixels[y * size.Width + x] - lo) * 255 / (hi - lo), 0, 255);
                }
                Directory.CreateDirectory(outDir);
                var png = Path.Combine(outDir, $"mats_{LimbNames[channel - 21]}.png"); PngWriter.Save(png, img, w, h, 1); files.Add(png);
                log?.Invoke($"MATS {LimbNames[channel - 21].ToUpperInvariant()}: {frames.Count} immagini");
            }
            return files;
        }

        public static Result Assemble(IEnumerable<byte[]> packets, string outDir, Action<string>? log = null, int channel = 27)
        {
            Directory.CreateDirectory(outDir); var strips = 0; var imgs = new List<Jpeg12.Image>();
            foreach (var seg in Segments(packets, channel)) { strips++; var im = Jpeg12.Decode(seg); if (im != null && im.Width == 56 && im.Precision == 12) imgs.Add(im); }
            var images = new List<string>(); if (imgs.Count < 4) { log?.Invoke($"MATS: {strips} segmenti, {imgs.Count} strisce decodificate."); return new Result(strips, imgs.Count, images); }
            var rows = imgs.Sum(i => i.Height); var all = new ushort[56 * rows]; var y0 = 0; foreach (var im in imgs) { Array.Copy(im.Pixels, 0, all, y0 * 56, im.Pixels.Length); y0 += im.Height; }
            var sorted = (ushort[])all.Clone(); Array.Sort(sorted); double lo = sorted[(int)(sorted.Length * 0.01)], hi = sorted[(int)(sorted.Length * 0.99)]; if (hi - lo < 16) hi = lo + 16;
            var png = Path.Combine(outDir, "mats_nadir.png"); var b = new byte[all.Length]; for (var i = 0; i < b.Length; i++) b[i] = (byte)Math.Clamp((all[i] - lo) * 255 / (hi - lo), 0, 255);
            PngWriter.Save(png, b, 56, rows, 1); images.Add(png);
            log?.Invoke($"MATS nadir: {strips} segmenti, {imgs.Count} strisce, {rows} righe x 56 pixel");
            return new Result(strips, imgs.Count, images);
        }
    }
}
