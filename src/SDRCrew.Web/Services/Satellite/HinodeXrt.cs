using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Hinode science packets (S-band dump, 1024-byte CADU, VC4). The X-ray telescope (XRT) sends each picture part as a complete 12-bit JPEG
    /// (SOI, DQT, DRI 64, SOF1, DHT, SOS, data) split over space packets: a 114-byte header packet (sequence flag 1) with the part geometry,
    /// then continuation packets (flag 0) and a last one (flag 2). The JPEG sits at byte 10 of each continuation packet.
    /// Parts are placed on the full-image canvas at their base point. A lost packet leaves a hole that the restart markers resynchronise.
    /// Streams: XRT 426/427, EIS 458/459, FLT 332/333, SPP 334/335 (observation 1 / 2).
    /// </summary>
    public static class HinodeXrt
    {
        public sealed record Part(int MainId, int FullX, int FullY, int BaseX, int BaseY, int PartX, int PartY, int CompMode, int Qt, int Packets, int Lost, ushort[]? Pixels, byte[]? Stream = null);
        public sealed record Result(IReadOnlyList<Part> Parts, IReadOnlyList<string> Images);

        private static int Seq(byte[] p) => ((p[2] & 0x3F) << 8) | p[3];

        public static List<Part> Parts(IEnumerable<byte[]> packets)
        {
            var list = new List<Part>(); var data = new List<byte>(); byte[]? head = null; var count = 0; var lost = 0; var last = -1;
            void Flush()
            {
                if (head == null) return;
                int Be16(int o) => (head[6 + o] << 8) | head[7 + o];
                var full = (Be16(30), Be16(32)); var bp = (Be16(34), Be16(36)); var ps = (Be16(38), Be16(40));
                var comp = head[6 + 42] & 7; var qt = head[6 + 43] & 7; var mainId = Be16(20);
                ushort[]? px = null;
                if (comp == 7 && data.Count > 100)
                {
                    var im = Jpeg12.Decode(data.ToArray());
                    if (im != null && im.Width == ps.Item1 && im.Height == ps.Item2) px = im.Pixels;
                }
                list.Add(new Part(mainId, full.Item1, full.Item2, bp.Item1, bp.Item2, ps.Item1, ps.Item2, comp, qt, count, lost, px, data.ToArray()));
                head = null; data.Clear(); count = 0; lost = 0; last = -1;
            }
            foreach (var p in packets)
            {
                if (p.Length < 8) continue;
                var flag = p[2] >> 6;
                if (flag == 1) { Flush(); if (p.Length >= 6 + 44) head = p; last = Seq(p); continue; }
                if (head == null) continue;
                var s = Seq(p); if (last >= 0) lost += ((s - last - 1) & 0x3FFF); last = s;
                if (p.Length > 10) data.AddRange(new ArraySegment<byte>(p, 10, p.Length - 10));
                count++;
                if (flag == 2) Flush();
            }
            Flush();
            return list;
        }

        public static Result Assemble(IEnumerable<byte[]> packets, string outDir, Action<string>? log = null)
        {
            Directory.CreateDirectory(outDir);
            var parts = Parts(packets); var images = new List<string>();
            foreach (var g in parts.Where(p => p.Pixels != null).GroupBy(p => (p.MainId, p.FullX, p.FullY)))
            {
                var (_, fx, fy) = g.Key; if (fx <= 0 || fy <= 0 || fx > 8192 || fy > 8192) continue;
                var canvas = new ushort[fx * fy];
                foreach (var p in g)
                    for (var y = 0; y < p.PartY; y++)
                    {
                        var cy = p.BaseY + y; if (cy < 0 || cy >= fy) continue;
                        for (var x = 0; x < p.PartX; x++) { var cx = p.BaseX + x; if (cx >= 0 && cx < fx) canvas[cy * fx + cx] = p.Pixels![y * p.PartX + x]; }
                    }
                // stretch the 12-bit counts to 8 bits between the 0.5 % and 99.8 % points
                var sorted = canvas.Where(v => v > 0).OrderBy(v => v).ToArray(); if (sorted.Length == 0) continue;
                double lo = sorted[(int)(sorted.Length * 0.005)], hi = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.998))]; if (hi <= lo) hi = lo + 1;
                var px = new byte[canvas.Length]; for (var i = 0; i < canvas.Length; i++) px[i] = (byte)Math.Clamp((canvas[i] - lo) / (hi - lo) * 255, 0, 255);
                var path = Path.Combine(outDir, $"xrt_{g.Key.MainId}.png"); PngWriter.Save(path, px, fx, fy); images.Add(path);
            }
            log?.Invoke($"Hinode XRT: {parts.Count} " + "parts, " + $"{parts.Count(p => p.Pixels != null)} decoded, {images.Count} pictures");
            return new Result(parts, images);
        }
    }
}
