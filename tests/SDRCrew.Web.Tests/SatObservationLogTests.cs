using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class SatObservationLogTests
{
    private static SatObservation Sample() => new(new DateTime(2026, 11, 28, 7, 5, 9, DateTimeKind.Utc), new DateTime(2026, 11, 28, 7, 17, 40, DateTimeKind.Utc), "METEOR-M2 4", 59051, 137.9, "LRPT", 63.4, 0, "JN45ol", "ottimo");

    [Fact]
    public void Log_round_trips_and_skips_damaged_lines()
    {
        var p = Path.Combine(Path.GetTempPath(), "obs_" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            SatObservationLog.Append(p, Sample()); File.AppendAllText(p, "{broken\n"); SatObservationLog.Append(p, Sample() with { Satellite = "NOAA 19" });
            var l = SatObservationLog.Read(p); Assert.Equal(2, l.Count); Assert.Equal("NOAA 19", l[1].Satellite); Assert.Equal(Sample(), l[0]);
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public void Adif_has_counted_fields_in_bytes()
    {
        var a = SatObservationLog.ToAdif(new[] { Sample() with { Comment = "più nuvole" } });
        Assert.Contains("<ADIF_VER:5>3.1.4", a); Assert.Contains("<SAT_NAME:11>METEOR-M2 4", a); Assert.Contains("<PROP_MODE:3>SAT", a);
        Assert.Contains("<QSO_DATE:8>20261128", a); Assert.Contains("<TIME_ON:6>070509", a); Assert.Contains("<TIME_OFF:6>071740", a);
        Assert.Contains("<FREQ_RX:5>137.9", a); Assert.Contains("<MY_GRIDSQUARE:6>JN45OL", a); Assert.EndsWith("<EOR>\n", a);
        var c = "NORAD 59051, max elevation 63 deg, 0 frames. più nuvole"; Assert.Contains($"<COMMENT:{System.Text.Encoding.UTF8.GetByteCount(c)}>{c}", a);
        Assert.Equal("2m", SatObservationLog.Band(145.8)); Assert.Equal("70cm", SatObservationLog.Band(435.2)); Assert.Equal("", SatObservationLog.Band(137.9));
    }

    [Fact]
    public void Broadcast_sends_the_observation_as_json()
    {
        using var rx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); var port = ((IPEndPoint)rx.Client.LocalEndPoint!).Port; rx.Client.ReceiveTimeout = 3000;
        SatObservationLog.Broadcast(Sample(), "127.0.0.1", port);
        var ep = new IPEndPoint(IPAddress.Any, 0); var got = JsonSerializer.Deserialize<SatObservation>(rx.Receive(ref ep));
        Assert.Equal(Sample(), got);
    }

    [Fact]
    public void Locator_and_recordings_become_observations()
    {
        Assert.Equal("JN45OK", SatObservationLog.Locator(45.42, 9.21)); Assert.Equal("JJ00AA", SatObservationLog.Locator(0.01, 0.01));
        var d = Path.Combine(Path.GetTempPath(), "rec_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d);
        try
        {
            File.WriteAllBytes(Path.Combine(d, "pass.cu8"), new byte[2 * 1_000_000 * 60]);
            var r = new SatRecording { Name = "NOAA 19  28/11 07:05", Folder = d, TimeUtc = new DateTime(2026, 11, 28, 7, 5, 0, DateTimeKind.Utc), Pipeline = "noaa_apt", SampleRate = 1_000_000, FrequencyMHz = 137.1, HasRaw = true, Norad = 33591, MaxElevationDeg = 62.4 };
            var o = Assert.Single(SatObservationLog.FromRecordings(new[] { r }, "JN45QK"));
            Assert.Equal("NOAA 19", o.Satellite); Assert.Equal(r.TimeUtc.AddSeconds(60), o.EndUtc); Assert.Equal("JN45QK", o.Grid); Assert.Equal(33591, o.Norad); Assert.Equal(62.4, o.MaxElevationDeg);
        }
        finally { Directory.Delete(d, true); }
    }
}
