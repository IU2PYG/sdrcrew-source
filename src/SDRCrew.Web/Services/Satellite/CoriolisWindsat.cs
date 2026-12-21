using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Coriolis / WindSat microwave radiometer (S-band 2221.5 MHz, BPSK 512 ksym/s): 1024-byte frames that begin with the marker 35 2E F8 53. From offset 58, fifteen sub-frames of 64 bytes: byte 0 = 3 (high nibble)
    /// plus the channel 1..11 (low nibble), bytes 5-7 = scan counter, bytes 8-9 (low 12 bits) = pixel offset, bytes 12-63 = 13 pairs of signed 16-bit samples (two pictures per channel), written to the columns in
    /// reverse order. Scan widths by channel: 388, 490 (x3), 812 (x3), 977, 1662 (x3), which are exactly the largest offsets found in a real frame file plus 13. The raw values of all 22 pictures were checked against the reference ones of a real recording (2026-12-17): same values, with each block in the row of its own scan counter. The pictures are a raw scan with the
    /// calibration views, not mapped to the ground, not calibrated.
    /// </summary>
    public static class CoriolisWindsat
    {
        public const int FrameSize = 1024;
        private static readonly byte[] Marker = { 0x35, 0x2E, 0xF8, 0x53 };
        private static readonly int[] Width = { 0, 388, 490, 490, 490, 812, 812, 812, 977, 1662, 1662, 1662 };
        public sealed record Result(int Scans, IReadOnlyList<string> Images);

        public static bool Looks(string path)
        {
            try { using var f = File.OpenRead(path); if (f.Length < FrameSize * 20L || f.Length % FrameSize != 0) return false; var b = new byte[FrameSize * 3]; f.ReadExactly(b, 0, b.Length); return Enumerable.Range(0, 3).All(k => b.AsSpan(k * FrameSize, 4).SequenceEqual(Marker)); }
            catch { return false; }
        }

        /// <summary>The raw scans of the eleven channels (index 1..11), by scan counter; each row holds the two pictures of the channel.</summary>
        public static SortedDictionary<int, short[,]>[] Scans(string path)
        {
            var data = File.ReadAllBytes(path); var n = data.Length / FrameSize;
            var lines = new SortedDictionary<int, short[,]>[12]; for (var c = 1; c <= 11; c++) lines[c] = new();
            for (var i = 0; i < n; i++)
            {
                var b = i * FrameSize; if (data[b] != Marker[0] || data[b + 1] != Marker[1]) continue;
                for (var s = 0; s < 15; s++)
                {
                    var o = b + 58 + 64 * s; if ((data[o] >> 4) != 3) continue; var ch = data[o] & 15; if (ch < 1 || ch > 11) continue;
                    var ln = (data[o + 5] << 16) | (data[o + 6] << 8) | data[o + 7]; var off = ((data[o + 8] << 8) | data[o + 9]) & 0xFFF;
                    if (off + 12 > Width[ch]) continue;   // position outside the scan: a damaged packet, it must not create a row
                    if (!lines[ch].TryGetValue(ln, out var row)) lines[ch][ln] = row = new short[2, Width[ch]];
                    for (var k = 0; k < 13; k++) { var x = off + 12 - k; if (x >= Width[ch]) continue; for (var im = 0; im < 2; im++) row[im, x] = (short)((data[o + 12 + 4 * k + 2 * im] << 8) | data[o + 13 + 4 * k + 2 * im]); }
                }
            }
            return lines;
        }

        public static Result Decode(string path, string outDir, Action<string>? log = null)
        {
            Directory.CreateDirectory(outDir); var lines = Scans(path);
            var images = new List<string>(); var maxScans = 0;
            for (var ch = 1; ch <= 11; ch++)
            {
                var rows = lines[ch].Values.ToList(); if (rows.Count < 8) continue; maxScans = Math.Max(maxScans, rows.Count);
                for (var im = 0; im < 2; im++)
                {
                    var w = Width[ch]; var vals = new List<int>(rows.Count * w); foreach (var r in rows) for (var x = 0; x < w; x++) vals.Add(r[im, x]); var sorted = vals.ToArray(); Array.Sort(sorted);
                    double lo = sorted[(int)(sorted.Length * 0.02)], hi = sorted[(int)(sorted.Length * 0.98)]; if (hi - lo < 16) hi = lo + 16;
                    var img = new byte[w * rows.Count]; for (var y = 0; y < rows.Count; y++) for (var x = 0; x < w; x++) img[y * w + x] = (byte)Math.Clamp((rows[y][im, x] - lo) * 255 / (hi - lo), 0, 255);
                    var png = Path.Combine(outDir, $"windsat_ch{ch:00}_{im + 1}.png"); PngWriter.Save(png, img, w, rows.Count, 1); images.Add(png);
                }
            }
            log?.Invoke($"Coriolis WindSat: {maxScans} scansioni, {images.Count} immagini (grezze, non calibrate)");
            return new Result(maxScans, images);
        }
    }
}
