using System.Numerics;
using SDRCrew.Web.Services.Hfdl.Native;

// usage: HfdlBench <iq.wav> [sweep]
if (args[0] == "randtest")
{
    var rnd = new Random(1);
    foreach (var len in new[] { 1080, 6480 })
    {
        var soft = new float[len]; double sa = 0; for (var i = 0; i < len; i++) { soft[i] = (float)(rnd.NextDouble() * 2 - 1) * 4; sa += Math.Abs(soft[i]); }
        HfdlViterbi.Decode(soft, false, out var pm0); Console.WriteLine($"random chips {len}: ratio {pm0 / sa:0.000}");
        var bits = new byte[len / 2]; for (var i = 0; i < bits.Length; i++) bits[i] = (byte)rnd.Next(2);
        var enc = HfdlViterbi.Encode(bits); var cs = new float[enc.Length]; sa = 0;
        for (var i = 0; i < enc.Length; i++) { cs[i] = (enc[i] == 0 ? 4f : -4f) + (float)((rnd.NextDouble() - 0.5) * 8); sa += Math.Abs(cs[i]); }
        var dec = HfdlViterbi.Decode(cs, false, out var pm1); var err = 0; for (var i = 0; i < bits.Length - 6; i++) if (dec[i] != bits[i]) err++;
        Console.WriteLine($"coded + noise: ratio {pm1 / sa:0.000}, bit errors {err}");
    }
    return;
}
var path = args[0]; var sweep = args.Length > 1 && args[1] == "sweep";
var bytes = File.ReadAllBytes(path);
var fs = BitConverter.ToInt32(bytes, 24); var ch = BitConverter.ToInt16(bytes, 22); var fmt = BitConverter.ToInt16(bytes, 20);
var dataAt = 12; while (dataAt + 8 < bytes.Length && System.Text.Encoding.ASCII.GetString(bytes, dataAt, 4) != "data") dataAt += 8 + BitConverter.ToInt32(bytes, dataAt + 4);
var n = (bytes.Length - dataAt - 8) / (4 * ch);
Console.WriteLine($"{fs} Hz, {ch} ch, format {fmt}, {n} samples ({n / (double)fs:0.0} s)");
var re = new float[n]; var im = new float[n];
for (var k = 0; k < n; k++) { re[k] = BitConverter.ToSingle(bytes, dataAt + 8 + 8 * k); im[k] = BitConverter.ToSingle(bytes, dataAt + 8 + 8 * k + 4); }
double carrier = args.Length > 2 && double.TryParse(args[2], out var cr) ? cr : 1440;
for (var k = 0; k < n; k++) { var c = new Complex(re[k], im[k]) * Complex.FromPolarCoordinates(1, -2 * Math.PI * carrier * k / fs); re[k] = (float)c.Real; im[k] = (float)c.Imaginary; }

int Run(HfdlHypothesis h, bool verbose)
{
    var rx = new HfdlReceiver(fs, h); var good = 0; var total = 0;
    rx.BurstReceived += b =>
    {
        total++; var kind = HfdlPdu.Quick(b.Octets, out var ok); if (ok) good++;
        { HfdlSystable.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "data", "hfdl_systable.conf"))); var fr = HfdlFrames.Parse(b.Octets); if (fr == null && ok) Console.WriteLine($"     UNPARSED {kind}: {Convert.ToHexString(b.Octets.AsSpan(0, 24))}"); if (fr != null) Console.WriteLine($"     {fr.Kind} {(fr.Uplink ? "uplink" : "downlink")} GS {fr.GroundStationId} ({HfdlSystable.NameOf(fr.GroundStationId)}) aircraft [{string.Join(",", fr.AircraftIds)}] lpdus {fr.Lpdus.Count} ({string.Join(";", fr.Lpdus.Select(l => l.TypeName + (l.CrcOk ? "" : "!")))}) {fr.Summary}"); }
        if (verbose) Console.WriteLine($"  t={b.StartSample / (double)fs:0.00}s {b} pm={b.PathMetric:0} -> {kind}{(ok ? " OK" : "")}");
    };
    for (var i = 0; i < n; i += 4096) { var m = Math.Min(4096, n - i); rx.Process(re.AsSpan(i, m), im.AsSpan(i, m)); }
    if (verbose) Console.WriteLine($"{h}: bursts {total}, crc ok {good}");
    return good;
}

if (args.Length > 1 && args[1] == "chips")
{
    var rx1 = new HfdlReceiver(fs, new HfdlHypothesis { ScramblerOffset = 0 }) { MinPreambleScore = 0.85 };
    var outDir = args[2]; var count = 0;
    rx1.ChipsDump = (chips, rate, longIl, cand) => { if (rate == 300 && (Environment.GetEnvironmentVariable("LONGIL") == "1" ? longIl : !longIl) && count < 12) { File.WriteAllText(Path.Combine(outDir, $"chips{count++}.txt"), string.Join(" ", chips.Select(v => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)))); } };
    for (var i = 0; i < n; i += 4096) { var m = Math.Min(4096, n - i); rx1.Process(re.AsSpan(i, m), im.AsSpan(i, m)); }
    Console.WriteLine($"wrote {count} files");
    return;
}
if (args.Length > 1 && args[1] == "dump")
{
    var rx0 = new HfdlReceiver(fs, new HfdlHypothesis());
    rx0.BurstReceived += b => { if (b.PreambleScore > 0.85 && b.SnrDb > 10) { Console.WriteLine($"t={b.StartSample / (double)fs:0.00}s {b}"); Console.WriteLine("   " + Convert.ToHexString(b.Octets.AsSpan(0, Math.Min(70, b.Octets.Length)))); } };
    for (var i = 0; i < n; i += 4096) { var m = Math.Min(4096, n - i); rx0.Process(re.AsSpan(i, m), im.AsSpan(i, m)); }
    return;
}
if (!sweep) { Run(new HfdlHypothesis(), true); return; }
foreach (var left in new[] { true })
{
    var combos = new List<HfdlHypothesis>();
    foreach (var il in new[] { 0, 1 }) foreach (var scr in new[] { false, true }) for (var off = 0; off < 120; off++)
        combos.Add(new HfdlHypothesis { M1ShiftLeft = left, ScramblerOnAllSymbols = scr, ScramblerOffset = off, Interleaver = il });
    var tally = new Dictionary<string, (int ok, double ratio, int n)>(); var bursts = 0;
    var rx = new HfdlReceiver(fs, new HfdlHypothesis { M1ShiftLeft = left }) { Sweep = combos, MinPreambleScore = 0.85 };
    rx.BurstReceived += _ => bursts++;
    rx.SweepResult = (h, b) => { HfdlPdu.Quick(b.Octets, out var ok); var k = h.ToString(); var t = tally.GetValueOrDefault(k); tally[k] = (t.ok + (ok ? 1 : 0), t.ratio + b.PairAgree, t.n + 1); };
    for (var i = 0; i < n; i += 4096) { var m = Math.Min(4096, n - i); rx.Process(re.AsSpan(i, m), im.AsSpan(i, m)); }
    Console.WriteLine($"shift left={left}: {bursts} bursts");
    foreach (var kv in tally.OrderByDescending(k => k.Value.ratio / Math.Max(1, k.Value.n)).Take(8)) Console.WriteLine($"  mean pair agreement {kv.Value.ratio / Math.Max(1, kv.Value.n):0.000} over {kv.Value.n}, crc ok {kv.Value.ok}  {kv.Key}");
}
Console.WriteLine("sweep done");
