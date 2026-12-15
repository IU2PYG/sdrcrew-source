using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Sonde.Native;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>GTH radiosondes. The real recording (research_notes/samples/gth, git-ignored) is a public GTH6 capture posted on radiosonde_auto_rx issue 1068.</summary>
public class GthTests
{
    private readonly ITestOutputHelper _out; public GthTests(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void RealRecordingGivesATrack()
    {
        var dir = AppContext.BaseDirectory; string? path = null;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "gth", "gth6_96k.iq16"); if (File.Exists(p)) { path = p; break; } }
        if (path == null) return;
        var frames = new List<GthFrame>(); var rx = new GthReceiver(96000); rx.FrameReceived += frames.Add;
        var bytes = File.ReadAllBytes(path);
        const int n = 9600; var re = new float[n]; var im = new float[n];
        for (var at = 0; at + 4 * n <= bytes.Length; at += 4 * n)
        {
            for (var i = 0; i < n; i++) { re[i] = BitConverter.ToInt16(bytes, at + 4 * i) / 4096f; im[i] = BitConverter.ToInt16(bytes, at + 4 * i + 2) / 4096f; }
            rx.Process(re, im);
        }
        _out.WriteLine($"{frames.Count} frames");
        foreach (var f in frames.Take(3).Concat(frames.Skip(Math.Max(0, frames.Count - 3))))
            _out.WriteLine($"{f.Serial} #{f.Sequence} {f.Hour:00}:{f.Minute:00}:{f.Second:00.0} {f.Latitude:0.0000} {f.Longitude:0.0000} {f.AltitudeM:0} m vH {f.SpeedHorizontal:0.0} D {f.Heading:0} vV {f.SpeedVertical:0.0} T {f.TemperatureC} RH {f.HumidityPercent} P {f.PressureHpa}");
        Assert.True(frames.Count >= 65);                       // 70 when written, of about 180 sent; the signal gets weak after the first minute
        var first = frames.First(f => f.Sequence == 7098);     // the values the rs1729 decoder prints for this recording
        Assert.Equal(27.2790, first.Latitude, 4); Assert.Equal(117.4109, first.Longitude, 4); Assert.InRange(first.AltitudeM, 8715.4, 8715.8);
        Assert.Single(frames.Select(f => f.Serial).Distinct());
    }

    [Fact]
    public async System.Threading.Tasks.Task TheSondeEngineShowsItFromARecording()
    {
        var dir = AppContext.BaseDirectory; string? path = null;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "gth", "gth6_96k.iq16"); if (File.Exists(p)) { path = p; break; } }
        if (path == null) return;
        using var engine = new SDRCrew.Web.Services.Sonde.SondeEngine();
        var got = new System.Collections.Concurrent.ConcurrentQueue<SDRCrew.Web.Services.Sonde.SondeFrame>(); engine.FrameDecoded += got.Enqueue;
        await engine.StartFromFileAsync(path);
        for (var i = 0; i < 600 && engine.IsRunning; i++) await System.Threading.Tasks.Task.Delay(200);
        _out.WriteLine($"engine: {got.Count} frames, types {string.Join(",", got.Select(f => f.Type).Distinct())}");
        Assert.True(got.Count(f => f.Type == "GTH3" && f.Id == "GTH-25920200" && f.HasPosition) >= 60);
        Assert.All(got, f => Assert.Equal("GTH3", f.Type));
    }

    [Fact]
    public void AFrameWithABadCrcOrNoSerialIsRefused()
    {
        var p = new byte[99]; p[4] = 0x25; p[5] = 0x92; p[6] = 0x02;
        var crc = GthReceiver.Crc(p.AsSpan(0, 97)); p[97] = (byte)crc; p[98] = (byte)(crc >> 8);
        Assert.Equal("GTH-25920200", GthReceiver.Decode(p)!.Serial);
        p[20] ^= 1; Assert.Null(GthReceiver.Decode(p));
        Assert.Null(GthReceiver.Decode(new byte[99]));
    }

    [Fact]
    public void DateFollowsTheClockAcrossMidnight()
    {
        var f = new GthFrame { Hour = 23, Minute = 59, Second = 50 };
        Assert.Equal(new DateTime(2026, 3, 4, 23, 59, 50), f.TimeUtc(new DateTime(2026, 3, 5, 0, 0, 5)));
    }
}
