using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The imager of IASI, the infrared sounder of the MetOp satellites: virtual channel 10, APID 150, one 6202-byte space packet per view. Byte 22 is the view
    /// (1..30 across the swath, higher numbers are calibration views), bytes 34-35 count the scan lines, and from byte 56 there are 64 x 64 pixels of 12 bits.
    /// The raw pixels carry a strong fixed pattern; it disappears subtracting, pixel by pixel, the median of calibration views 35 and 36.
    /// Found on a public MetOp-B recording: tiles turned a quarter clockwise and placed from view 30 (left) to view 1 correlate about 0.85 with the Sat Archive's
    /// reference picture, which also warps them geometrically and so is not identical. Brightness temperatures come from the same dark views, the warm
    /// views 32 and 33 and the black body temperature sent with APID 180 (as SatDump). No geometric correction, no map.
    /// </summary>
    public static class MetopIasiImager
    {
        public const int Vc = 10, Apid = 150, PacketBytes = 6202, Side = 64, EarthViews = 30;
        private const int FirstPixelByte = 56;

        public sealed record View(int Line, int Number, ushort[] Pixels) { public double Bbt { get; init; } }
        public const int CalibrationApid = 180;
        private const double WaveNumber = 877.19, SpaceKelvin = 2.73;

        /// <summary>The black body temperature (K) of an APID 180 packet, null for any other packet.</summary>
        public static double? BlackBody(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < 782 || (((packet[0] & 7) << 8) | packet[1]) != CalibrationApid) return null;
            var t = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(28)) / 1000.0;
            return t is > 150 and < 400 ? t : null;
        }

        public static View? Row(ReadOnlySpan<byte> packet)
        {
            if (packet.Length != PacketBytes || (((packet[0] & 7) << 8) | packet[1]) != Apid) return null;
            var pixels = new ushort[Side * Side];
            for (var i = 0; i < pixels.Length; i += 2)
            {
                var at = FirstPixelByte + i / 2 * 3;
                pixels[i] = (ushort)((packet[at] << 4) | (packet[at + 1] >> 4));
                pixels[i + 1] = (ushort)(((packet[at + 1] & 15) << 8) | packet[at + 2]);
            }
            return new View((packet[34] << 8) | packet[35], packet[22], pixels);
        }

        /// <summary>The picture (iasi_imager.png), 30 tiles wide, one row of tiles per scan line; views not received stay black.</summary>
        public static IReadOnlyList<string> Save(IReadOnlyList<View> views, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            var earth = views.Where(v => v.Number >= 1 && v.Number <= EarthViews).ToList();
            var dark = views.Where(v => v.Number is 35 or 36).ToList();
            if (earth.Count < EarthViews || dark.Count == 0) return files;

            var pattern = new int[Side * Side];
            var column = new ushort[dark.Count];
            for (var i = 0; i < pattern.Length; i++)
            {
                for (var k = 0; k < dark.Count; k++) column[k] = dark[k].Pixels[i];
                Array.Sort(column);
                pattern[i] = column[column.Length / 2];
            }

            // line counter (16 bits, may wrap) relative to a typical one, so that a damaged counter cannot make a huge picture
            var middle = earth[earth.Count / 2].Line;
            var placed = earth.Select(v => (View: v, Line: (int)(short)(v.Line - middle))).Where(p => Math.Abs(p.Line) < 1000).ToList();
            var first = placed.Min(p => p.Line);
            int width = EarthViews * Side, height = (placed.Max(p => p.Line) - first + 1) * Side;
            var values = new int[width * height];
            Array.Fill(values, int.MinValue);
            foreach (var (view, line) in placed)
            {
                int left = (EarthViews - view.Number) * Side, top = (line - first) * Side;
                for (var y = 0; y < Side; y++)
                    for (var x = 0; x < Side; x++)
                    {
                        var source = (Side - 1 - x) * Side + y;          // quarter turn clockwise
                        values[(top + y) * width + left + x] = view.Pixels[source] - pattern[source];
                    }
            }
            var sorted = values.Where(v => v != int.MinValue).ToArray();
            Array.Sort(sorted);
            double lo = sorted[sorted.Length / 100], hi = sorted[sorted.Length - 1 - sorted.Length / 100];
            var img = new byte[values.Length];
            for (var i = 0; i < img.Length; i++)
                if (values[i] != int.MinValue) img[i] = (byte)Math.Clamp((int)Math.Round((values[i] - lo) * 255 / Math.Max(1, hi - lo)), 0, 255);
            var kelvin = Temperatures(views, pattern, placed, first, width, height);
            if (kelvin != null) ProductOutput.Temperature(outDir, "iasi_imager", kelvin, width, height, files);
            var path = Path.Combine(outDir, "iasi_imager.png");
            PngWriter.Save(path, img, width, height, 1);
            files.Add(path);
            log?.Invoke($"IASI immagine: {height / Side} righe di scansione, {placed.Count} riquadri");
            return files;
        }

        /// <summary>
        /// Brightness temperature of every pixel of the picture, detector by detector: the dark view is the cold space (<paramref name="dark"/>), the
        /// views 32 and 33 of the same scan line the black body. NaN where the line has no warm view or no temperature; null when no line has them.
        /// </summary>
        private static double[]? Temperatures(IReadOnlyList<View> views, int[] dark, List<(View View, int Line)> placed, int first, int width, int height)
        {
            var warm = views.Where(v => v.Number is 32 or 33 && v.Bbt > 0).GroupBy(v => v.Line).ToDictionary(g => g.Key, g => g.ToArray());
            if (warm.Count == 0) return null;
            double Radiance(double t) => ProductOutput.C1 * WaveNumber * WaveNumber * WaveNumber / (Math.Exp(ProductOutput.C2 * WaveNumber / t) - 1);
            var kelvin = new double[width * height]; Array.Fill(kelvin, double.NaN);
            var space = Radiance(SpaceKelvin); var any = false;
            foreach (var (view, line) in placed)
            {
                if (!warm.TryGetValue(view.Line, out var w)) continue;
                var hot = Radiance(w[0].Bbt);
                int left = (EarthViews - view.Number) * Side, top = (line - first) * Side;
                for (var y = 0; y < Side; y++)
                    for (var x = 0; x < Side; x++)
                    {
                        var source = (Side - 1 - x) * Side + y;
                        var count = w.Average(v => (double)v.Pixels[source]) - dark[source];
                        if (count <= 0 || view.Pixels[source] == 0) continue;
                        var radiance = space + (view.Pixels[source] - dark[source]) / count * (hot - space);
                        var t = ProductOutput.BrightnessTemperature(radiance, WaveNumber);
                        if (t is > 100 and < 400) { kelvin[(top + y) * width + left + x] = t; any = true; }
                    }
            }
            return any ? kelvin : null;
        }
    }
}
