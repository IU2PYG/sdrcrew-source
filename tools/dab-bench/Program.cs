using SDRCrew.Web.Models.Dab;
using SDRCrew.Web.Services.Dab;
using SDRCrew.Web.Services;

// Live DAB lock benchmark on a real dongle (close SDRCrew first).
//   dab-bench <channel,channel,...> <gain: auto | manual dB x10 e.g. 496,380,280 | list> <trials> [ppm=76] [seconds=15]
// dab-bench scan   -> runs the real "Prima sintonizzazione" (DabChannelScanner) and lists what it found (it rewrites the saved station list and ppm: back them up first)
// For every channel x gain x trial: starts a probe engine like the scanner does and reports how long frame sync and the ensemble label
// took, and how many FIBs decoded; ends with a success table.
// BENCH_HELPER=<path of SDRCrew.exe>: own the dongle through the helper process (--rtl-hub), like the real app does (async USB reads), instead of in this process (sync reads)
if (Environment.GetEnvironmentVariable("BENCH_HELPER") is { Length: > 0 } helperExe)
    RtlTcpHub.HelperProcessFactory = index => new System.Diagnostics.ProcessStartInfo(helperExe, $"--rtl-hub {index}");
if (args.Length > 0 && args[0] == "selftest")
{
    // how long the four start-up self-tests of every DabEngine take (a scan starts about fifty engines)
    var sw = System.Diagnostics.Stopwatch.StartNew();
    for (var i = 0; i < 3; i++)
    {
        sw.Restart(); DabSelfTest.Run(); var a = sw.ElapsedMilliseconds;
        sw.Restart(); DabSelfTest.RunFftPhaseTest(); var b = sw.ElapsedMilliseconds;
        sw.Restart(); DabSelfTest.RunPhaseReferenceTest(); var c = sw.ElapsedMilliseconds;
        sw.Restart(); DabSelfTest.RunCoarseFrequencyTest(); var d = sw.ElapsedMilliseconds;
        Console.WriteLine($"viterbi/crc {a} ms, fft phase {b} ms, phase reference {c} ms, coarse frequency {d} ms");
    }
    return;
}
if (args.Length > 0 && args[0] == "pwr")
{
    // TEMP: mean power around each frequency (MHz list), raw rtl_tcp session
    var idx = int.Parse(args[1]);
    foreach (var f in args[2].Split(','))
    {
        var port = await RtlTcpHub.Instance.EnsureAsync(idx); using var cl = new System.Net.Sockets.TcpClient(); await cl.ConnectAsync(System.Net.IPAddress.Loopback, port);
        var st = cl.GetStream(); var hd = new byte[12]; var hg = 0; while (hg < 12) hg += await st.ReadAsync(hd, hg, 12 - hg);
        void Cmd(byte c, uint v) { var m = new byte[5]; m[0] = c; m[1] = (byte)(v >> 24); m[2] = (byte)(v >> 16); m[3] = (byte)(v >> 8); m[4] = (byte)v; st.Write(m, 0, 5); }
        Cmd(0x02, 2048000); Cmd(0x01, (uint)(double.Parse(f, System.Globalization.CultureInfo.InvariantCulture) * 1e6)); Cmd(0x03, 1); Cmd(0x04, 400);
        var buf = new byte[1 << 20]; var got = 0; var sw = System.Diagnostics.Stopwatch.StartNew();
        while (got < buf.Length && sw.Elapsed.TotalSeconds < 8) { var n = await st.ReadAsync(buf, got, buf.Length - got); if (n <= 0) break; got += n; }
        // skip first 256 KB (settling)
        double s = 0, dc = 0; int cnt = 0; for (var i = 262144; i + 1 < got; i += 2) { var a = buf[i] - 127.4; var q = buf[i + 1] - 127.4; s += a * a + q * q; cnt++; }
        Console.WriteLine($"{f} MHz: got {got} B, rms {(cnt > 0 ? Math.Sqrt(s / cnt) : 0):0.00}");
    }
    RtlTcpHub.Instance.ShutdownAll();
    return;
}
if (args.Length > 0 && args[0] == "scan")
{
    Console.SetOut(new StampWriter(Console.Out));   // timestamps on every line, to see where the time of a scan goes
    var scanner = new SDRCrew.Web.Services.Dab.DabChannelScanner(new DabSettingsStore());
    var done = new TaskCompletionSource<bool>();
    var t0 = DateTime.UtcNow;
    scanner.CalibrateFinished += (ok, ch, ens, ppmV) => done.TrySetResult(ok);
    scanner.CalibrateFailed += m => done.TrySetResult(false);
    scanner.DongleUnstable += () => done.TrySetResult(false);
    scanner.StartCalibrate(0);
    var okRun = await done.Task;
    Console.WriteLine();
    Console.WriteLine($"SCAN {(okRun ? "finished" : "FAILED")} in {(DateTime.UtcNow - t0).TotalSeconds:F0} s");
    foreach (var e in scanner.Catalog.GetAll().OrderBy(e => e.FrequencyHz))
        Console.WriteLine($"  {e.ChannelLabel,-4} {e.EnsembleLabel,-22} {e.Services.Count,3} stations  fibsOk {e.FibsOk}");
    RtlTcpHub.Instance.ShutdownAll();
    return;
}
if (args.Length > 0 && args[0] == "file")
{
    // dab-bench file <raw cu8 2.048 Msps file>   -> decodes the capture offline with the FIC path of the live engine and prints the result
    DabEngine.UseSoftwareAgc = true;
    using var engF = new DabEngine(new EventBroadcaster());
    using var ctsF = new CancellationTokenSource();
    Console.WriteLine(await engF.DecodeFileAsync(args[1], ctsF.Token));
    return;
}
if (args.Length > 0 && args[0] == "rechub")
{
    // dab-bench rechub <channel> <seconds> <file> [ppm=72] [auto|manual tenthsdB]  -> records the raw IQ the app's own hub delivers (same commands as DabEngine sends), for offline comparison
    var chR = args[1]; var secsR = int.Parse(args[2]); var fileR = args[3]; var ppmR = args.Length > 4 ? int.Parse(args[4]) : 72;
    var gainR = args.Length > 5 ? args[5] : "auto";
    var devR = int.TryParse(Environment.GetEnvironmentVariable("BENCH_DEVICE"), out var dvr) ? dvr : 0; var portR = await RtlTcpHub.Instance.EnsureAsync(devR);
    using var clR = new System.Net.Sockets.TcpClient(); await clR.ConnectAsync(System.Net.IPAddress.Loopback, portR);
    var stR = clR.GetStream(); var hdR = new byte[12]; var gotH = 0; while (gotH < 12) gotH += await stR.ReadAsync(hdR, gotH, 12 - gotH);
    void Cmd(byte c, uint v) { var b = new byte[5]; b[0] = c; b[1] = (byte)(v >> 24); b[2] = (byte)(v >> 16); b[3] = (byte)(v >> 8); b[4] = (byte)v; stR.Write(b, 0, 5); }
    Cmd(2, 2048000); Cmd(5, (uint)ppmR); Cmd(1, (uint)DabChannelTable.BandIII.First(c => c.Label == chR).FrequencyHz);
    if (gainR == "auto") Cmd(3, 0); else { Cmd(3, 1); Cmd(4, uint.Parse(gainR)); }
    Cmd(8, 0);
    var bufR = new byte[262144]; long needR = 2048000L * 2 * secsR, gotR = 0; var t0R = DateTime.UtcNow;
    using var fsR = File.Create(fileR);
    while (gotR < needR) { var n = await stR.ReadAsync(bufR, 0, bufR.Length); if (n <= 0) break; if ((DateTime.UtcNow - t0R).TotalSeconds < 1) continue; fsR.Write(bufR, 0, n); gotR += n; }
    Console.WriteLine($"scritti {gotR} byte");
    RtlTcpHub.Instance.ShutdownAll();
    return;
}
if (args.Length > 0 && args[0] == "level")
{
    // dab-bench level <freqHz> <gainTenths,gainTenths,...> [device=0]   -> what the hub's level meter (the one behind the S-meters) reads at each gain
    var fL = uint.Parse(args[1]); var devL = args.Length > 3 ? int.Parse(args[3]) : 0;
    var portL = await RtlTcpHub.Instance.EnsureAsync(devL);
    using var clL = new System.Net.Sockets.TcpClient(); await clL.ConnectAsync(System.Net.IPAddress.Loopback, portL);
    var stL = clL.GetStream(); var hdL = new byte[12]; var gh = 0; while (gh < 12) gh += await stL.ReadAsync(hdL, gh, 12 - gh);
    void CmdL(byte c, uint v) { var b = new byte[5]; b[0] = c; b[1] = (byte)(v >> 24); b[2] = (byte)(v >> 16); b[3] = (byte)(v >> 8); b[4] = (byte)v; stL.Write(b, 0, 5); }
    var sinkL = new byte[262144]; var drain = Task.Run(async () => { try { while (true) { if (await stL.ReadAsync(sinkL, 0, sinkL.Length) <= 0) break; } } catch { } });
    CmdL(2, 2048000); CmdL(5, 72); CmdL(1, fL); CmdL(8, 0); CmdL(3, 1);
    foreach (var g in args[2].Split(','))
    {
        CmdL(4, uint.Parse(g)); await Task.Delay(3500);
        var rd = RtlTcpHub.Instance.GetReading(devL);
        Console.WriteLine(rd == null ? $"gain {int.Parse(g) / 10.0:F1}: nessuna lettura" : $"gain {int.Parse(g) / 10.0,5:F1} dB: canale {rd.ChannelDbfs,6:F1} dBFS, totale {rd.TotalDbfs,6:F1} dBFS");
    }
    RtlTcpHub.Instance.ShutdownAll();
    return;
}
if (args.Length > 0 && args[0] == "dump")
{
    // dab-bench dump <channel> <secondsPerService> <outDir> [maxServices=4] [ppm=1]
    // Records the LATM/LOAS AAC stream of the DAB+ services of one ensemble into <outDir>\<channel>_<sid>.loas (ground truth for the native AAC decoder).
    var chn = args[1]; var secs = int.Parse(args[2]); var outDir = args[3]; var maxSvc = args.Length > 4 ? int.Parse(args[4]) : 4; var ppmD = args.Length > 5 ? int.Parse(args[5]) : 1;
    Directory.CreateDirectory(outDir);
    var devD = int.TryParse(Environment.GetEnvironmentVariable("BENCH_DEVICE"), out var dv) ? dv : 0;
    await RtlTcpHub.Instance.EnsureAsync(devD);
    var freqD = DabChannelTable.BandIII.First(c => c.Label == chn).FrequencyHz;
    DabEngine.UseSoftwareAgc = true;
    using var eng = new DabEngine(new EventBroadcaster());
    await eng.StartAsync(devD, freqD, chn, ppmD, gainAuto: true, gainTenthsDb: 496);
    var t0 = DateTime.UtcNow;
    while ((DateTime.UtcNow - t0).TotalSeconds < 40 && (string.IsNullOrEmpty(eng.Ensemble.Label) || eng.KnownServiceCount < 5)) await Task.Delay(200);
    Console.WriteLine($"ensemble '{eng.Ensemble.Label}', {eng.KnownServiceCount} services, sync {eng.SyncLocked}");
    var sids = eng.DabPlusServiceIds().Take(maxSvc).ToList();
    foreach (var sid in sids)
    {
        var path = Path.Combine(outDir, $"{chn}_{sid}.loas"); using var fs = File.Create(path); long bytes = 0; int frames = 0;
        void Sink(byte[] f) { lock (fs) { fs.Write(f, 0, f.Length); bytes += f.Length; frames++; } }
        eng.AudioListener.LatmFrame += Sink;
        eng.SelectListenService(sid);
        await Task.Delay(secs * 1000);
        eng.AudioListener.LatmFrame -= Sink; eng.StopListening();
        Console.WriteLine($"{sid}: {frames} frames, {bytes} bytes -> {path}");
    }
    eng.Stop(); RtlTcpHub.Instance.ShutdownAll();
    return;
}
if (args.Length > 0 && args[0] == "listen")
{
    // dab-bench listen <channel> <seconds> [sid|first] [ppm=1] [wav out path]
    // Plays nothing: listens to one DAB+ service like the app does and reports what the listener would hear - gaps between the audio chunks
    // (the real audio path has a 5 s jitter buffer, so only gaps longer than that matter), decode errors, and the frames-per-second actually delivered.
    var chn = args[1]; var secs = int.Parse(args[2]); var want = args.Length > 3 ? args[3] : "first"; var ppmL = args.Length > 4 ? int.Parse(args[4]) : 1;
    var wavPath = args.Length > 5 ? args[5] : null;
    var devL = int.TryParse(Environment.GetEnvironmentVariable("BENCH_DEVICE"), out var dvl) ? dvl : 0;
    // BENCH_FILE=<cu8 capture>: replay a recording through the same live path instead of a dongle (the source list is removed again at the end)
    var replay = Environment.GetEnvironmentVariable("BENCH_FILE");
    if (!string.IsNullOrEmpty(replay))
    {
        var st = new SDRCrew.Web.Services.Sources.ExtraSourcesSettings();
        st.Sources.Add(new SDRCrew.Web.Services.Sources.ExtraSource { Kind = SDRCrew.Web.Services.Sources.ExtraKind.IqFile, Name = "replay", Path = replay, Format = "cu8", SampleRate = 2_048_000, CenterMHz = DabChannelTable.BandIII.First(c => c.Label == args[1]).FrequencyHz / 1e6, Loop = true });
        SDRCrew.Web.Services.Sources.ExtraSources.Save(st);
        devL = SDRCrew.Web.Services.Sources.ExtraSources.FileBase;
    }
    await RtlTcpHub.Instance.EnsureAsync(devL);
    var freqL = DabChannelTable.BandIII.First(c => c.Label == chn).FrequencyHz;
    DabEngine.UseSoftwareAgc = true;
    using var eng = new DabEngine(new EventBroadcaster());
    await eng.StartAsync(devL, freqL, chn, ppmL, gainAuto: true, gainTenthsDb: 496);
    var t0 = DateTime.UtcNow;
    while ((DateTime.UtcNow - t0).TotalSeconds < 40 && (string.IsNullOrEmpty(eng.Ensemble.Label) || eng.KnownServiceCount < 5)) await Task.Delay(200);
    Console.WriteLine($"ensemble '{eng.Ensemble.Label}', {eng.KnownServiceCount} services, sync {eng.SyncLocked}");
    Console.WriteLine($"services: {eng.DabPlusServiceIds().Count} DAB+, {eng.ClassicServiceIds().Count} classic");
    var sidL = want.StartsWith("c#") ? eng.ClassicServiceIds().ElementAt(int.Parse(want[2..])) : want == "first" ? eng.DabPlusServiceIds().First() : want.StartsWith("#") ? eng.DabPlusServiceIds().ElementAt(int.Parse(want[1..])) : Convert.ToUInt32(want, 16);
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var arrivals = new List<(double t, int bytes)>();
    using var wav = wavPath != null ? File.Create(wavPath) : null;
    if (Environment.GetEnvironmentVariable("BENCH_NOLISTEN") != "1") eng.SelectListenService(sidL);
    var sub = eng.AudioListener.Subscribe();
    var pump = Task.Run(async () => { await foreach (var chunk in sub.Reader.ReadAllAsync()) { lock (arrivals) arrivals.Add((clock.Elapsed.TotalSeconds, chunk.Length)); wav?.Write(chunk, 0, chunk.Length); } });
    var lastReport = 0;
    while (clock.Elapsed.TotalSeconds < secs)
    {
        await Task.Delay(1000);
        if ((int)clock.Elapsed.TotalSeconds / 10 > lastReport) { lastReport = (int)clock.Elapsed.TotalSeconds / 10; var (fr, er) = eng.AudioListener.Counters; Console.WriteLine($"[{clock.Elapsed.TotalSeconds:F0}s] aac frames {fr}, errors {er}, fibsOk {eng.FibsOk}, sync {eng.SyncLocked}"); }
    }
    var mscStats = eng.MscStats;
    eng.StopListening(); eng.Stop(); RtlTcpHub.Instance.ShutdownAll();
    lock (arrivals)
    {
        var totalBytes = arrivals.Sum(a => (long)a.bytes); var audioSec = totalBytes / (48000.0 * 4);
        Console.WriteLine($"chunks {arrivals.Count}, audio {audioSec:F1} s delivered in {clock.Elapsed.TotalSeconds:F1} s (ratio {audioSec / clock.Elapsed.TotalSeconds:F3}; 1.000 = continuous)");
        // supply curve: cumulative audio delivered minus elapsed time; the minimum shows how deep a buffer would be needed
        double cum = 0, worst = 0, best = double.MinValue; var first = arrivals.Count > 0 ? arrivals[0].t : 0;
        var gaps = new List<(double at, double gap)>();
        for (var i = 0; i < arrivals.Count; i++)
        {
            cum += arrivals[i].bytes / (48000.0 * 4);
            var lead = cum - (arrivals[i].t - first); worst = Math.Min(worst, lead); best = Math.Max(best, lead);
            if (i > 0 && arrivals[i].t - arrivals[i - 1].t > 0.25) gaps.Add((arrivals[i - 1].t, arrivals[i].t - arrivals[i - 1].t));
        }
        Console.WriteLine($"buffer lead min {worst:F2} s, max {best:F2} s; gaps > 250 ms between chunks: {gaps.Count}");
        foreach (var g in gaps.Take(25)) Console.WriteLine($"   at {g.at:F1}s gap {g.gap:F2}s");
    }
    if (mscStats is { } ms) Console.WriteLine($"MSC: cifs {ms.cifs}, superframes ok {ms.ok}, failed {ms.failed}  trace {ms.trace}");
    var (frF, erF) = eng.AudioListener.Counters; Console.WriteLine($"aac frames {frF}, errors {erF}");
    return;
}
var channels = (args.Length > 0 ? args[0] : "5D,6A,6D,7D,9A,12A,12C").Split(',');
var gains = (args.Length > 1 ? args[1] : "496").Split(',');
var trials = args.Length > 2 ? int.Parse(args[2]) : 3;
var ppm = args.Length > 3 ? int.Parse(args[3]) : 76;
var seconds = args.Length > 4 ? int.Parse(args[4]) : 15;
var prefilter = Environment.GetEnvironmentVariable("BENCH_PREFILTER") == "1";
var tuneOffsetHz = int.TryParse(Environment.GetEnvironmentVariable("BENCH_OFFSET_HZ"), out var offHz) ? offHz : 0;   // tune this far from the channel centre (the engine corrects it digitally)

