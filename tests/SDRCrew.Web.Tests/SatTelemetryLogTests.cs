using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class SatTelemetryLogTests : IDisposable
    {
        private readonly string _old = SatTelemetryLog.Folder;
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "sdrcrew_tlmlog_" + Guid.NewGuid().ToString("N"));
        public SatTelemetryLogTests() { SatTelemetryLog.Folder = _dir; }
        public void Dispose() { SatTelemetryLog.Folder = _old; try { Directory.Delete(_dir, true); } catch { } }

        [Fact]
        public void OnlyNumericLinesAreKept()
        {
            var d = SatTelemetryLog.Parse(new[]
            {
                "    [gr-satellites: foo]", "    battery voltage = 7.81 V", "    temp = -12.5", "    callsign = IU2PYG", "    clock = 1.5e3 s", "    note = 12 abc def", "    big = 12345",
            });
            Assert.Equal(4, d.Count);
            Assert.Equal(7.81, d["battery voltage"]);
            Assert.Equal(-12.5, d["temp"]);
            Assert.Equal(1500, d["clock"]);
            Assert.Equal(12345, d["big"]);
        }

        [Fact]
        public void ReadingsComeBackOldestFirstPerSatellite()
        {
            var t = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            SatTelemetryLog.Record(40908, new[] { "vbat = 7.5 V", "temp = 10" }, t.AddMinutes(2));
            SatTelemetryLog.Record(40908, new[] { "vbat = 7.9 V" }, t);
            SatTelemetryLog.Record(99999, new[] { "vbat = 1 V" }, t);
            SatTelemetryLog.Record(0, new[] { "vbat = 2 V" }, t);                // unknown satellite: not kept
            Assert.Equal(new[] { "vbat", "temp" }, SatTelemetryLog.Fields(40908));
            var s = SatTelemetryLog.Series(40908, "vbat");
            Assert.Equal(2, s.Count);
            Assert.Equal(7.9, s[0].V); Assert.Equal(7.5, s[1].V);
            Assert.Single(SatTelemetryLog.Series(99999, "vbat"));
            Assert.Empty(SatTelemetryLog.Series(0, "vbat"));
        }

        [Fact]
        public void ScalePutsHighestAtTopAndKeepsTimeOrder()
        {
            var t = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            var pts = SatTelemetryLog.Scale(new[] { (t, 1.0), (t.AddMinutes(1), 3.0), (t.AddMinutes(4), 2.0) }, 300, 80);
            Assert.Equal(0, pts[0].X, 6); Assert.Equal(80, pts[0].Y, 6);       // lowest value at the bottom
            Assert.Equal(75, pts[1].X, 6); Assert.Equal(0, pts[1].Y, 6);        // highest at the top, a quarter of the way in time
            Assert.Equal(300, pts[2].X, 6); Assert.Equal(40, pts[2].Y, 6);
            var flat = SatTelemetryLog.Scale(new[] { (t, 5.0), (t.AddSeconds(30), 5.0) }, 300, 80);
            Assert.All(flat, p => Assert.Equal(40, p.Y, 6));
            Assert.Empty(SatTelemetryLog.Scale(Array.Empty<(DateTime, double)>(), 300, 80));
        }

        [Fact]
        public void DescribeFeedsTheLogWhenTheSatelliteIsKnown()
        {
            var lines = new[] { "    [EntrySat]", "    battery = 3.9 V", "    mode = safe" };
            Assert.Same(lines, SatTelemetry.Logged(lines, 12345));                // the lines come back unchanged
            Assert.Equal(new[] { "battery" }, SatTelemetryLog.Fields(12345));
            SatTelemetry.Logged(lines, 0);                                        // satellite not known: not kept
            Assert.Empty(SatTelemetryLog.Fields(0));
        }
    }
}
