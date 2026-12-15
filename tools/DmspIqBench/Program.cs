using SDRCrew.Web.Services.Satellite;

// DmspIqBench <iq.raw> <out.frm> [reference.frm] [seconds]  : cs16 IQ at 4 Msps (no header) -> frame file, compared with a reference frame file
if (args[0] == "ols") { var r0 = DmspOls.Decode(args[1], args[2], 18, 1, Console.WriteLine, args.Length < 4 || args[3] != "old"); Console.WriteLine($"{r0.Lines} righe"); return; }
if (args[0] == "sband")
{
    // sband <iq.wav|raw> <mission id> <fs> <format> <out.cadu> [reference]
    var m = SbandReceiver.Missions.First(x => x.Id == args[2]); var sw0 = System.Diagnostics.Stopwatch.StartNew();
    var rs = SbandReceiver.DecodeFile(args[1], args[4], double.Parse(args[3]), m, args[5], 3, p => Console.Write("\r" + p), l => Console.WriteLine(l));
    Console.WriteLine($"\n{rs.Frames} frame, {rs.Case}, {sw0.Elapsed.TotalSeconds:0} s");
    if (args.Length > 6)
    {
        var oo = File.ReadAllBytes(args[5]); var rr = File.ReadAllBytes(args[6]); var fb = m.FrameBytes; var st = new HashSet<string>();
        for (var i = 0; i + fb <= rr.Length; i += fb) st.Add(Convert.ToHexString(rr, i, fb - (m.RsDepth > 0 ? 0 : 0)));
        int same = 0, tot = 0; for (var i = 0; i + fb <= oo.Length; i += fb) { tot++; if (st.Contains(Convert.ToHexString(oo, i, fb))) same++; }
        Console.WriteLine($"{same} su {tot} frame nostri identici a un frame del riferimento ({rr.Length / fb} nel riferimento)");
    }
    return;
}
var iq = args[0]; var outFrm = args[1]; var refFrm = args.Length > 2 ? args[2] : null; var sec = args.Length > 3 ? double.Parse(args[3]) : 0;
var env = (string k, double d) => double.TryParse(Environment.GetEnvironmentVariable(k), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;
DmspRtdReceiver.Kp = env("KP", DmspRtdReceiver.Kp); DmspRtdReceiver.Ki = env("KI", DmspRtdReceiver.Ki); DmspRtdReceiver.CostasAlpha = env("CA", DmspRtdReceiver.CostasAlpha); DmspRtdReceiver.CostasBeta = env("CB", DmspRtdReceiver.CostasBeta); DmspRtdReceiver.RrcAlpha = env("RRC", DmspRtdReceiver.RrcAlpha);
var sw = System.Diagnostics.Stopwatch.StartNew();
using Stream f = iq == "-" ? Console.OpenStandardInput() : File.OpenRead(iq);
var r = DmspRtdReceiver.DecodeFile(f, 4e6, outFrm, wavHeader: iq == "-", maxSec: sec, progress: s => { if (s.Contains("0 s,")) Console.Write("\r" + s); });
Console.WriteLine($"\n{r.Frames} frame in {r.Seconds:0.0} s di segnale, {sw.Elapsed.TotalSeconds:0.0} s di calcolo (attesi {r.Seconds * 1.024e6 / 150:0})");
if (refFrm == null) return;
var data = File.ReadAllBytes(outFrm); var refd = File.ReadAllBytes(refFrm);
var set = new Dictionary<string, int>();
for (var i = 0; i + 19 <= refd.Length; i += 19) set[Convert.ToHexString(refd, i, 19)] = i / 19;
int found = 0, first = -1, last = -1; var idx = new List<int>();
for (var i = 0; i + 19 <= data.Length; i += 19) if (set.TryGetValue(Convert.ToHexString(data, i, 19), out var k)) { found++; idx.Add(k); if (first < 0) first = k; last = k; }
Console.WriteLine($"{found} dei nostri frame identici a un frame del riferimento (posizioni {first}..{last} su {refd.Length / 19})");
if (found > 0) { var span = last - first + 1; Console.WriteLine($"nel tratto di riferimento {first}..{last} ({span} frame) ne abbiamo {found}: mancano {span - found}"); }
{
    // for each of our frames: the closest reference frame within +-200 of the running anchor (Hamming distance over the 137 payload bits)
    var nf = data.Length / 19; var hist = new int[10]; long bitErr = 0, cmp = 0; var anchor = first; var rn = refd.Length / 19;
    for (var i = 0; i < nf && anchor >= 0; i++)
    {
        var best = 999; var bk = anchor;
        for (var k = Math.Max(0, anchor - 200); k < Math.Min(rn, anchor + 200); k++)
        {
            var e = 0; for (var b = 1; b < 19; b++) e += System.Numerics.BitOperations.PopCount((uint)(data[i * 19 + b] ^ refd[k * 19 + b]));
            if (e < best) { best = e; bk = k; if (e == 0) break; }
        }
        if (best <= 40) anchor = bk + 1; else continue;
        bitErr += best; cmp += 144; hist[Math.Min(best, 9)]++;
    }
    Console.WriteLine($"errori per frame (0,1,2,...,9+): {string.Join(' ', hist)}; BER {(double)bitErr / Math.Max(1, cmp):0.00000}");
}