var devM = int.TryParse(Environment.GetEnvironmentVariable("BENCH_DEVICE"), out var dvm) ? dvm : 0;
await RtlTcpHub.Instance.EnsureAsync(devM);
var table = new List<string>();
foreach (var ch in channels)
{
    var freq = DabChannelTable.BandIII.First(c => c.Label == ch).FrequencyHz;
    var okBy = gains.ToDictionary(g => g, _ => 0);
    var syncBy = gains.ToDictionary(g => g, _ => 0);
    var timesBy = gains.ToDictionary(g => g, _ => new List<double>());
    for (var t = 0; t < trials; t++)       // interleaved: every gain setting sees the same moment of the signal
    foreach (var g in gains)
    {
        var auto = g is "auto" or "tuner";
        DabEngine.UseSoftwareAgc = g != "tuner";
        var tenths = auto ? 496 : int.Parse(g);
        DabEngine.TuneOffsetSign = int.TryParse(Environment.GetEnvironmentVariable("BENCH_SIGN"), out var sg) ? sg : 1;
        using var engine = new DabEngine(new EventBroadcaster()) { CheckForNullSymbolFirst = prefilter, TuneOffsetHz = tuneOffsetHz };
        double? sync = null, resolve = null; string? label = null;
        await engine.StartAsync(devM, freq, ch, ppm, gainAuto: auto, gainTenthsDb: tenths);
        var start = DateTime.UtcNow;
        while ((DateTime.UtcNow - start).TotalSeconds < seconds)
        {
            await Task.Delay(100);
            var el = (DateTime.UtcNow - start).TotalSeconds;
            if (sync == null && engine.SyncLocked) sync = el;
            if (resolve == null && !string.IsNullOrEmpty(engine.Ensemble.Label)) { resolve = el; label = engine.Ensemble.Label; break; }
        }
        var depth = engine.NullSymbolDepthDb; var fibs = engine.FibsOk; var lvl = engine.InputLevelDb; var gdb = engine.CurrentGainDb; var clip = engine.InputClippedRatio;
        engine.Stop();
        await Task.Delay(400);
        if (resolve != null) { okBy[g]++; timesBy[g].Add(resolve.Value); }
        if (sync != null) syncBy[g]++;
        Console.WriteLine($"{ch} gain {g,5} trial {t + 1}: sync {(sync?.ToString("F1") ?? "-"),5}  ensemble {(resolve?.ToString("F1") ?? "-"),5}  fibsOk {fibs,4}  level {lvl,6:F1} dB  clip {clip * 100,5:F2}%  gain {gdb,5:F1} dB  null {(depth?.ToString("F1") ?? "-")}  {label}");
    }
    foreach (var g in gains)
        table.Add($"{ch,-4} gain {g,-5} resolved {okBy[g]}/{trials}  median ensemble {(timesBy[g].Count > 0 ? timesBy[g].OrderBy(x => x).ElementAt(timesBy[g].Count / 2).ToString("F1") + " s" : "-")}  synced {syncBy[g]}/{trials}");
}
Console.WriteLine();
foreach (var l in table) Console.WriteLine(l);
RtlTcpHub.Instance.ShutdownAll();


sealed class StampWriter : TextWriter
{
    private readonly TextWriter _inner; private bool _atStart = true; private readonly DateTime _t0 = DateTime.Now;
    public StampWriter(TextWriter inner) => _inner = inner;
    public override System.Text.Encoding Encoding => _inner.Encoding;
    public override void Write(char c)
    {
        if (_atStart && c != (char)13 && c != (char)10) { _inner.Write($"[{(DateTime.Now - _t0).TotalSeconds,5:F0}s] "); _atStart = false; }
        _inner.Write(c);
        if (c == (char)10) _atStart = true;
    }
}
