using SDRCrew.Web.Models;
using SDRCrew.Web.Services;

// Feeds the SSTV test WAVs (8 kHz mono 16-bit) through the real SstvEngine and scores them against the clean decode of the same mode.
var dir = args.Length > 0 ? args[0] : ".";
var filter = args.Length > 1 ? args[1] : "";
Environment.SetEnvironmentVariable("SDRCREW_SSTV_DIR", Path.Combine(dir, "_out"));

(bool started, SstvMode mode, int w, int h, byte[][] rows) Run(string path)
{
    var raw = File.ReadAllBytes(path);
    var pcm = raw.AsSpan(44).ToArray();
    var eng = new SstvEngine();
    var rows = new List<byte[]>(); var started = false; SstvMode mode = default; int w = 0, h = 0;
    eng.ImageStarted += (m, ww, hh) => { if (!started) { started = true; mode = m; w = ww; h = hh; } };
    eng.LineDecoded += (i, r) => { if (!started) return; while (rows.Count <= i) rows.Add(Array.Empty<byte>()); rows[i] = (byte[])r.Clone(); };
    eng.Start();
    const int chunk = 1600;
    for (var o = 0; o < pcm.Length; o += chunk) eng.Feed(pcm.AsSpan(o, Math.Min(chunk, pcm.Length - o)));
    eng.Stop();
    Thread.Sleep(200);
    return (started, mode, w, h, rows.ToArray());
}

var refs = new Dictionary<string, (bool started, SstvMode mode, int w, int h, byte[][] rows)>();
Console.WriteLine($"{"file",-34} {"started",-8} {"mode",-10} {"rows",-9} {"MAEclean",9} {"MAEtrue",8}");
foreach (var f in Directory.GetFiles(dir, "*.wav").OrderBy(x => x))
{
    var name = Path.GetFileNameWithoutExtension(f);
    if (filter.Length > 0 && !filter.Split(',').Any(x => name.Contains(x))) continue;
    var key = name.StartsWith("clean_") ? name[6..] : name.Split("__")[0];
    var r = Run(f);
    if (name.StartsWith("clean_")) refs[key] = r;
    else if (!refs.ContainsKey(key) && File.Exists(Path.Combine(dir, $"clean_{key}.wav"))) refs[key] = Run(Path.Combine(dir, $"clean_{key}.wav"));
    if (!refs.TryGetValue(key, out var rf)) { Console.WriteLine($"{name,-34} {(r.started ? "STARTED " + r.mode : "no image (no reference to score against)")}"); continue; }
    double sum = 0; long n = 0; var good = 0;
    for (var i = 0; i < r.rows.Length && i < rf.rows.Length; i++)
    {
        if (r.rows[i] == null || r.rows[i].Length == 0 || rf.rows[i] == null || rf.rows[i].Length == 0) continue;
        good++;
        for (var k = 0; k < r.rows[i].Length; k++) { sum += Math.Abs(r.rows[i][k] - rf.rows[i][k]); n++; }
    }
    var mae = n > 0 ? sum / n : double.NaN;
    if (Environment.GetEnvironmentVariable("DUMP") == "1" && r.started)
    {
        Directory.CreateDirectory(Path.Combine(dir, "_img"));
        using var fs = File.Create(Path.Combine(dir, "_img", name + ".ppm"));
        var head = System.Text.Encoding.ASCII.GetBytes($"P6\n{r.w} {r.h}\n255\n"); fs.Write(head);
        for (var i = 0; i < r.h; i++) { var row = i < r.rows.Length && r.rows[i] != null && r.rows[i].Length == r.w * 3 ? r.rows[i] : new byte[r.w * 3]; fs.Write(row); }
    }
    // absolute error against the image that was encoded (not against the clean decode): what the user would actually see
    var tpath = Path.Combine(dir, $"truth_{key}.rgb"); double tsum = 0; long tn = 0;
    if (File.Exists(tpath) && r.started)
    {
        var truth = File.ReadAllBytes(tpath);
        for (var i = 0; i < r.rows.Length; i++)
        {
            if (r.rows[i] == null || r.rows[i].Length != r.w * 3 || (i + 1) * r.w * 3 > truth.Length) continue;
            for (var k = 0; k < r.w * 3; k++) { tsum += Math.Abs(r.rows[i][k] - truth[i * r.w * 3 + k]); tn++; }
        }
    }
    var tmae = tn > 0 ? tsum / tn : double.NaN;
    Console.WriteLine($"{name,-34} {(r.started ? "yes" : "NO"),-8} {(r.started ? r.mode.ToString() : "-"),-10} {good + "/" + rf.rows.Length,-9} {mae,6:0.0} {tmae,8:0.0}");
}
