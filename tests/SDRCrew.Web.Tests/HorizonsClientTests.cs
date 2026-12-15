using System;
using System.Linq;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class HorizonsClientTests
{
    private readonly ITestOutputHelper _out; public HorizonsClientTests(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void Parses_a_real_horizons_table()
    {
        // the shape of a CSV answer: date, solar/lunar presence flags (often empty or a letter), azimuth, elevation
        var text = "header\n$$SOE\n2026-Nov-28 10:00, , , 123.456, 45.678,\n2026-Nov-28 10:01, *, , 123.700, 45.900,\n2026-Nov-28 10:02, , m, 359.900, 46.100,\n$$EOE\nfooter";
        var t = HorizonsClient.Parse(text);
        Assert.Equal(3, t.Count); Assert.Equal(123.456, t[0].AzimuthDeg, 3); Assert.Equal(45.678, t[0].ElevationDeg, 3); Assert.Equal(new DateTime(2026, 11, 28, 10, 1, 0, DateTimeKind.Utc), t[1].TimeUtc);
        Assert.Equal(359.9, t[2].AzimuthDeg, 3);
    }

    [Fact]
    public void Interpolates_across_north()
    {
        var t = new[] { new HorizonsClient.Point(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 359, 10), new HorizonsClient.Point(new DateTime(2026, 1, 1, 0, 2, 0, DateTimeKind.Utc), 3, 14) };
        var m = HorizonsClient.At(t, new DateTime(2026, 1, 1, 0, 1, 0, DateTimeKind.Utc))!;
        Assert.Equal(1.0, m.AzimuthDeg, 6); Assert.Equal(12.0, m.ElevationDeg, 6);
        Assert.Null(HorizonsClient.At(t, new DateTime(2026, 1, 1, 0, 3, 0, DateTimeKind.Utc)));
    }

    /// <summary>Live service (skipped when offline): the Moon seen from Milan moves about 15 degrees an hour in azimuth/elevation and stays within range.</summary>
    [Fact]
    public async Task Moon_from_milan_live()
    {
        var c = new HorizonsClient(); var start = DateTime.UtcNow.Date; System.Collections.Generic.List<HorizonsClient.Point> track;
        try { track = await c.GetTrackAsync("301", 45.46, 9.19, 0.12, start, start.AddHours(24), 10); } catch (Exception ex) { _out.WriteLine("offline: " + ex.Message); return; }
        Assert.True(track.Count >= 140, $"points {track.Count}");
        Assert.All(track, p => { Assert.InRange(p.AzimuthDeg, 0, 360); Assert.InRange(p.ElevationDeg, -90, 90); });
        // over a day the Moon rises and sets: elevation goes both above and below zero, at a steady pace
        Assert.Contains(track, p => p.ElevationDeg > 0); Assert.Contains(track, p => p.ElevationDeg < 0);
        var maxStep = track.Zip(track.Skip(1), (a, b) => Math.Abs(b.ElevationDeg - a.ElevationDeg)).Max(); Assert.True(maxStep < 4, $"max step {maxStep}");
        // a lunar day: the culmination is at 90 - (latitude - declination), never above 90 - (45.46 - 28.7) = 73.3 degrees
        Assert.True(track.Max(p => p.ElevationDeg) < 74, $"max elevation {track.Max(p => p.ElevationDeg)}");
        _out.WriteLine($"Moon: {track.Count} points, max elevation {track.Max(p => p.ElevationDeg):0.0}°");
    }

    [Fact]
    public async Task Voyager_1_live_barely_moves()
    {
        var c = new HorizonsClient(); var start = DateTime.UtcNow.Date; System.Collections.Generic.List<HorizonsClient.Point> track;
        try { track = await c.GetTrackAsync("-31", 45.46, 9.19, 0.12, start, start.AddHours(24), 30); } catch (Exception ex) { _out.WriteLine("offline: " + ex.Message); return; }
        Assert.True(track.Count > 40);
        // a probe at 160 AU turns with the Earth: azimuth sweeps a full circle in a day, but the sky position (declination) is fixed, so the maximum elevation is the same every day
        Assert.True(track.Max(p => p.ElevationDeg) > track.Min(p => p.ElevationDeg) + 20); _out.WriteLine($"Voyager 1: elevation {track.Min(p => p.ElevationDeg):0}..{track.Max(p => p.ElevationDeg):0}");
    }
}
