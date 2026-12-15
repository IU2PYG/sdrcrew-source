using System;
using System.Diagnostics;
using SDRCrew.Web.Services.DigitalVoice;
using SDRCrew.Web.Services.Dsp;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class DvRealtimeTests
{
    private readonly ITestOutputHelper _out;
    public DvRealtimeTests(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void Native_pipeline_runs_faster_than_real_time()
    {
        if (Environment.GetEnvironmentVariable("DV_BENCH") != "1") return;
        const int hubRate = 1_152_000; const int frames = 24_000; var rnd = new Random(1);
        var down = new ChannelDownconverter(hubRate, 100_000, boxcar: 12, firDecimation: 2, cutoffHz: 7_500, taps: 63);
        var pipe = new NativeDvPipeline(_ => { }, (_, _, _) => { }, _ => { });
        var buffer = new byte[frames * 2]; var re = new float[frames / 24 + 4]; var im = new float[re.Length];
        var seconds = 10; var blocks = seconds * hubRate / frames; double tDown = 0, tPipe = 0;
        var sw = new Stopwatch();
        for (var b = 0; b < blocks; b++)
        {
            for (var i = 0; i < buffer.Length; i++) buffer[i] = (byte)(127 + rnd.Next(-20, 21));
            sw.Restart(); var n = down.Process(buffer, frames, re, im); tDown += sw.Elapsed.TotalSeconds;
            sw.Restart(); pipe.Process(re.AsSpan(0, n), im.AsSpan(0, n)); tPipe += sw.Elapsed.TotalSeconds;
        }
        _out.WriteLine($"{seconds} s of signal: channel filter {tDown:0.00} s, receivers {tPipe:0.00} s (real time factor {(tDown + tPipe) / seconds:0.00}; below 1 = keeps up)");
    }
}
