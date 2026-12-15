using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Sources;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>Talks to a real public SpyServer (receive only, a few seconds): skipped when none answers. SPYLIVE=host:port picks the server.</summary>
public class SpyServerLiveTests
{
    private readonly ITestOutputHelper _out; public SpyServerLiveTests(ITestOutputHelper o) { _out = o; }

    [Fact]
    public async Task Public_server_describes_itself_and_streams_iq()
    {
        var targets = (Environment.GetEnvironmentVariable("SPYLIVE") ?? "209.248.90.17:5555,213.197.36.254:5557,83.38.100.52:5555,81.172.197.99:5555,65.130.3.202:5555").Split(',');
        foreach (var t in targets)
        {
            var hp = t.Split(':'); using var c = new SpyServerClient(); long blocks = 0, samples = 0; double energy = 0;
            try { await c.ConnectAsync(hp[0], int.Parse(hp[1])); }
            catch (Exception ex) { _out.WriteLine($"{t}: {ex.Message}"); continue; }
            var info = c.Info!; _out.WriteLine($"{t}: {info.TypeName} serial {info.Serial:X} max {info.MaximumSampleRate} Hz stages {info.MinimumIQDecimation}..{info.DecimationStageCount} gain 0..{info.MaximumGainIndex} {info.MinimumFrequency}..{info.MaximumFrequency} Hz, control {c.Sync?.CanControl}");
            c.Iq += (f, n) => { blocks++; samples += n; for (var i = 0; i < 2 * n; i += 7) energy += f[i] * f[i]; };
            var stage = (int)Math.Min(info.DecimationStageCount, info.MinimumIQDecimation + 2);
            var freq = info.MinimumFrequency > 90_000_000 ? Math.Max(info.MinimumFrequency, 100_000_000) : 7_100_000;
            c.Start(1, stage, freq, -1);
            await Task.Delay(4000); c.Stop();
            var rate = info.RateOfStage(stage); _out.WriteLine($"   {blocks} blocks, {samples} samples in 4 s (rate {rate:0} Hz => expected about {rate * 4:0}), energy {energy:0.0}");
            Assert.True(blocks > 5); Assert.InRange(samples / 4.0 / rate, 0.5, 1.6);
            return;
        }
        _out.WriteLine("no public SpyServer answered (offline or all full)");
    }

    /// <summary>The whole chain: a module talks rtl_tcp to the local bridge, the bridge talks SpyServer to the public server, and the module gets 8-bit IQ at the rate it asked.</summary>
    [Fact]
    public async Task Bridge_gives_rtl_tcp_iq_at_the_requested_rate()
    {
        var targets = (Environment.GetEnvironmentVariable("SPYLIVE") ?? "83.38.100.52:5555,81.172.197.99:5555,65.130.3.202:5555,209.248.90.17:5555").Split(',');
        foreach (var t in targets)
        {
            var hp = t.Split(':'); SpyServerIqServer? bridge = null;
            try { bridge = await SpyServerIqServer.OpenAsync(hp[0], int.Parse(hp[1]), "test"); } catch (Exception ex) { _out.WriteLine($"{t}: {ex.Message}"); continue; }
            using (bridge)
            {
                _out.WriteLine($"{t}: {bridge.Description}");
                using var rtl = new System.Net.Sockets.TcpClient(); await rtl.ConnectAsync("127.0.0.1", bridge.Port); var st = rtl.GetStream();
                var head = new byte[12]; var got = 0; while (got < 12) got += await st.ReadAsync(head.AsMemory(got, 12 - got)); Assert.Equal("RTL0", System.Text.Encoding.ASCII.GetString(head, 0, 4));
                async Task Cmd(byte c, uint v) { var b = new byte[] { c, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }; await st.WriteAsync(b); }
                await Cmd(0x02, 96000); await Cmd(0x01, 7_100_000);
                var buf = new byte[1 << 16]; long total = 0; var sw = System.Diagnostics.Stopwatch.StartNew(); var hist = new long[256]; var counting = false; var t0 = DateTime.UtcNow;
                while (sw.Elapsed.TotalSeconds < 5)
                {
                    using var cts = new System.Threading.CancellationTokenSource(3000); int n;
                    try { n = await st.ReadAsync(buf, cts.Token); } catch (OperationCanceledException) { break; }
                    if (n == 0) break; if (sw.Elapsed.TotalSeconds > 1) { if (!counting) { counting = true; t0 = DateTime.UtcNow; } total += n; for (var i = 0; i < n; i++) hist[buf[i]]++; }
                }
                var secs = (DateTime.UtcNow - t0).TotalSeconds; var rate = total / 2 / secs;
                var mean = Enumerable.Range(0, 256).Sum(v => v * (double)hist[v]) / Math.Max(1, total); var distinct = hist.Count(h => h > 0);
                _out.WriteLine($"   {total} bytes in {secs:0.0} s = {rate:0} complex samples/s (asked 96000), mean {mean:0.0}, {distinct} distinct values");
                Assert.InRange(rate, 96000 * 0.8, 96000 * 1.25); Assert.InRange(mean, 100, 155); Assert.True(distinct > 20);
                return;
            }
        }
        _out.WriteLine("no public SpyServer answered");
    }
}
