using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// VIIRS, the imager of Suomi NPP and NOAA-20/21, from their X-band direct broadcast frames (1024-byte CADUs, virtual channel 16): one APID per band,
    /// a scan segment of 16 detector lines (32 for the I bands) per run of packets, every detector line in six aggregation zones compressed with the CCSDS 121
    /// (Rice) coder at 15 bits, a block of 8 and a reference interval of 128 blocks. Layout as documented by SatDump's reader (facts only).
    /// Some bands are sent as the difference from another one (M5 from M4, ...); the decoder adds the reference back. Raw counts: no calibration, no
    /// bow-tie correction, no geolocation.
    /// </summary>
    public static class JpssViirs
    {
        public sealed record Band(string Name, int Apid, bool Imaging, bool Oversampled, string? Reference);

        public static readonly Band[] Bands =
        {
            new("M1", 804, false, true, "M2"), new("M2", 803, false, true, "M3"), new("M3", 802, false, true, "M4"), new("M4", 800, false, true, null),
            new("M5", 801, false, true, "M4"), new("M6", 805, false, false, null), new("M7", 806, false, true, null), new("M8", 809, false, false, "M10"),
            new("M9", 807, false, false, null), new("M10", 808, false, false, null), new("M11", 810, false, false, "M10"), new("M12", 812, false, false, null),
            new("M13", 811, false, true, null), new("M14", 816, false, false, "M15"), new("M15", 815, false, false, null), new("M16", 814, false, false, null),
            new("I1", 818, true, false, null), new("I2", 819, true, false, "I1"), new("I3", 820, true, false, "I2"),
            new("I4", 813, true, false, "M12"), new("I5", 817, true, false, "M15"),
        };

        private static readonly int[] MZones = { 640, 368, 592, 592, 368, 640 }, IZones = { 1280, 736, 1184, 1184, 736, 1280 }, MOver = { 1, 2, 3, 3, 2, 1 };
        public const int MWidth = 3200, IWidth = 6400;

        private sealed class Segment { public ushort[]?[] Rows = null!; }   // a row is null until something was received for it

        /// <summary>
        /// Length of the frames of a file: 1024 bytes (Suomi NPP, 892-byte VCDU plus Reed-Solomon) or 1279 bytes (the "HRD" of NOAA-20/21, 1115-byte VCDU plus 5 interleaved
        /// RS(255,223) codewords), read off the distance between the first two sync markers.
        /// </summary>
        public static int FrameLength(string path)
        {
            using var f = File.OpenRead(path); var b = new byte[4096]; var n = f.Read(b, 0, b.Length);
            var first = -1;
            for (var i = 0; i + 4 <= n; i++)
            {
                if (b[i] != 0x1A || b[i + 1] != 0xCF || b[i + 2] != 0xFC || b[i + 3] != 0x1D) continue;
                if (first < 0) first = i; else return i - first is 1024 or 1279 ? i - first : 1024;
            }
            return 1024;
        }

        /// <summary>Whether a file of CADUs carries VIIRS: virtual channel 16 of Suomi NPP (157), NOAA-20 (159) or NOAA-21 (177).</summary>
        public static bool Looks(string path)
        {
            if (!File.Exists(path)) return false;
            var len = FrameLength(path);
            using var f = File.OpenRead(path);
            var b = new byte[len];
            var n16 = 0;
            for (var n = 0; n < 3000 && f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length; n++)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D) continue;
                int scid = ((b[4] & 0x3F) << 2) | (b[5] >> 6), vc = b[5] & 0x3F;
                if (scid is 157 or 159 or 177 && vc == 16) n16++;
            }
            return n16 >= 50;
        }

        private static IEnumerable<byte[]> Vcdus(string path)
        {
            var len = FrameLength(path); var vcdu = len == 1279 ? 1115 : 892;
            using var f = new BufferedStream(File.OpenRead(path), 1 << 20);
            var b = new byte[len];
            while (f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D) continue;
                if ((((b[4] & 0x3F) << 2) | (b[5] >> 6)) is not (157 or 159 or 177)) continue;
                yield return b.AsSpan(4, vcdu).ToArray();
            }
        }

        /// <summary>The pictures by band name, as [line][column] counts (raw 15-bit differences resolved against their reference band), 0 where nothing arrived.</summary>
        public static Dictionary<string, List<ushort[]>> FromPackets(IEnumerable<byte[]> packets, bool resolveReferences = true) => FromPackets(packets, resolveReferences, null);

        /// <summary>Like the other overload; <paramref name="scanTimes"/> receives the UTC of every scan (one entry per run of 16 M-band or 32 I-band lines, in the order of the lines).</summary>
        public static Dictionary<string, List<ushort[]>> FromPackets(IEnumerable<byte[]> packets, bool resolveReferences, List<DateTime>? scanTimes)
        {
            var byApid = Bands.ToDictionary(b => b.Apid);
            var segments = Bands.ToDictionary(b => b.Name, _ => new SortedDictionary<long, Segment>());
            var current = new Dictionary<int, (long Key, Segment Seg, int End)>();
            foreach (var p in packets)
            {
                if (p.Length < 100) continue;
                var apid = ((p[0] & 7) << 8) | p[1];
                if (!byApid.TryGetValue(apid, out var band)) continue;
                var seq = ((p[2] & 0x3F) << 8) | p[3];
                var height = band.Imaging ? 32 : 16;
                var width = band.Imaging ? IWidth : MWidth;
                if ((p[2] >> 6) == 1)
                {
                    var key = ((long)((p[6] << 8) | p[7]) << 32) | ((long)p[8] << 24 | (long)p[9] << 16 | (long)p[10] << 8 | p[11]);
                    var seg = new Segment { Rows = new ushort[]?[height] };
                    segments[band.Name][key] = seg;
                    current[apid] = (key, seg, seq + p[6 + 8] + 2);
                    continue;
                }
                if (!current.TryGetValue(apid, out var cur) || seq > cur.End) continue;
                int detector = p[6 + 19];
                if (detector >= height) continue;
                var pattern = (uint)(p[6 + 20] << 24 | p[6 + 21] << 16 | p[6 + 22] << 8 | p[6 + 23]);
                var zones = band.Imaging ? IZones : MZones;
                var at = 6 + 88;
                var x = 0;
                for (var z = 0; z < 6; z++)
                {
                    if (at + 4 > p.Length) break;
                    var cs = (p[at + 2] << 8) | p[at + 3];
                    var len = cs - 4;
                    var over = band.Oversampled ? MOver[z] : 1;
                    var next = at + cs + 8;
                    if (len > 8 && at + 4 + len <= p.Length)
                    {
                        var sync = at + cs + 4 + 4 <= p.Length ? (uint)(p[at + cs + 4] << 24 | p[at + cs + 5] << 16 | p[at + cs + 6] << 8 | p[at + cs + 7]) : 0xC000FFEE;
                        if (sync == pattern || sync == 0xC000FFEE)
                        {
                            var raw = Rice121.Decode(p, at + 4, at + 4 + len, 15, 8, true, 128, zones[z] * over);
                            var row = cur.Seg.Rows[height - 1 - detector] ??= new ushort[width];
                            for (var i = 0; i < zones[z] && i * over + over <= raw.Count; i++)
                            {
                                var s = 0;
                                for (var k = 0; k < over; k++) s += raw[i * over + k];
                                row[x + i] = (ushort)Math.Clamp(s / over, 0, 65535);
                            }
                        }
                    }
                    x += zones[z];
                    at = next;
                }
            }

            if (resolveReferences)
                foreach (var band in Bands.Where(b => b.Reference != null))
                {
                    var refSegs = segments[band.Reference!];
                    var decim = band.Name is "I4" or "I5" ? 2 : 1;
                    foreach (var (key, seg) in segments[band.Name])
                    {
                        refSegs.TryGetValue(key, out var rs);
                        for (var y = 0; y < seg.Rows.Length; y++)
                        {
                            var own = seg.Rows[y];
                            var other = rs?.Rows[y / decim];
                            if (own == null) continue;
                            if (other == null) { seg.Rows[y] = null; continue; }           // no reference: nothing meaningful to show
                            for (var xx = 0; xx < own.Length; xx++)
                            {
                                var rv = other[xx / decim];
                                own[xx] = own[xx] == 0 || rv == 0 ? (ushort)0 : (ushort)Math.Clamp(own[xx] + rv - 16383, 1, 65535);
                            }
                        }
                    }
                }

            var keys = segments.Values.SelectMany(d => d.Keys).Distinct().OrderBy(k => k).ToList();
            if (scanTimes != null) foreach (var k in keys) scanTimes.Add(Utc(k));
            var images = new Dictionary<string, List<ushort[]>>();
            foreach (var band in Bands)
            {
                var list = new List<ushort[]>();
                var height = band.Imaging ? 32 : 16;
                var blank = new ushort[band.Imaging ? IWidth : MWidth];
                foreach (var k in keys)
                {
                    segments[band.Name].TryGetValue(k, out var s);
                    for (var i = 0; i < height; i++) list.Add(s?.Rows[i] ?? blank);
                }
                images[band.Name] = list;
            }
            return images;
        }

        public static Dictionary<string, List<ushort[]>> FromFile(string path, bool resolveReferences = true) =>
            FromPackets(Packets(path), resolveReferences);

        /// <summary>The 1279-byte frames of NOAA-20/21 carry a nine-byte insert zone before the packet header pointer; Suomi NPP has none.</summary>
        private static IEnumerable<byte[]> Packets(string path) => FrameLength(path) == 1279 ? SpacePackets.Read(Vcdus(path), 16, headerAt: 15, zoneStart: 17) : SpacePackets.Read(Vcdus(path), 16, headerAt: 6, zoneStart: 8);

        /// <summary>The pictures plus the UTC of each scan.</summary>
        public static (Dictionary<string, List<ushort[]>> Images, List<DateTime> ScanTimes) FromFileTimed(string path)
        {
            var times = new List<DateTime>();
            var images = FromPackets(Packets(path), true, times);
            return (images, times);
        }

        /// <summary>Segment key (CCSDS day since 1958-01-01 in the high half, milliseconds of the day in the low half) to UTC.</summary>
        public static DateTime Utc(long key) => new DateTime(1958, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(key >> 32).AddMilliseconds(key & 0xFFFFFFFFL);

        /// <summary>One scan lasts 1.7864 s; the earth view (±56.28 degrees from nadir) is a part of it.</summary>
        public const double ScanSeconds = 1.7864, HalfScanDeg = 56.28, EarthViewSeconds = 1.317, NadirDelaySeconds = 0.66;

        /// <summary>
        /// Scan angle of every sample of a line. The mirror turns at a constant rate, the samples are taken at equal angle steps and then aggregated on board: 3 samples into one at the
        /// middle of the swath, 2 into one in the middle zones, none at the edges (that keeps the footprint size about constant). Column c of a zone with aggregation a therefore sits at
        /// the centre of the a native samples it was made of.
        /// </summary>
        public static double[] ScanAngles(bool imaging)
        {
            var zones = imaging ? IZones : MZones; var native = 0; for (var z = 0; z < 6; z++) native += zones[z] * MOver[z];
            var angles = new double[zones.Sum()]; var x = 0; var pos = 0.0;
            for (var z = 0; z < 6; z++)
                for (var i = 0; i < zones[z]; i++, x++) { angles[x] = ((pos + MOver[z] / 2.0) / native - 0.5) * 2 * HalfScanDeg; pos += MOver[z]; }
            return angles;
        }

        /// <summary>A scan whose header was damaged has a wild time; it is replaced by the one before plus a scan period (the lines of a pass are in time order).</summary>
        public static List<DateTime> CleanTimes(IReadOnlyList<DateTime> times, double period = ScanSeconds)
        {
            var res = times.ToList(); if (res.Count == 0) return res;
            var mid = res.OrderBy(t => t).ElementAt(res.Count / 2);
            for (var i = 0; i < res.Count; i++)
                if (Math.Abs((res[i] - mid).TotalMinutes) > 60 || (i > 0 && res[i] < res[i - 1].AddSeconds(-1)) || (i > 0 && (res[i] - res[i - 1]).TotalMinutes > 15))
                    res[i] = i > 0 ? res[i - 1].AddSeconds(period) : mid.AddSeconds(-period * res.Count / 2);
            return res;
        }

        /// <summary>Maps of some bands (names like "M5", "M15"); needs the scan times and a TLE of the satellite.</summary>
        public static IReadOnlyList<string> Maps(Dictionary<string, List<ushort[]>> images, IReadOnlyList<DateTime> scanTimes, string[] bands, string tle1, string tle2, string outDir, Action<string>? log = null, double dtSeconds = 0)
        {
            var files = new List<string>();
            scanTimes = CleanTimes(scanTimes);
            foreach (var name in bands)
            {
                if (!images.TryGetValue(name, out var rows) || rows.Count == 0) continue;
                var imaging = name[0] == 'I'; var per = imaging ? 32 : 16;
                var angles = ScanAngles(imaging); var dt = angles.Select(a => a / (2 * HalfScanDeg) * EarthViewSeconds).ToArray();     // time of each view from the nadir one
                var chans = new List<IReadOnlyList<ushort[]>> { rows };
                files.AddRange(SwathGeo.MapChannels("viirs_" + name, scanTimes, chans, new[] { 0 }, 0, tle1, tle2, outDir, log, 1, per, ScanSeconds / per, angles, dt, NadirDelaySeconds + dtSeconds, imaging ? 3200 : 2400));
            }
            return files;
        }

        /// <summary>NORAD number of the satellite a file comes from (Suomi NPP 37849, NOAA-20 43013, NOAA-21 54234), 0 if it cannot be told.</summary>
        public static int Norad(string path)
        {
            var len = FrameLength(path); using var f = File.OpenRead(path); var b = new byte[len];
            for (var n = 0; n < 3000 && f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length; n++)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D) continue;
                switch (((b[4] & 0x3F) << 2) | (b[5] >> 6)) { case 157: return 37849; case 159: return 43013; case 177: return 54234; }
            }
            return 0;
        }

        /// <summary>One PNG per band that holds anything (viirs_M15.png ...); with <paramref name="tle"/> (NORAD number to the two TLE lines) also maps of M5 (red) and M15 (thermal infrared).</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null, Func<int, (string, string)?>? tle = null)
        {
            var (images, times) = FromFileTimed(path);
            var files = new List<string>();
            Directory.CreateDirectory(outDir);
            foreach (var (name, rows) in images)
            {
                if (rows.Count == 0 || !rows.Any(r => r.AsSpan().IndexOfAnyExcept((ushort)0) >= 0)) continue;
                files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"viirs_{name}.png"), rows, zeroIsMissing: true));
            }
            if (tle != null && Norad(path) is var norad && norad > 0 && tle(norad) is { } t)
                files.AddRange(Maps(images, times, new[] { "M5", "M15" }, t.Item1, t.Item2, outDir, log));
            log?.Invoke($"VIIRS: {files.Count} bande (conteggi grezzi)");
            return files;
        }
    }
}
