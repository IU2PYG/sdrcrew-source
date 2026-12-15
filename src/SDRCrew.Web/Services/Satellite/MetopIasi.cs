using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The spectra of IASI, the infrared sounder of the MetOp satellites: virtual channel 10, APIDs 130/135/140/145 (the four pixels of a view), 8960 bytes.
    /// Byte 22 is the view (1..30), bytes 34-35 count the scan lines, and from byte 320 there are 523 groups of 16 samples, each group with its own width of
    /// 6..10 bits, packed from the least significant bit of big-endian 16-bit words; a sample is given left-aligned in 16 bits.
    /// The widths were measured on the reference product of a public MetOp-B recording (Sat Archive; the packing itself as documented by SatDump's reader):
    /// they belong to the on-board configuration seen there, and fill the packet to the last word. The compared packets agree on all 8368 samples.
    /// Raw instrument samples only: no wavenumbers, no calibration, no temperatures; <see cref="Maps"/> places a window sample on the Earth (verified on the coast of a MetOp-B pass, 2024-11-30: score 6.1 against 4.6 mirrored).
    /// </summary>
    public static class MetopIasi
    {
        public const int Vc = 10, PacketBytes = 8960, Groups = 523, PerGroup = 16, Samples = Groups * PerGroup, EarthViews = 30;
        private const int DataByte = 320;

        // one character per group: its width in bits, in hexadecimal
        private const string Widths =
            "788888988999988899999999999999a9a9aaa999aaa999999999999999999999999999999999999999999999999999999999" +

            "999999999999999999999999999999999aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa999999a99" +

            "9999999989888888888887888888888888888888888877777777777777777777778877777887877888877888888778887888" +

            "8888888888888878888878888899999999999999aaaa99999999999999999999999999999999999999998888888777777666" +

            "6666666666666666667777777777778888888888887777777777777777777777777777777777777777778887777777777777" +

            "77777676666666666666666";

        /// <summary>Line = scan line counter; View 1..30; Row/Column = place of this pixel in the 2 x 2 pixels of the view, in picture coordinates.</summary>
        public sealed record Pixel(int Line, int View, int Row, int Column, ushort[] Samples, DateTime? Time = null);

        public static Pixel? Packet(ReadOnlySpan<byte> packet)
        {
            if (packet.Length != PacketBytes) return null;
            var (row, column) = (((packet[0] & 7) << 8) | packet[1]) switch { 130 => (1, 1), 135 => (0, 1), 140 => (1, 0), 145 => (0, 0), _ => (-1, -1) };
            if (row < 0) return null;
            var samples = new ushort[Samples];
            var bit = 0;
            for (var s = 0; s < Samples; s++)
            {
                var width = Widths[s / PerGroup] - '0';
                if (width > 9) width = Widths[s / PerGroup] - 'a' + 10;
                var value = 0;
                for (var b = 0; b < width; b++, bit++)
                {
                    var at = DataByte + bit / 16 * 2;
                    var word = (packet[at] << 8) | packet[at + 1];
                    value |= ((word >> (bit % 16)) & 1) << b;
                }
                samples[s] = (ushort)(value << (16 - width));
            }
            return new Pixel((packet[34] << 8) | packet[35], packet[22], row, column, samples, SwathGeo.MetopTime(packet));
        }

        /// <summary>
        /// Pictures of four samples (iasi_sample_NNNN.png, 60 pixels across, two lines per scan) and iasi_spectrum.png (one line per scan: all samples of one
        /// central pixel). Views not received stay black.
        /// </summary>
        public static IReadOnlyList<string> Save(IReadOnlyList<Pixel> pixels, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            var earth = pixels.Where(p => p.View is >= 1 and <= EarthViews).ToList();
            if (earth.Count < EarthViews * 4) return files;

            // line counter (16 bits, may wrap) relative to a typical one, so that a damaged counter cannot make a huge picture
            var middle = earth[earth.Count / 2].Line;
            var placed = earth.Select(p => (Pixel: p, Line: (int)(short)(p.Line - middle))).Where(p => Math.Abs(p.Line) < 1000).ToList();
            var first = placed.Min(p => p.Line);
            var scans = placed.Max(p => p.Line) - first + 1;
            const int width = EarthViews * 2;

            foreach (var sample in new[] { 100, 1000, 1600, 3000 })
            {
                var rows = Enumerable.Range(0, scans * 2).Select(_ => new ushort[width]).ToList();
                foreach (var (p, line) in placed)
                    rows[(line - first) * 2 + p.Row][width - 1 - ((p.View - 1) * 2 + p.Column)] = p.Samples[sample];
                files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"iasi_sample_{sample:0000}.png"), rows, zeroIsMissing: true));
            }
            var spectra = Enumerable.Range(0, scans).Select(_ => new ushort[Samples]).ToList();
            foreach (var (p, line) in placed)
                if (p.View == 15 && p.Row == 0 && p.Column == 0) p.Samples.CopyTo(spectra[line - first], 0);
            files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, "iasi_spectrum.png"), spectra, zeroIsMissing: true));
            log?.Invoke($"IASI spettri: {scans} righe di scansione, {placed.Count} spettri (campioni grezzi)");
            return files;
        }

        /// <summary>Scan step between the 30 views (degrees) and spacing of the 2 x 2 pixels of a view; scan period in seconds.</summary>
        public const double ViewStepDeg = 3.3, PixelPitchDeg = 1.25, ScanSeconds = 8;

        /// <summary>
        /// Maps of some window samples (mappa_iasi_NNNN.png): the picture of <see cref="Save"/> (60 columns, 2 lines per scan) placed on the Earth
        /// from the TLE. The 30 views step 3.3 degrees across the track and the four pixels of a view sit 1.25 degrees apart; the satellite moves
        /// while the mirror steps, so each view has its own time. Which way the scan runs is taken from the coast, like the other sounders.
        /// </summary>
        public static IReadOnlyList<string> Maps(IReadOnlyList<Pixel> pixels, string tle1, string tle2, string outDir, Action<string>? log = null, int[]? samples = null, double dtSeconds = 0)
        {
            var files = new List<string>();
            var earth = pixels.Where(p => p.View is >= 1 and <= EarthViews && p.Time != null).ToList();
            if (earth.Count < EarthViews * 8) return files;
            // one entry per scan line: the median time of its pixels
            var middle = earth[earth.Count / 2].Line;
            var byLine = earth.Select(p => (Pixel: p, Line: (int)(short)(p.Line - middle))).Where(p => Math.Abs(p.Line) < 1000).GroupBy(p => p.Line).OrderBy(g => g.Key).ToList();
            if (byLine.Count < 10) return files;
            const int width = EarthViews * 2;
            var times = new List<DateTime>(); var scanImages = new Dictionary<int, List<ushort[]>>();
            samples ??= new[] { 1000 };
            foreach (var s in samples) scanImages[s] = new List<ushort[]>();
            foreach (var g in byLine)
            {
                var t = g.Select(x => x.Pixel.Time!.Value).OrderBy(x => x).ToList()[g.Count() / 2];
                times.Add(t);
                foreach (var s in samples)
                {
                    var rows = new[] { new ushort[width], new ushort[width] };
                    foreach (var (p, _) in g) rows[p.Row][width - 1 - ((p.View - 1) * 2 + p.Column)] = p.Samples[s];
                    scanImages[s].Add(rows[0]); scanImages[s].Add(rows[1]);
                }
            }
            // picture column x holds view (59 - x) / 2 + 1, column (59 - x) % 2
            var angles = Enumerable.Range(0, width).Select(x => { var k = width - 1 - x; return ((k / 2 + 1) - 15.5) * ViewStepDeg + (k % 2 == 0 ? -1 : 1) * PixelPitchDeg / 2; }).ToArray();
            var viewDt = Enumerable.Range(0, width).Select(x => (((width - 1 - x) / 2 + 1) - 15.5) * ScanSeconds / 37.5).ToArray();
            var channels = new List<IReadOnlyList<ushort[]>>(); foreach (var s in samples) channels.Add(scanImages[s]);
            // every scan is two picture lines, the two rows of pixels, about 3.5 s apart along the track (1.25 degrees at 7 km/s)
            var result = new List<string>();
            for (var i = 0; i < samples.Length; i++)
                result.AddRange(SwathGeo.MapChannels("iasi", times, new[] { channels[i] }, new[] { 0 }, ViewStepDeg, tle1, tle2, outDir, log, samples[i], 2, 3.5, angles, viewDt, dtSeconds));
            return result;
        }
    }
}
