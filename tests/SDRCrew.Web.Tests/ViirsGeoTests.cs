using System;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class ViirsGeoTests
    {
        [Theory]
        [InlineData(false, 3200)]
        [InlineData(true, 6400)]
        public void ScanAnglesAreSymmetricAndIncreasing(bool imaging, int width)
        {
            var a = JpssViirs.ScanAngles(imaging);
            Assert.Equal(width, a.Length);
            for (var i = 1; i < a.Length; i++) Assert.True(a[i] > a[i - 1]);
            Assert.InRange(a[0], -JpssViirs.HalfScanDeg, -JpssViirs.HalfScanDeg + 0.1);
            Assert.InRange(a[^1], JpssViirs.HalfScanDeg - 0.1, JpssViirs.HalfScanDeg);
            Assert.True(Math.Abs(a[0] + a[^1]) < 1e-9);
        }

        [Fact]
        public void NadirSamplesAreCoarserThanEdgeSamples()
        {
            var a = JpssViirs.ScanAngles(false);
            var edge = a[1] - a[0]; var nadir = a[1600] - a[1599];
            Assert.Equal(3.0, nadir / edge, 3);
        }

        [Fact]
        public void DamagedScanTimeIsReplaced()
        {
            var t0 = new DateTime(2025, 7, 12, 12, 25, 0, DateTimeKind.Utc);
            var times = Enumerable.Range(0, 10).Select(i => t0.AddSeconds(i * JpssViirs.ScanSeconds)).ToList();
            times[4] = new DateTime(1958, 1, 1, 0, 0, 24, DateTimeKind.Utc);
            var clean = JpssViirs.CleanTimes(times);
            Assert.InRange((clean[4] - times[3]).TotalSeconds, 1.7, 1.9);
            Assert.Equal(times[7], clean[7]);
        }
    }
}

namespace SDRCrew.Web.Tests
{
    public class HirsGeoTests
    {
        private static string Cs(string l) { var s = 0; foreach (var c in l) { if (char.IsDigit(c)) s += c - '0'; else if (c == '-') s++; } return l + (s % 10); }

        [Fact]
        public void MapsAreWrittenForASyntheticPass()
        {
            var l1 = Cs("1 33591U 09005A   26340.50000000  .00000000  00000-0  00000-0 0  999"); var l2 = Cs("2 33591  99.0000 100.0000 0013000  90.0000   0.0000 14.13000000    1");
            var t0 = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc); var rnd = new Random(1); var el = new System.Collections.Generic.List<NoaaHirs.Element>();
            for (var line = 0; line < 30; line++)
                for (var n = 0; n < NoaaHirs.Elements; n++)
                {
                    var c = new ushort[NoaaHirs.Channels]; for (var k = 0; k < c.Length; k++) c[k] = (ushort)(2000 + rnd.Next(200) + n * 5);
                    el.Add(new NoaaHirs.Element(line, n, c, t0.AddSeconds(line * 6.4 + n * 0.1)));
                }
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hirsmap" + Guid.NewGuid().ToString("N"));
            try
            {
                var files = NoaaHirs.Maps(el, l1, l2, dir);
                Assert.Equal(2, files.Count);
                Assert.All(files, f => Assert.True(System.IO.File.Exists(f)));
            }
            finally { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true); }
        }
    }

    public class SounderGeoTests
    {
        private static string Cs(string l) { var s = 0; foreach (var c in l) { if (char.IsDigit(c)) s += c - '0'; else if (c == '-') s++; } return l + (s % 10); }

        [Fact]
        public void IasiMapIsWrittenForASyntheticPass()
        {
            var l1 = Cs("1 38771U 12049A   26340.50000000  .00000000  00000-0  00000-0 0  999"); var l2 = Cs("2 38771  98.6000 100.0000 0013000  90.0000   0.0000 14.21000000    1");
            var t0 = new DateTime(2026, 12, 6, 12, 7, 0, DateTimeKind.Utc); var px = new System.Collections.Generic.List<MetopIasi.Pixel>();
            for (var line = 0; line < 40; line++)
                for (var v = 1; v <= 30; v++)
                    for (var r = 0; r < 2; r++)
                        for (var c = 0; c < 2; c++)
                            px.Add(new MetopIasi.Pixel(line, v, r, c, Enumerable.Range(0, MetopIasi.Samples).Select(k => (ushort)(20000 + (k + v * 7 + line) % 3000)).ToArray(), t0.AddSeconds(line * 8)));
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "iasimap" + Guid.NewGuid().ToString("N"));
            try
            {
                var files = MetopIasi.Maps(px, l1, l2, dir, null, new[] { 1000 });
                Assert.Single(files);
                Assert.True(System.IO.File.Exists(files[0]));
            }
            finally { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true); }
        }

        [Fact]
        public void MtvzaTimesUseTheMedianClockAndTheDayGiven()
        {
            // lines whose clocks (Moscow time) agree with their frame number, a few glitched ones
            var lines = new System.Collections.Generic.List<MeteorHrpt.Line>();
            for (var i = 0; i < 100; i++)
            {
                var sec = 11 * 3600 + 43 * 60 + 15 + (int)(i * 12 / MeteorMtvza.FramesPerSecond);
                lines.Add(new MeteorHrpt.Line(i == 3 ? 15 : sec / 3600, i == 3 ? 107 : sec / 60 % 60, sec % 60, 0, 3, new ushort[0][], i * 12));
            }
            var scans = new System.Collections.Generic.List<(ushort[][] Scan, int Frame)> { (new ushort[0][], 0), (new ushort[0][], 203) };
            var t = MeteorMtvza.Times(scans, lines, new DateTime(2024, 3, 17));
            Assert.Equal(DateTimeKind.Utc, t[0].Kind);
            Assert.Equal(8, t[0].Hour); Assert.Equal(43, t[0].Minute);
            Assert.InRange((t[1] - t[0]).TotalSeconds, 2.4, 2.6);
        }
    }
}
