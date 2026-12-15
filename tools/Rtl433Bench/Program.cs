// Bench of the native rtl_433 port: runs every rtl_433_tests recording (.cu8 + expected .json) through the native decoders and counts how many expected messages are found.
//   dotnet run -c Release --project tools/Rtl433Bench -- <tests dir> [filter=<substring of path>] [v]
using System.Text.Json;
using System.Text.RegularExpressions;
using SDRCrew.Web.Services.Rtl433Native;

if (args[0] == "live")
{
    // live smoke test: 433.92 MHz from the dongle hub for N seconds
    var secs = int.Parse(args.FirstOrDefault(a => a.StartsWith("secs="))?[5..] ?? "20"); var freq = long.Parse(args.FirstOrDefault(a => a.StartsWith("hz="))?[3..] ?? "433920000");
    var port = await SDRCrew.Web.Services.RtlTcpHub.Instance.EnsureAsync(0);
    using var client = new System.Net.Sockets.TcpClient(); await client.ConnectAsync(System.Net.IPAddress.Loopback, port); var stream = client.GetStream();
    var hdr = new byte[12]; var got = 0; while (got < 12) got += await stream.ReadAsync(hdr.AsMemory(got));
    async Task Cmd(byte c, long v) { var b = new byte[] { c, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }; await stream.WriteAsync(b); }
    var rate = int.Parse(args.FirstOrDefault(a => a.StartsWith("rate="))?[5..] ?? "250000"); await Cmd(2, rate); await Cmd(3, 0); await Cmd(1, freq);
    var dec = new Rtl433Stream(rate, args.Contains("all")); var buf = new byte[65536]; var t0 = DateTime.UtcNow; var cpu0 = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime; long bytes = 0; var n = 0;
    while ((DateTime.UtcNow - t0).TotalSeconds < secs)
    {
        var r = 0; while (r < buf.Length) r += await stream.ReadAsync(buf.AsMemory(r)); bytes += buf.Length;
        foreach (var m in dec.Feed(buf)) { n++; Console.WriteLine(string.Join(", ", m.Select(kv => kv.Key + "=" + Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture)))); }
    }
    var cpu = (System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalSeconds;
    Console.WriteLine($"live: {bytes / 2 / (double)rate:0.0} s of I/Q, {n} messages, cpu {cpu:0.0} s ({cpu / (DateTime.UtcNow - t0).TotalSeconds * 100:0}% of one core)");
    SDRCrew.Web.Services.RtlTcpHub.Instance.ShutdownAll();
    return;
}
Rtl433Native.SetVivintSeeds("0019-0507610=05c9,0019-0507743=dda9");   // the seeds rtl_433_tests uses for these recordings (-R 342:...)
var root = args[0]; var enableAll = args.Contains("all"); var filter = args.FirstOrDefault(a => a.StartsWith("filter="))?[7..]; var verbose = args.Contains("v");
var skip = new HashSet<string> { "time", "mic", "rssi", "snr", "noise", "freq", "freq1", "freq2", "protocol", "raw_msg", "payload", "data", "codes", "len", "id_hex" };
var traceName = args.FirstOrDefault(a => a.StartsWith("trace="))?[6..];
if (traceName != null) Slicers.Trace = (d, bb) => { if (!d.Name.Contains(traceName, StringComparison.OrdinalIgnoreCase)) return; Console.WriteLine($"  [{d.Name}] rows={bb.NumRows}"); for (var r = 0; r < Math.Min(bb.NumRows, 12); r++) Console.WriteLine($"    {bb.BitsPerRow[r],3}: " + Convert.ToHexString(bb.Bb[r], 0, (bb.BitsPerRow[r] + 7) / 8)); };
var perModel = new SortedDictionary<string, (int exp, int found)>(); var produced = new HashSet<string>(); var perFile = new List<(string f, int exp, int found, int ours)>();
var extra = new SortedDictionary<string, int>();
foreach (var cu8 in Directory.EnumerateFiles(root, "*.cu8", SearchOption.AllDirectories))
{
    if (filter != null && !cu8.Replace((char)92, '/').Contains(filter)) continue;
    var js = Path.ChangeExtension(cu8, ".json"); if (!File.Exists(js)) continue;
    var m = Regex.Match(Path.GetFileName(cu8), @"_(\d+(?:\.\d+)?)k"); var rate = m.Success ? (int)Math.Round(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * 1000) : 250000;
    var expected = new List<Dictionary<string, JsonElement>>();
    foreach (var line in File.ReadLines(js)) { if (string.IsNullOrWhiteSpace(line)) continue; try { expected.Add(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(line)!); } catch { } }
    if (args.Contains("progress")) Console.WriteLine("FILE " + Path.GetRelativePath(root, cu8));
    List<Rtl433Message> ours; var fileClock = System.Diagnostics.Stopwatch.StartNew();
    try { var all8 = File.ReadAllBytes(cu8); var chunk = args.FirstOrDefault(a => a.StartsWith("chunk=")); if (chunk == null) ours = Rtl433Native.Decode(all8, rate, enableAll ? Rtl433Devices.All.Select(d => { d.Disabled = false; return d; }).ToList() : null, Regex.Match(Path.GetFileName(cu8), @"_(\d+(?:\.\d+)?)M_") is { Success: true } cm ? double.Parse(cm.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * 1e6 : 868e6); else { var st = new Rtl433Stream(rate); ours = new List<Rtl433Message>(); var cs = int.Parse(chunk[6..]) * 2; for (var o8 = 0; o8 < all8.Length; o8 += cs) ours.AddRange(st.Feed(all8.AsSpan(o8, Math.Min(cs, all8.Length - o8)))); ours.AddRange(st.Flush()); } } catch (Exception ex) { Console.WriteLine("EXC " + cu8 + ": " + ex.Message); continue; }
    if (args.Contains("pulses") && filter != null)
    {
        var det0 = new PulseDetector(rate); var pk = new List<PulseData>(); det0.Feed(File.ReadAllBytes(cu8), pk); det0.Flush(pk);
        foreach (var q in pk) { Console.WriteLine($"package fsk={q.Fsk} spec={q.Speculative} n={q.Num}"); if (q.Num > 0) Console.WriteLine("  " + string.Join(" ", Enumerable.Range(0, Math.Min(q.Num, 100)).Select(i => $"{q.Pulse[i] * 1e6 / rate:0}/{q.Gap[i] * 1e6 / rate:0}"))); }
    }
    if (fileClock.Elapsed.TotalSeconds > 2) Console.WriteLine($"SLOW {fileClock.Elapsed.TotalSeconds:0.0}s {Path.GetRelativePath(root, cu8)}");
    foreach (var o in ours) produced.Add(o.Model);
    if (args.Contains("dump") && filter != null) { Console.WriteLine(cu8); foreach (var o in ours) Console.WriteLine("  ours: " + string.Join(", ", o.Select(kv => kv.Key + "=" + Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture)))); foreach (var e in expected) Console.WriteLine("  exp:  " + string.Join(", ", e.Select(kv => kv.Key + "=" + kv.Value))); }
    var used = new bool[ours.Count]; var found = 0; var expInScope = 0;
    foreach (var e in expected)
    {
        var model = e.TryGetValue("model", out var mm) ? mm.GetString() ?? "" : "";
        var hit = false;
        for (var i = 0; i < ours.Count && !hit; i++)
        {
            if (used[i] || ours[i].Model != model) continue;
            var ok = true;
            foreach (var kv in e)
            {
                if (skip.Contains(kv.Key)) continue; var v = ours[i].Get(kv.Key); if (v == null) { ok = false; break; } if (v is bool bv) v = bv ? 1 : 0;
                if (kv.Value.ValueKind == JsonValueKind.Number) { var a = kv.Value.GetDouble(); if (v is string hs0 && int.TryParse(hs0, System.Globalization.NumberStyles.HexNumber, null, out var hv0) && Math.Abs(hv0 - a) < 0.5) continue; if (!double.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var b)) { if (v is string hs && int.TryParse(hs, System.Globalization.NumberStyles.HexNumber, null, out var hv)) b = hv; else { ok = false; break; } } if (Math.Abs(a - b) > Math.Max(0.06, Math.Abs(a) * 0.002)) { ok = false; break; } }
                else if (kv.Value.ValueKind == JsonValueKind.String) { if (!string.Equals(kv.Value.GetString(), Convert.ToString(v), StringComparison.OrdinalIgnoreCase)) { ok = false; break; } }
            }
            if (ok) { used[i] = true; hit = true; }
        }
        perModel[model] = (perModel.GetValueOrDefault(model).exp + 1, perModel.GetValueOrDefault(model).found + (hit ? 1 : 0));
        if (hit) found++;
    }
    for (var i = 0; i < ours.Count; i++) if (!used[i]) extra[ours[i].Model] = extra.GetValueOrDefault(ours[i].Model) + 1;
    perFile.Add((cu8, expected.Count, found, ours.Count));
    if (verbose && (found < expected.Count || ours.Count > expected.Count)) Console.WriteLine($"  {Path.GetRelativePath(root, cu8)}: expected {expected.Count} found {found} ours {ours.Count}");
}
Console.WriteLine($"files {perFile.Count}, our models: {string.Join(", ", produced)}");
foreach (var kv in perModel) if (produced.Contains(kv.Key) || filter != null) Console.WriteLine($"{kv.Key,-40} expected {kv.Value.exp,4} found {kv.Value.found,4}");
var tot = perModel.Where(k => produced.Contains(k.Key)).Aggregate((0, 0), (a, k) => (a.Item1 + k.Value.exp, a.Item2 + k.Value.found));
Console.WriteLine($"in scope: expected {tot.Item1}, found {tot.Item2}");
{
    var allExp = perModel.Sum(k => k.Value.exp); var allFound = perModel.Sum(k => k.Value.found);
    Console.WriteLine($"OVERALL: expected {allExp}, found {allFound} ({100.0 * allFound / Math.Max(1, allExp):0.0} %), models {perModel.Count}, with nothing found {perModel.Count(k => k.Value.found == 0)}");
    foreach (var kv in perModel.Where(k => k.Value.found == 0).OrderByDescending(k => k.Value.exp).Take(80)) Console.WriteLine($"ZERO {kv.Key,-40} expected {kv.Value.exp}");
}
foreach (var kv in extra) Console.WriteLine($"  extra (not in expected) {kv.Key}: {kv.Value}");
