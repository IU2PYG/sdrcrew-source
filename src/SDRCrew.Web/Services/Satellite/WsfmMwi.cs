using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// WSF-M (Weather System Follow-on, Microwave) microwave imager from the S-band downlink (AOS frames of 1024 bytes, SCID 120, virtual channel 35): scan frames of 24 798 bytes carried as space packets
    /// APID 1005 (first / continuation / last), reassembled by the sequence flags. After a 524-byte header (262 16-bit words) come 17 channel slots of 714 big-endian 16-bit samples, of which the first 571
    /// are the scan. VERIFIED on a real recording: channels 1 and 9 are identical sample by sample to the pictures decoded by the archive owners (the picture rows lag the frames by one: their first row comes from
    /// a frame the recording starts in the middle of). Output is one 8-bit contrast-stretched PNG per channel; the counts are raw (no brightness-temperature calibration).
    /// </summary>
    public static class WsfmMwi
    {
        public const int FrameBytes = 24798, HeaderWords = 262, Slot = 714, Samples = 571, Channels = 17;
        public sealed record Result(int Scans, IReadOnlyList<string> Images);

        public static List<byte[]> Frames(IEnumerable<byte[]> packets)
        {
            var frames = new List<byte[]>(); List<byte>? cur = null;
            foreach (var q in packets)
            {
                if (q.Length < 8) continue; var f = q[2] >> 6;
                if (f == 1) cur = new List<byte>(q.AsSpan(6).ToArray());
                else if (f == 0 && cur != null) cur.AddRange(q.AsSpan(6).ToArray());
                else if (f == 2 && cur != null) { cur.AddRange(q.AsSpan(6).ToArray()); if (cur.Count == FrameBytes) frames.Add(cur.ToArray()); cur = null; }
                else if (f == 3 && q.Length - 6 == FrameBytes) frames.Add(q.AsSpan(6).ToArray());
            }
            return frames;
        }

        public static ushort[,] Channel(byte[][] frames, int ch)
        {
            var img = new ushort[frames.Length, Samples]; var o = 2 * (HeaderWords + ch * Slot);
            for (var y = 0; y < frames.Length; y++) for (var x = 0; x < Samples; x++) img[y, x] = (ushort)((frames[y][o + 2 * x] << 8) | frames[y][o + 2 * x + 1]);
            return img;
        }

        public static Result Assemble(IEnumerable<byte[]> packets, string outDir, Action<string>? log = null)
        {
            Directory.CreateDirectory(outDir); var frames = Frames(packets).ToArray(); var images = new List<string>(); if (frames.Length < 4) return new Result(frames.Length, images);
            for (var ch = 0; ch < Channels; ch++)
            {
                var a = Channel(frames, ch); var n = frames.Length; var v = new List<ushort>(n * Samples); foreach (var s in a) v.Add(s); var sorted = v.ToArray(); Array.Sort(sorted);
                double lo = sorted[(int)(sorted.Length * 0.01)], hi = sorted[(int)(sorted.Length * 0.99)]; if (hi - lo < 16) hi = lo + 16;
                var b = new byte[n * Samples]; for (var y = 0; y < n; y++) for (var x = 0; x < Samples; x++) b[y * Samples + x] = (byte)Math.Clamp((a[y, x] - lo) * 255 / (hi - lo), 0, 255);
                var png = Path.Combine(outDir, $"wsfm_mwi_ch{ch + 1:00}.png"); PngWriter.Save(png, b, Samples, n, 1); images.Add(png);
            }
            log?.Invoke($"WSF-M: {frames.Length} scansioni, {Channels} canali");
            return new Result(frames.Length, images);
        }
    }
}
