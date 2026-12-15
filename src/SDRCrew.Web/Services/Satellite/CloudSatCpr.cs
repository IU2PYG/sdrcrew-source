using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// CloudSat cloud-profiling radar (S-band downlink 2217.5 MHz, BPSK 1 Msym/s, NRZ-M, no error correction): frames of 402 bytes that begin with the marker 04 B3 E3 75; one frame is one radar profile.
    /// After 83 bytes the next 319 bytes are packed as 20-bit words (126 are used); the top 16 bits are kept. Layout from public descriptions of the downlink, checked on a real frame file where the
    /// result shows the ocean surface echo with clouds above it. The values are raw counts (no conversion to reflectivity). Pictures are time (left to right) x range bin (top to bottom), in tiles.
    /// </summary>
    public static class CloudSatCpr
    {
        public const int FrameSize = 402, Bins = 126;
        private static readonly byte[] Marker = { 0x04, 0xB3, 0xE3, 0x75 };
        public sealed record Result(int Profiles, IReadOnlyList<string> Images);

        public static bool Looks(string path)
        {
            try { using var f = File.OpenRead(path); if (f.Length < FrameSize * 20L || f.Length % FrameSize != 0) return false; var b = new byte[FrameSize * 3]; f.ReadExactly(b, 0, b.Length); return Enumerable.Range(0, 3).All(k => b.AsSpan(k * FrameSize, 4).SequenceEqual(Marker)); }
            catch { return false; }
        }

        public static ushort[] Profile(byte[] fr, int offset)
        {
            var o = new ushort[Bins]; var bit = 0;
            for (var i = 0; i < Bins; i++) { var v = 0; for (var k = 0; k < 20; k++, bit++) v = (v << 1) | ((fr[offset + 83 + (bit >> 3)] >> (7 - (bit & 7))) & 1); o[i] = (ushort)(v >> 4); }
            return o;
        }

        public static Result Decode(string path, string outDir, Action<string>? log = null, int tile = 2000)
        {
            Directory.CreateDirectory(outDir); var data = File.ReadAllBytes(path); var n = data.Length / FrameSize; var prof = new List<ushort[]>(n);
            var fr = new byte[FrameSize]; for (var i = 0; i < n; i++) { Array.Copy(data, i * FrameSize, fr, 0, FrameSize); if (fr[0] != Marker[0] || fr[1] != Marker[1]) continue; prof.Add(Profile(fr, 0)); }
            var images = new List<string>(); if (prof.Count < 10) return new Result(prof.Count, images);
            var all = prof.SelectMany(p => p).ToArray(); Array.Sort(all); double lo = all[(int)(all.Length * 0.02)], hi = all[(int)(all.Length * 0.98)]; if (hi - lo < 16) hi = lo + 16;
            for (var t0 = 0; t0 < prof.Count; t0 += tile)
            {
                var w = Math.Min(tile, prof.Count - t0); if (w < 50) break; var img = new byte[w * Bins];
                for (var x = 0; x < w; x++) for (var y = 0; y < Bins; y++) img[y * w + x] = (byte)Math.Clamp((prof[t0 + x][y] - lo) * 255 / (hi - lo), 0, 255);
                var png = Path.Combine(outDir, $"cloudsat_cpr_{t0 / tile + 1:000}.png"); PngWriter.Save(png, img, w, Bins, 1); images.Add(png);
            }
            log?.Invoke($"CloudSat CPR: {prof.Count} profili, {images.Count} immagini");
            return new Result(prof.Count, images);
        }
    }
}
