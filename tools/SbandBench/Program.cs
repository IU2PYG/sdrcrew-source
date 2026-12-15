using SDRCrew.Web.Services.Satellite;

// SbandBench [mission=wsfm] [esN0Db=12] [freqOffsetHz=8000] [fs=2400000] [frames=60]   SIMULATED ONLY: own transmitter for the link of a mission of SbandReceiver.Missions
// (random frame data, optional RS interleaved, randomizer, marker, NRZ-M, conv 1/2, BPSK / QPSK, RRC) -> noise + carrier offset -> cu8 -> SbandReceiver.DecodeFile.
var inv = System.Globalization.CultureInfo.InvariantCulture;
if (args.Length > 0 && args[0] == "gvar")
{   // SbandBench gvar <frames file> <out folder>
    foreach (var p in Gvar.Images(args[1], args[2], Console.WriteLine)) Console.WriteLine($"{p} {new FileInfo(p).Length}");
    return;
}
if (args.Length > 0 && args[0] == "linkfile")
{   // SbandBench linkfile <id> <file> <format> <sample rate> <out> [reference frames]   a recording through a link of the table
    var link = CcsdsLinks.Get(args[1])!; var sw = System.Diagnostics.Stopwatch.StartNew();
    var r = SbandReceiver.DecodeFile(args[2], args[3], double.Parse(args[4], inv), link, args[5], 3, null, Console.WriteLine);
    Console.WriteLine($"{link.Id}: {r.Frames} frame, {r.Corrected} byte corretti, {r.Case}, {sw.Elapsed.TotalSeconds:0} s");
    if (args.Length > 6)
    {
        var n = link.CaduBytes; HashSet<string> Set(string p) { var b = File.ReadAllBytes(p); var s = new HashSet<string>(); for (var o = 0; o + n <= b.Length; o += n) s.Add(Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(b.AsSpan(o + 4, n - 4)))); return s; }
        var mine = Set(args[5]); var theirs = Set(args[6]);
        Console.WriteLine($"riferimento {theirs.Count} frame diversi, nostri {mine.Count}, identici {mine.Count(theirs.Contains)}");
    }
    return;
}
if (args.Length > 0 && args[0] == "links")
{   // SbandBench links [filter] [frames] [esN0]   every link of the SatDump table through our own transmitter
    var filter = args.Length > 1 ? args[1] : ""; var count = args.Length > 2 ? int.Parse(args[2]) : 14; var snr = args.Length > 3 ? double.Parse(args[3], inv) : 14;
    var bad = 0; var total = 0;
    var picked = CcsdsLinks.All.Where(x => (x.Coding == "" || x.Coding is "ldpc" or "turbo" || x.Coding.StartsWith("fy3") || x.Coding == "insat") && (filter == "" || filter.Split(',').Any(f => x.Id.Contains(f)))).ToArray();   // the other formats have their own tests
    Parallel.ForEach(picked, new ParallelOptions { MaxDegreeOfParallelism = 4 }, l =>
    {
        var clock = System.Diagnostics.Stopwatch.StartNew(); string line;
        var file = Path.Combine(Path.GetTempPath(), $"link_{l.Id}.cu8"); var output = Path.Combine(Path.GetTempPath(), $"link_{l.Id}.bin");
        try
        {
            var sig = LinkTransmitter.Build(l, count, snr); File.WriteAllBytes(file, sig.Cu8);
            var res = SbandReceiver.DecodeFile(file, "cu8", sig.SampleRate, l, output);
            if (Environment.GetEnvironmentVariable("BER") == "1")
            {
                var re = new float[sig.Cu8.Length / 2]; var im = new float[re.Length]; for (var k = 0; k < re.Length; k++) { re[k] = (sig.Cu8[2 * k] - 127.5f) / 127.5f; im[k] = (sig.Cu8[2 * k + 1] - 127.5f) / 127.5f; }
                var soft = SbandReceiver.Demodulate(re, im, sig.SampleRate, l);
                var ref_ = sig.Symbols.Select(x => x == 0 ? -1 : 1).ToArray();
                for (var rs = 0; rs < 2; rs++) for (var rr = 0; rr < 2; rr++) for (var at = 2000; at <= soft.Length / 2 - 2000; at += Math.Max(2000, soft.Length / 8))
                { var bl = 0; var bc = 0.0; for (var lag = -30; lag <= 30; lag++) { double c = 0; for (var k = at; k < at + 1000; k++) { var j = 2 * (k + lag) + rs; var i = 2 * k + rr; if (j >= 0 && j < soft.Length && i < ref_.Length) c += Math.Sign(soft[j]) * ref_[i]; } if (Math.Abs(c) > Math.Abs(bc)) { bc = c; bl = lag; } }
                  if (Math.Abs(bc) > 300) Console.WriteLine($"      soft rail {rs} = {(bc > 0 ? "+" : "-")}ref rail {rr} lag {bl} corr {bc / 1000:0.00} a {at}"); } var bestLag = 0; var bestC = 0.0;
                for (var lag = -60; lag <= 60; lag++) { double c = 0; for (var k = 2000; k < 6000; k++) if (k + lag >= 0 && k + lag < soft.Length) c += soft[k + lag] * ref_[k]; if (Math.Abs(c) > Math.Abs(bestC)) { bestC = c; bestLag = lag; } }
                var errs = new List<int>(); for (var k = 1000; k < ref_.Length - 100 && k + bestLag < soft.Length; k++) if ((soft[k + bestLag] > 0 ? 1 : -1) != (bestC > 0 ? ref_[k] : -ref_[k])) errs.Add(k);
                Console.WriteLine($"   {l.Id}: soft {soft.Length} di {ref_.Length}, ritardo {bestLag}, errori {errs.Count}: {string.Join(",", errs.Take(12))} ... {string.Join(",", errs.TakeLast(5))}");
            }
            var got = new List<byte[]>(); if (File.Exists(output)) { var b = File.ReadAllBytes(output); for (var o = 0; o + l.CaduBytes <= b.Length; o += l.CaduBytes) got.Add(b[(o + 4)..(o + l.CaduBytes)]); }
            var ok = sig.Data.Count(d => got.Any(g => g.Take(d.Length).SequenceEqual(d)));
            var total_ = sig.Data.Count; var pass = ok >= total_ - Math.Max(4, total_ / 8);
            var missing = pass ? "" : " mancanti " + string.Join(",", Enumerable.Range(0, total_).Where(k => !got.Any(g => g.Take(sig.Data[k].Length).SequenceEqual(sig.Data[k]))));
            line = $"{(pass ? "ok  " : "NO  ")} {l.Id}: {ok}/{total_} ({res.Case}) {(l.Pm ? "pm" : l.Demod)} {(l.Convolutional ? "conv " + l.Rate : "simple")} {l.Constellation} nrzm={l.NrzM} rs={l.RsDepth} {clock.Elapsed.TotalSeconds:0}s{missing}";
            if (!pass) Interlocked.Increment(ref bad);
        }
        catch (Exception ex) { line = $"ERR  {l.Id}: {ex.Message} {string.Join(" / ", (ex.StackTrace ?? "").Split('\n').Take(3).Select(t => t.Trim()))}"; Interlocked.Increment(ref bad); }
        finally { File.Delete(file); File.Delete(output); }
        Interlocked.Increment(ref total); Console.WriteLine(line);
    });
    Console.WriteLine($"collegamenti provati {total}, falliti {bad}");
    return;
}
var id = args.Length > 0 ? args[0] : "wsfm"; var esn0 = args.Length > 1 ? double.Parse(args[1], inv) : 12; var foff = args.Length > 2 ? double.Parse(args[2], inv) : 8000;
var fs = args.Length > 3 ? double.Parse(args[3], inv) : 2_400_000; var nFrames = args.Length > 4 ? int.Parse(args[4]) : 60;
var m = SbandReceiver.Missions.First(x => x.Id == id); if (Environment.GetEnvironmentVariable("ROLL") is { } rl) m = m with { Rolloff = double.Parse(rl, inv) }; var rnd = new Random(11); var rs = new Ccsds.ReedSolomon();
var sent = new List<byte[]>(); var bits = new List<byte>();
// CADU=file (and CADUSKIP=frames): sends the data of real 1024-byte frames instead of random data, then makes the pictures from what was received
var real = Environment.GetEnvironmentVariable("CADU") is { } cf ? GoesHritNative.CaduFile(cf).Skip(int.Parse(Environment.GetEnvironmentVariable("CADUSKIP") ?? "0")).Take(nFrames).ToList() : null;
if (real != null) nFrames = real.Count;
if (real != null && Environment.GetEnvironmentVariable("ONLYASSEMBLE") == "1") { GoesHritNative.Assemble(real, Path.Combine(Environment.GetEnvironmentVariable("OUT")!, "only"), Console.WriteLine); return; }
for (var fr = 0; fr < nFrames; fr++)
{
    var dataLen = m.RsDepth == 0 ? m.FrameBytes - 4 : 223 * m.RsDepth; var d = new byte[dataLen]; rnd.NextBytes(d); d[0] = (byte)(fr >> 8); d[1] = (byte)fr; if (real != null) real[fr].CopyTo(d, 0); sent.Add(d);
    byte[] body;
    if (m.RsDepth == 0) body = (byte[])d.Clone();
    else
    {
        body = new byte[255 * m.RsDepth];
        for (var c = 0; c < m.RsDepth; c++) { var cw = new byte[223]; for (var i = 0; i < 223; i++) cw[i] = d[i * m.RsDepth + c]; var e = rs.Encode(cw); for (var i = 0; i < 255; i++) body[i * m.RsDepth + c] = e[i]; }
    }
    if (m.Derandomize) Ccsds.Randomize(body);
    var all = new byte[4 + body.Length]; all[0] = (byte)(m.Asm >> 24); all[1] = (byte)(m.Asm >> 16); all[2] = (byte)(m.Asm >> 8); all[3] = (byte)m.Asm; Array.Copy(body, 0, all, 4, body.Length);
    foreach (var b in all) for (var k = 7; k >= 0; k--) bits.Add((byte)((b >> k) & 1));
}
var arr = bits.ToArray();
if (m.NrzM) { byte prev = 0; for (var i = 0; i < arr.Length; i++) { prev ^= arr[i]; arr[i] = prev; } }
var coded = m.Viterbi ? Ccsds.Conv.Encode(arr) : arr;
var qpsk = m.Mod != SbandModulation.Bpsk; var nsym = qpsk ? coded.Length / 2 : coded.Length; var baud = m.Baud;
Console.WriteLine($"{m.Name}: {nFrames} frame, {nsym} simboli, {nsym / baud:0.0} s, fs {fs / 1e6:0.0} MS/s");
var nOut = (int)(nsym / baud * fs); var I = new float[nOut]; var Q = new float[nOut]; var beta = m.Rolloff; const int Span = 8;
double Rrc(double t)
{
    if (Math.Abs(t) < 1e-9) return 1 - beta + 4 * beta / Math.PI;
    if (Math.Abs(Math.Abs(4 * beta * t) - 1) < 1e-9) return beta / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * beta)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * beta)));
    return (Math.Sin(Math.PI * t * (1 - beta)) + 4 * beta * t * Math.Cos(Math.PI * t * (1 + beta))) / (Math.PI * t * (1 - Math.Pow(4 * beta * t, 2)));
}
double Sym(int k, int rail) => (qpsk ? coded[2 * k + rail] : coded[k]) == 0 ? 1 : -1;
var tx0 = 0.37; var qShift = m.Mod == SbandModulation.Oqpsk ? 0.5 : 0.0;
for (var n = 0; n < nOut; n++)
{
    var t = n * baud / fs - tx0; var k0 = (int)Math.Floor(t); double ar = 0, ai = 0;
    for (var k = k0 - Span; k <= k0 + Span + 1; k++) { if (k < 0 || k >= nsym) continue; ar += Sym(k, 0) * Rrc(t - k); if (qpsk) ai += Sym(k, 1) * Rrc(t - qShift - k); }
    I[n] = (float)ar; Q[n] = (float)ai;
}
double pw = 0; for (var n = 0; n < nOut; n++) pw += I[n] * I[n] + Q[n] * Q[n]; pw /= nOut;
var sigma = Math.Sqrt(pw * (fs / baud) / Math.Pow(10, esn0 / 10) / (qpsk ? 2 : 1) / 2); if (!qpsk) sigma = Math.Sqrt(pw * (fs / baud) / Math.Pow(10, esn0 / 10) / 2);
var gain = 0.25 / Math.Sqrt(pw + 2 * sigma * sigma); var raw = new byte[nOut * 2]; double ph = 0.7;
double Gauss() { var u1 = 1 - rnd.NextDouble(); var u2 = rnd.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
for (var n = 0; n < nOut; n++)
{
    var c = Math.Cos(ph); var s = Math.Sin(ph); ph += 2 * Math.PI * foff / fs;
    var re = (I[n] * c - Q[n] * s) + sigma * Gauss(); var im = (I[n] * s + Q[n] * c) + sigma * Gauss();
    raw[2 * n] = (byte)Math.Clamp(127.5 + 127.5 * gain * re * 3, 0, 255); raw[2 * n + 1] = (byte)Math.Clamp(127.5 + 127.5 * gain * im * 3, 0, 255);
}
var tmp = Path.Combine(Path.GetTempPath(), $"sband_{id}.cu8"); File.WriteAllBytes(tmp, raw); var cadu = Path.Combine(Path.GetTempPath(), $"sband_{id}.cadu");
if (Environment.GetEnvironmentVariable("DBG") == "1")
{
    var nn = Math.Min(nOut, (int)(fs * 0.15)); var di = new float[nn]; var dq = new float[nn]; for (var k = 0; k < nn; k++) { di[k] = (raw[2 * k] - 127.5f) / 127.5f; dq[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
    var so = SbandReceiver.Demodulate(di, dq, fs, m); double mm = 0, vv = 0; var cc = 0; for (var k = 40000; k < so.Length; k++) { mm += Math.Abs(so[k]); cc++; } mm /= Math.Max(1, cc); for (var k = 40000; k < so.Length; k++) vv += Math.Pow(Math.Abs(so[k]) - mm, 2); vv /= Math.Max(1, cc);
    if (m.Mod == SbandModulation.Oqpsk) { var iq = new float[di.Length * 2]; for (var k = 0; k < di.Length; k++) { iq[2 * k] = di[k]; iq[2 * k + 1] = dq[k]; } var ld = new LrptDemod(fs, m.Baud, m.Rolloff, double.Parse(Environment.GetEnvironmentVariable("CBW") ?? "0.0007", inv)) { TrackResidualLine = false }; ld.SetCoarseOffset(LrptDemod.EstimateOffset(iq, fs, false)); var oo = new List<float>(); ld.Push(iq, oo); Console.WriteLine($"coarse {LrptDemod.EstimateOffset(iq, fs, false):0} Hz"); Console.WriteLine($"lrpt: carrier {ld.CarrierHz:0} Hz, timing {ld.TimingAdj:0.0000}, lock {ld.LockQuality:0.00}; v[200000..]: " + string.Join(" ", oo.Skip(200000).Take(16).Select(x => x.ToString("0.0")))); }
    Console.WriteLine($"demod: n {so.Length}, mean|x| {mm:0.000}, std|x| {Math.Sqrt(vv):0.000}");
}
// REPEAT=n plays the same signal n times over, to time a long recording without building it
var repeat = int.Parse(Environment.GetEnvironmentVariable("REPEAT") ?? "1");
if (repeat > 1) { using var more = new FileStream(tmp, FileMode.Append); for (var r = 1; r < repeat; r++) more.Write(raw); }
var clock = System.Diagnostics.Stopwatch.StartNew(); var res = SbandReceiver.DecodeFile(tmp, "cu8", fs, m, cadu, 3, null, Console.WriteLine);
Console.WriteLine($"decodifica: {clock.Elapsed.TotalSeconds:0.0} s per {repeat * nsym / baud:0.0} s di segnale, picco memoria {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / 1e9:0.0} GB");
var got = new List<byte[]>(); if (File.Exists(cadu)) { var b = File.ReadAllBytes(cadu); for (var o = 0; o + m.FrameBytes <= b.Length; o += m.FrameBytes) got.Add(b[(o + 4)..(o + m.FrameBytes)]); }
var ok = 0; foreach (var s2 in sent) if (got.Any(g => g.Take(s2.Length).SequenceEqual(s2))) ok++;
Console.WriteLine($"{m.Name}: frame inviati {nFrames}, recuperati identici {ok}, scritti {res.Frames}, correzioni RS {res.Corrected}, {res.Case}");
File.Delete(tmp);
if (real != null) foreach (var (frames, name) in new[] { ((IEnumerable<byte[]>)real, "sent"), (GoesHritNative.CaduFile(cadu), "received") })
{
    var dir = Path.Combine(Environment.GetEnvironmentVariable("OUT") ?? Path.GetTempPath(), name);
    var r = GoesHritNative.Assemble(frames, dir); Console.WriteLine($"{name}: {Directory.GetFiles(dir, "*.png").Length} immagini in {dir}");
}
