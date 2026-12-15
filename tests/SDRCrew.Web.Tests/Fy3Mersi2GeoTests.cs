using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class Fy3Mersi2GeoTests
    {
        [Fact]
        public void Key_is_counted_from_the_J2000_noon()
        {
            // 9324 days after 2000-01-01 12:00 plus 1 936 848 ms
            var key = (9324UL << 48) | (1936848UL << 16) | 0x1D;
            Assert.Equal(new DateTime(2025, 7, 12, 12, 32, 16, 848, DateTimeKind.Utc), Fy3Mersi2.KeyUtc(key));
        }

        [Fact]
        public void Grid_indexes_keep_the_gap_of_a_lost_scan()
        {
            var idx = Fy3Mersi2.GridIndexes(new long[] { 0, 8200, 16400, 32800, 41000, 49200 });
            Assert.Equal(new[] { 0, 1, 2, 4, 5, 6 }, idx);
        }

        [Fact]
        public void Start_window_comes_from_the_time_keys()
        {
            var keys = new List<(long, ulong)>();
            for (var i = 0; i < 12; i++) keys.Add((i * 3000L, (9324UL << 48) | ((ulong)(1_900_000 + i * 5000) << 16)));
            var w = Fy3Mersi2.StartWindow(keys)!.Value;
            Assert.Equal(new DateTime(2025, 7, 12, 12, 30, 40, DateTimeKind.Utc), w.From);
            Assert.Equal(new DateTime(2025, 7, 12, 12, 34, 35, DateTimeKind.Utc), w.To);
        }

        // Maps of a real FengYun-3D recording; runs only when FY3D_CADU and FY3D_OUT are set. TLE of 2025-07-10 (CelesTrak, from the Wayback Machine).
        [Fact]
        public void Maps_of_a_real_recording()
        {
            var file = Environment.GetEnvironmentVariable("FY3D_CADU"); var outDir = Environment.GetEnvironmentVariable("FY3D_OUT");
            if (file == null || outDir == null) return;
            var l1 = Environment.GetEnvironmentVariable("FY3D_TLE1") ?? "1 43010U 17072A   25191.75450406  .00000021  00000+0  31528-4 0  9999"; var l2 = Environment.GetEnvironmentVariable("FY3D_TLE2") ?? "2 43010  98.9637 155.9553 0001012 355.8999   4.2168 14.19636937396544";
            var log = new List<string>();
            var (images, scanFrames) = Fy3Mersi2.FromFileWithFrames(file);
            var files = Fy3Mersi2.MapsOfFile(file, images, scanFrames, l1, l2, outDir, log.Add);
            File.WriteAllLines(Path.Combine(outDir, "mersi2_geo.txt"), log.Concat(files));
            Assert.NotEmpty(files);
        }
    }
}
