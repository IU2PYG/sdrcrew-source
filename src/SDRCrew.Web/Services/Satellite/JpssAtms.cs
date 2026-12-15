using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// ATMS, the 22-channel microwave sounder of Suomi NPP and NOAA-20/21, from the X-band HRD frames: virtual channel 1, APID 528, one packet per view with
    /// the scan angle and 22 counts. A scan has 96 Earth views, 18 ms apart, every 8/3 s; the calibration views are left out. The column comes from the scan
    /// angle (mirrored, as in the usual pictures) and the line from the packet time. Compared on one public Suomi NPP recording with the Sat Archive's
    /// pictures: 12237 of 12700 views identical in the same column; 353 are the same counts in another column, in stretches with lost packets, and 110 are
    /// not in the reference. Raw counts only; NOAA-20/21 not tested.
    /// </summary>
    public static class JpssAtms
    {
        public const int Channels = 22, Width = 96, Apid = 528, VirtualChannel = 1;
        private const double ScanMs = 8000.0 / 3, ViewMs = 18, FirstAngle = 56030, AngleStep = 202.06;

        /// <summary>Spacecraft id of a VCDU (157 = Suomi NPP, 159 = NOAA-20, 177 = NOAA-21).</summary>
        public static int SpacecraftId(byte[] vcdu) => ((vcdu[0] & 0x3F) << 2) | (vcdu[1] >> 6);

        private static bool Ours(byte[] v) => v.Length >= 892 && SpacecraftId(v) is 157 or 159 or 177;

        public static bool Looks(IEnumerable<byte[]> vcdus) => vcdus.Count(Ours) >= 100;

        /// <summary>The scans in time order, each as [channel][view]; zero where nothing arrived.</summary>
        public static List<ushort[][]> Decode(IEnumerable<byte[]> vcdus) => DecodeTimed(vcdus).Select(s => s.Counts).ToList();

        /// <summary>Like <see cref="Decode"/>, with the UTC time of the first view of every scan (CCSDS day count since 1958-01-01 plus milliseconds).</summary>
        public static List<(DateTime Utc, ushort[][] Counts)> DecodeTimed(IEnumerable<byte[]> vcdus)
        {
            // one spacecraft only: a damaged header that looks like a sister satellite would break the frame counter
            var ids = vcdus.Take(4000).Where(Ours).GroupBy(SpacecraftId).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
            if (ids.Count == 0) return new List<(DateTime, ushort[][])>();
            return FromPacketsTimed(SpacePackets.Read(vcdus.Where(v => v.Length >= 892 && SpacecraftId(v) == ids[0]), VirtualChannel, headerAt: 6, zoneStart: 8));
        }

        public static List<ushort[][]> FromPackets(IEnumerable<byte[]> packets) => FromPacketsTimed(packets).Select(s => s.Counts).ToList();

        public static List<(DateTime Utc, ushort[][] Counts)> FromPacketsTimed(IEnumerable<byte[]> packets)
        {
            var science = packets.Where(p => p.Length == 62 && (((p[0] & 7) << 8) | p[1]) == Apid).ToList();
            if (science.Count == 0) return new List<(DateTime, ushort[][])>();
            var day = science.GroupBy(p => (p[6] << 8) | p[7]).OrderByDescending(g => g.Count()).First().Key;

            var scans = new SortedDictionary<long, (ushort[][] Counts, int[] Views)>();
            double? origin = null;
            foreach (var p in science)
            {
                var ms = ((long)p[8] << 24) | ((long)p[9] << 16) | ((long)p[10] << 8) | p[11];
                if (((p[6] << 8) | p[7]) != day || ms >= 86_400_000) continue;
                var angle = (((p[14] << 8) | p[15]) - (int)FirstAngle + 101) & 0xFFFF;
                var at = (angle - 101) / AngleStep;
                var view = (int)Math.Floor(at + 0.5);
                if (view is < 0 or >= Width || Math.Abs(at - view) > 0.3) continue;      // calibration view or damaged angle
                var start = ms - view * ViewMs;
                origin ??= start;
                var n = (long)Math.Floor((start - origin.Value) / ScanMs + 0.5);
                if (!scans.TryGetValue(n, out var scan))
                    scans[n] = scan = (Enumerable.Range(0, Channels).Select(_ => new ushort[Width]).ToArray(), new int[1]);
                for (var c = 0; c < Channels; c++) scan.Counts[c][Width - 1 - view] = (ushort)((p[18 + 2 * c] << 8) | p[19 + 2 * c]);
                scan.Views[0]++;
            }
            // a line with one or two views comes from a damaged time
            var t0 = new DateTime(1958, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day).AddMilliseconds(origin ?? 0);
            return scans.Where(s => s.Value.Views[0] >= 3).Select(s => (t0.AddMilliseconds(s.Key * ScanMs), s.Value.Counts)).ToList();
        }

        /// <summary>Maps of the window channels (16 = 88 GHz, 17 = 165 GHz) when a TLE close to the pass is given; the scan direction is taken from the coastline.</summary>
        public static IReadOnlyList<string> Maps(IReadOnlyList<(DateTime Utc, ushort[][] Counts)> scans, string tle1, string tle2, string outDir, Action<string>? log = null)
        {
            if (scans.Count < 20) return Array.Empty<string>();
            Directory.CreateDirectory(outDir);
            // scans are 8/3 s apart; a scan is placed at the time of its first (rightmost in our mirrored picture) view
            var chans = Enumerable.Range(0, Channels).Select(c => (IReadOnlyList<ushort[]>)scans.Select(s => s.Counts[c]).ToList()).ToList();
            return SwathGeo.MapChannels("atms", scans.Select(s => s.Utc).ToList(), chans, new[] { 15, 16 }, 1.11, tle1, tle2, outDir, log);
        }

        /// <summary>One PNG per channel (atms_01.png ... atms_22.png).</summary>
        public static IReadOnlyList<string> Save(IReadOnlyList<ushort[][]> scans, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            if (scans.Count < 8) return files;
            Directory.CreateDirectory(outDir);
            for (var c = 0; c < Channels; c++)
                files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"atms_{c + 1:00}.png"), scans.Select(s => s[c]).ToList(), zeroIsMissing: true));
            log?.Invoke($"ATMS: {scans.Count} righe, {Channels} canali (conteggi grezzi)");
            return files;
        }
    }
}
