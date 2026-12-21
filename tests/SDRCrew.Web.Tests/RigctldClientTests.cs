using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class RigctldClientTests
{
    /// <summary>A tiny stand-in for rigctld: records the commands and answers RPRT 0 (or the frequency for "f").</summary>
    private static (TcpListener L, List<string> Got, Task Run) Fake()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var got = new List<string>();
        var run = Task.Run(async () =>
        {
            using var c = await l.AcceptTcpClientAsync(); using var s = c.GetStream(); using var r = new StreamReader(s); using var w = new StreamWriter(s) { NewLine = "\n", AutoFlush = true };
            string? line; while ((line = await r.ReadLineAsync()) != null) { lock (got) got.Add(line); await w.WriteLineAsync(line == "f" ? "145800000" : "RPRT 0"); }
        });
        return (l, got, run);
    }

    [Fact]
    public async Task Commands_are_sent_in_rigctld_syntax()
    {
        var (l, got, _) = Fake(); using var rig = new RigctldClient();
        Assert.True(await rig.ConnectAsync("127.0.0.1", ((IPEndPoint)l.LocalEndpoint).Port));
        Assert.True(await rig.SetFrequencyAsync(145_800_123.4)); Assert.True(await rig.SetSplitTxFrequencyAsync(435_200_000)); Assert.True(await rig.SetModeAsync("USB", 2400));
        Assert.Equal(145_800_000, await rig.GetFrequencyAsync());
        lock (got) Assert.Equal(new[] { "F 145800123", "I 435200000", "M USB 2400", "f" }, got.ToArray());
        l.Stop();
    }

    [Fact]
    public async Task Tracker_moves_receive_up_and_transmit_down_and_skips_small_changes()
    {
        var (l, got, _) = Fake(); using var rig = new RigctldClient(); await rig.ConnectAsync("127.0.0.1", ((IPEndPoint)l.LocalEndpoint).Port);
        var t = new RadioDopplerTracker { StepHz = 25 }; double d = 3000;       // 3 kHz at 145.8 MHz, scaled with the frequency
        Func<double, double> shift = mhz => d * mhz / 145.8;
        Assert.True(await t.UpdateAsync(rig, 145.8, 435.2, shift));
        d = 3010; Assert.True(await t.UpdateAsync(rig, 145.8, 435.2, shift));    // below the step on the downlink, but the uplink is 3 times larger: moves
        d = 3011; Assert.True(await t.UpdateAsync(rig, 145.8, 435.2, shift));    // nothing moves enough
        string Tx(double dd) => "I " + Math.Round(435.2e6 - dd * 435.2 / 145.8).ToString("0");
        lock (got) Assert.Equal(new[] { "F 145803000", Tx(3000), Tx(3010) }, got.ToArray());
        Assert.Equal(3, t.Updates);
        l.Stop();
    }

    [Fact]
    public async Task A_second_radio_carries_the_uplink_and_the_offset_moves_it_with_the_downlink()
    {
        var (l1, got1, _) = Fake(); var (l2, got2, _) = Fake();
        using var rx = new RigctldClient(); using var tx = new RigctldClient();
        await rx.ConnectAsync("127.0.0.1", ((IPEndPoint)l1.LocalEndpoint).Port); await tx.ConnectAsync("127.0.0.1", ((IPEndPoint)l2.LocalEndpoint).Port);
        var t = new RadioDopplerTracker { TxRig = tx, Invert = true, OffsetKHz = 5 };       // inverting transponder, 5 kHz up in the passband
        Assert.True(await t.UpdateAsync(rx, 145.9, 435.3, _ => 0));
        Assert.True(await tx.SetCtcssToneAsync(67.0));
        lock (got1) Assert.Equal(new[] { "F 145905000" }, got1.ToArray());                    // no split command on the receive radio
        lock (got2) Assert.Equal(new[] { "F 435295000", "C 670" }, got2.ToArray());           // uplink goes the other way, tone in tenths of Hz
        l1.Stop(); l2.Stop();
    }
}
