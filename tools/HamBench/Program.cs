using SDRCrew.Web.Services.Aprs;
using SDRCrew.Web.Services.Satellite;

// HamBench file.wav [...]   48 kHz mono 16-bit recordings of the receiver audio: tries AX.25 1200 (AFSK) and 9600 (G3RUH)
// HamBench live file.wav [...]: the live satellite bank on each recording; counts how many of the reference frames (file.ref next to it, one hex frame per line, e.g. from SatNOGS) it finds
// HamBench iq <rate> <seconds>: the live bank on noise IQ (unsigned 8 bit pairs) at a dongle rate, to see how much of real time it needs
if (args.Length > 0 && args[0] == "iq")
{
    var rate = int.Parse(args[1]); var secs = int.Parse(args[2]); var rnd = new Random(3); var buf = new byte[rate / 10 * 2];
    var bank = SDRCrew.Web.Services.Satellite.SatHamLive.ForIq(rate); var frames = 0; bank.FrameDecoded += _ => frames++;
    var sw = System.Diagnostics.Stopwatch.StartNew();
    for (var i = 0; i < secs * 10; i++) { rnd.NextBytes(buf); bank.ProcessIq(buf, buf.Length / 2); }
    Console.WriteLine($"{rate} Hz, {secs} s of IQ in {sw.Elapsed.TotalSeconds:0.0} s = {sw.Elapsed.TotalSeconds / secs * 100:0}% of real time, {frames} frames");
    return;
}

if (args.Length > 0 && args[0] == "live")
{
    foreach (var path in args[1..])
    {
        var w = File.ReadAllBytes(path); var rate0 = BitConverter.ToInt32(w, 24); var n0 = (w.Length - 44) / 2; var a0 = new float[n0];
        for (var i = 0; i < n0; i++) a0[i] = BitConverter.ToInt16(w, 44 + 2 * i) / 32768f;
        var refFile = Path.ChangeExtension(path, ".ref"); var want = File.Exists(refFile) ? File.ReadAllLines(refFile).Select(l => l.ToUpperInvariant()).Where(l => l.Length > 0).ToHashSet() : new HashSet<string>();
        var got = new HashSet<string>(); var live = SDRCrew.Web.Services.Satellite.SatHamLive.ForAudio(rate0); live.FrameDecoded += f => got.Add(Convert.ToHexString(f.Data));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < n0; i += 4800) live.ProcessAudio(new ReadOnlySpan<float>(a0, i, Math.Min(4800, n0 - i)));
        live.Flush(); if (Environment.GetEnvironmentVariable("HAM_SHOW") != null) { foreach (var g in got) Console.WriteLine((want.Contains(g) ? "  ref   " : "  other ") + g); foreach (var r in want) Console.WriteLine("  want  " + r); }
        Console.WriteLine($"{Path.GetFileName(path)}: {got.Count(want.Contains)} of {want.Count} reference frames, {got.Count(g => !want.Contains(g))} others, {sw.Elapsed.TotalSeconds:0.0} s for {n0 / (double)rate0:0} s of audio");
    }
    return;
}

foreach (var path in args)
{
    var b = File.ReadAllBytes(path); var pos = 12; short[]? pcm = null; var rate = 48000;
    while (pos + 8 <= b.Length)
    {
        var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
        if (id == "fmt ") rate = BitConverter.ToInt32(b, pos + 12);
        if (id == "data") { len = Math.Min(len, b.Length - pos - 8); pcm = new short[len / 2]; Buffer.BlockCopy(b, pos + 8, pcm, 0, pcm.Length * 2); break; }
        pos += 8 + len + (len & 1);
    }
    var audio = pcm!.Select(s => s / 32768f).ToArray();
    Console.WriteLine($"== {Path.GetFileName(path)}  ({audio.Length / (double)rate:0.0} s, {rate} Hz)");
    var found = new List<string>();
    var afsk = new AfskDemodulator(rate); afsk.FrameDecoded += f => found.Add("1200  " + Ax25Text.Describe(f));
    var mean = audio.Average(); var a2 = audio.Select(x => x - (float)mean).ToArray(); var rms = Math.Sqrt(a2.Sum(x => (double)x * x) / a2.Length) + 1e-9;
    afsk.Process(a2.Select(x => (float)(x * 0.3 / rms)).ToArray());
    var g = G3ruhDemodulator.ForAudio(rate); g.FrameDecoded += f => found.Add("9600  " + Ax25Text.Describe(f)); g.ProcessAudio(audio);
    foreach (var baud in new[] { 1200, 2400, 4800, 9600, 19200 })
    {
        var ax = new Ax100AudioReceiver(rate, baud); var n = 0; ax.OnFrame = (d, c) => { n++; found.Add($"AX100 {baud} baud: {d.Length} byte, {c} corretti  {Convert.ToHexString(d.Take(12).ToArray())}"); };
        ax.Process(audio);
    }
    foreach (var baud in new[] { 1200, 2400, 4800, 9600, 19200 })
    {
        var ax = new Ax100RsAudioReceiver(rate, baud); ax.OnFrame = (d, c) => found.Add($"AX100-RS {baud} baud: {d.Length} byte, {c} corretti  {Convert.ToHexString(d.Take(12).ToArray())}");
        ax.Process(audio);
    }
    if (found.Count == 0) Console.WriteLine("   nessun pacchetto");
    foreach (var f in found.Distinct()) Console.WriteLine("   " + f);
}
