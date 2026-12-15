// Stress test of the RTL-SDR hub and of the TETRA carrier scan with a real dongle (ROADMAP_MP_1_ESTERNI.md, segnalazione «la chiavetta si blocca»).
//   dotnet run -c Release --project tools/DongleStress -- stress [lowHz] [highHz] [rounds]   repeats the scan and checks the hub after each one
//   dotnet run -c Release --project tools/DongleStress -- loss   [delayMs]                    shuts the hub down during the scan (simulated loss): the scan must reopen the dongle and finish
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Tetra;

var mode = args.Length > 0 ? args[0] : "stress";

async Task<string> HubAlive()
{
    try
    {
        var port = await RtlTcpHub.Instance.EnsureAsync(0);
        using var c = new TcpClient(); using var cts = new CancellationTokenSource(5000);
        await c.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        var s = c.GetStream(); var buf = new byte[4096]; int got = 0;
        while (got < 4096 + 12 && !cts.IsCancellationRequested) { var n = await s.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, 4096 + 12 - got)), cts.Token); if (n == 0) break; got += n; }
        return got >= 4096 ? "alive (got data)" : $"STALLED (got {got} bytes)";
    }
    catch (Exception e) { return "STALLED/ERR: " + e.GetType().Name + " " + e.Message; }
}

var fails = 0;
if (mode == "loss")
{
    var delay = args.Length > 1 ? int.Parse(args[1]) : 2500;
    var sw = Stopwatch.StartNew(); var msgs = new List<string>();
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
    await RtlTcpHub.Instance.EnsureAsync(0);
    var killer = Task.Run(async () => { await Task.Delay(delay); Console.WriteLine($"[{sw.Elapsed.TotalSeconds:0.0}s] >>> hub shut down (simulated loss)"); RtlTcpHub.Instance.Shutdown(0); });
    try
    {
        var list = await TetraScanner.ScanAsync(0, 95_000_000, 100_000_000, 400, m => { msgs.Add(m); if (m.Contains("riapro") || m.Contains("fermo") || m.Contains("reopening")) Console.WriteLine($"[{sw.Elapsed.TotalSeconds:0.0}s] {m}"); }, cts.Token);
        Console.WriteLine($"scan finished in {sw.Elapsed.TotalSeconds:0.0}s, {list.Count} confirmed, {msgs.Count} progress lines");
        if (!msgs.Any(m => m.Contains("riapro") || m.Contains("fermo") || m.Contains("reopening"))) { Console.WriteLine("NOTE: the loss was not seen by the scan (it may have ended before)"); }
    }
    catch (Exception e) { Console.WriteLine($"scan FAILED after {sw.Elapsed.TotalSeconds:0.0}s: {e.GetType().Name}: {e.Message}"); fails++; }
    await killer;
}
else
{
    long low = args.Length > 1 ? long.Parse(args[1]) : 95_000_000, high = args.Length > 2 ? long.Parse(args[2]) : 100_000_000;
    int rounds = args.Length > 3 ? int.Parse(args[3]) : 5;
    Console.WriteLine("hub before: " + await HubAlive());
    for (var r = 1; r <= rounds; r++)
    {
        var sw = Stopwatch.StartNew(); var lines = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        try
        {
            var list = await TetraScanner.ScanAsync(0, low, high, 400, m => { lines++; if (m.Contains("riapro") || m.Contains("reopening")) Console.WriteLine("   " + m); }, cts.Token);
            Console.WriteLine($"round {r}: scan done in {sw.Elapsed.TotalSeconds:0.0}s, {list.Count} confirmed, {lines} progress lines");
        }
        catch (OperationCanceledException) { Console.WriteLine($"round {r}: SCAN TIMED OUT after {sw.Elapsed.TotalSeconds:0}s (hang)"); fails++; }
        catch (Exception e) { Console.WriteLine($"round {r}: ERROR {e.GetType().Name}: {e.Message}"); fails++; }
        var alive = HubAlive(); var done = await Task.WhenAny(alive, Task.Delay(15000));
        var state = done == alive ? await alive : "NO ANSWER in 15 s (server not accepting clients)";
        Console.WriteLine($"round {r}: hub after: " + state);
        if (!state.StartsWith("alive")) fails++;
    }
}
Console.WriteLine(fails == 0 ? "ALL OK" : fails + " FAILED");
RtlTcpHub.Instance.ShutdownAll();
return fails == 0 ? 0 : 1;
