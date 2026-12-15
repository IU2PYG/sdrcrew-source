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
    /// are stacked in arrival order; no independent picture was available to compare with. The other channels (21-26, 30) are not handled.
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
