using SDRCrew.Web.Services.Aprs;
using SDRCrew.Web.Services.Satellite;

// FskFamiliesBench file.wav   CCSDS concatenated / Mobitex / U482C recordings (48 kHz mono)
float[] Load(string path, out int rate)
{
    var b = File.ReadAllBytes(path); var pos = 12; short[]? pcm = null; rate = 48000;
    while (pos + 8 <= b.Length)
    {
        var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
        if (id == "fmt ") rate = BitConverter.ToInt32(b, pos + 12);
        if (id == "data") { len = Math.Min(len, b.Length - pos - 8); pcm = new short[len / 2]; Buffer.BlockCopy(b, pos + 8, pcm, 0, pcm.Length * 2); break; }
        pos += 8 + len + (len & 1);
    }
    return pcm!.Select(s => s / 32768f).ToArray();
}
var dir = args.Length > 0 ? args[0] : ".";
// BY70-1: BPSK 9600, differential, RS conventional, frame 114
{
    var audio = Load(Path.Combine(dir, "by701.wav"), out var rate);
    var rx = new BpskPacketReceiver(rate, 9600); var soft = new List<float>(); rx.OnSoftSymbol = s => soft.Add(s);
    rx.Process(audio);
    var dec = new CcsdsConcatDecoder { Differential = false, PostDifferential = true, DualBasis = false, FrameSize = 114 };
    var r = dec.Decode(soft);
    Console.WriteLine($"by701: {soft.Count} simboli, {r.Count} frame CCSDS (RS valido)" + (r.Count > 0 ? $", caso {r[0].Case}, {Convert.ToHexString(r[0].Data.Take(16).ToArray())}" : ""));
}
// KS-1Q: FSK 20000, RS dual basis, frame 223
{
    var audio = Load(Path.Combine(dir, "ks_1q.wav"), out var rate);
    foreach (var cut in new[] { 0.6, 0.75, 1.0 })
    {
        var soft = new List<float>(); var clk = new FskSymbolClock(rate, 20000, cut) { OnSymbol = s => soft.Add(s) }; clk.Push(audio);
        var dec = new CcsdsConcatDecoder { Differential = false, DualBasis = true, FrameSize = 223 };
        var r = dec.Decode(soft);
        Console.WriteLine($"ks_1q (taglio {cut}): {soft.Count} simboli, {r.Count} frame" + (r.Count > 0 ? $", caso {r[0].Case}, {Convert.ToHexString(r[0].Data.Take(16).ToArray())}" : ""));
    }
}

// U482C: AFSK on a 3600 Hz audio carrier, tones 2400/4800 Hz, 4800 baud
float[] AfskDiscriminator(float[] audio, int rate, double carrier, double cutoff)
{
    var n = 301; var taps = new double[n]; double sum = 0;
    for (var i = 0; i < n; i++) { var x = i - (n - 1) / 2.0; var fc = cutoff / rate; var s = Math.Abs(x) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x); taps[i] = s * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (n - 1))); sum += taps[i]; }
    for (var i = 0; i < n; i++) taps[i] /= sum;
    var re = new double[audio.Length]; var im = new double[audio.Length];
    for (var i = 0; i < audio.Length; i++) { var ph = -2 * Math.PI * carrier * i / rate; re[i] = audio[i] * Math.Cos(ph); im[i] = audio[i] * Math.Sin(ph); }
    var o = new float[audio.Length]; double pr = 1, pi2 = 0;
    for (var i = n; i < audio.Length; i++)
    {
        double ar = 0, ai = 0; for (var k = 0; k < n; k++) { ar += re[i - k] * taps[k]; ai += im[i - k] * taps[k]; }
        o[i] = (float)Math.Atan2(ai * pr - ar * pi2, ar * pr + ai * pi2); pr = ar; pi2 = ai;
    }
    return o;
}
foreach (var name in new[] { "athenoxat_1", "au02", "au03", "cz02", "gomx_1", "dsat", "dsat-image", "galassia", "aisat" })
{
    var audio = Load(Path.Combine(dir, name + ".wav"), out var rate);
    foreach (var cut in new[] { 0.6, 0.75, 1.0 })
    {
        var hits = 0; var rx = new U482cAudioReceiver(rate, cut); rx.OnUnverified = (d, fl) => Console.WriteLine($"   U482C senza RS (flag {fl}) {d.Length} byte: {Convert.ToHexString(d.Take(24).ToArray())}"); rx.OnFrame = (d, c) => { hits++; if (hits == 1) Console.WriteLine($"   U482C frame {d.Length} byte, corretti {c}: {Convert.ToHexString(d.Take(16).ToArray())}"); };
        rx.Process(audio);
        Console.WriteLine($"{name} (taglio {cut}): sync {rx.SyncHits}, frame {hits}, ultimo header: flag {rx.LastFlags} lunghezza {rx.LastLen}");
    }
}

// AX.25 FSK recordings the older demodulator missed
Console.WriteLine("--- AX.25 FSK");
foreach (var (name, baud) in new[] { ("aalto1", 9600), ("tigrisat", 9600), ("ubakusat", 9600), ("quetzal1", 4800), ("us01", 9600), ("koyo", 9600), ("az02", 9600), ("irazu", 9600), ("se01", 9600), ("us04", 9600), ("ops_sat", 9600) })
{
    var audio = Load(Path.Combine(dir, name + ".wav"), out var rate);
    var rx = new FskPacketEnsemble(rate, baud); var seen = new HashSet<string>();
    rx.OnFrame = (f, scr) => seen.Add(Ax25Text.Describe(f));
    rx.Process(audio);
    Console.WriteLine($"{name} {baud}: {rx.Frames} frame" + (seen.Count > 0 ? "  " + seen.First()[..Math.Min(80, seen.First().Length)] : ""));
}

// AO-40 FEC on a BPSK audio subcarrier (QO-100 beacon, 400 baud)
Console.WriteLine("--- AO-40 FEC DBPSK");
foreach (var (name, baud) in new[] { ("qo100", 400), ("ao73", 1200) })
{
    var audio = Load(Path.Combine(dir, name + ".wav"), out var rate);
    var seg = audio.Take(Math.Min(audio.Length, rate * 10)).ToList();
    var fc = BpskPacketReceiver.FindCarrier(seg, rate, baud, out var snr);
    foreach (var c in new[] { fc })
    {
        var dec = new FuncubeDecoder(rate, c, baud); var n = 0;
        dec.OnFrame = (f, corr) => { n++; Console.WriteLine($"   {name}: frame {n}, corretti {corr}, {Convert.ToHexString(f.Take(16).ToArray())}"); };
        var buf = new System.Numerics.Complex[4800];
        for (var i = 0; i < audio.Length; i += buf.Length) { var m = Math.Min(buf.Length, audio.Length - i); for (var k = 0; k < m; k++) buf[k] = audio[i + k]; dec.Push(buf.AsSpan(0, m)); }
        Console.WriteLine($"{name} {baud} baud, portante {c:0} Hz (riga {snr:0} dB): {dec.Frames} frame, {dec.Symbols} simboli");
    }
}

// LilacSat-1 / BY02: BPSK 9600, CCSDS conv 1/2, sync, scrambler, 116 byte frames, no Reed-Solomon
Console.WriteLine("--- LilacSat");
foreach (var name in new[] { "by02", "lilacsat1" })
{
    var audio = Load(Path.Combine(dir, name + ".wav"), out var rate);
    var rx = new BpskPacketReceiver(rate, 9600); var soft = new List<float>(); rx.OnSoftSymbol = s => soft.Add(s);
    rx.Process(audio);
    foreach (var diff in new[] { false, true })
    {
        var dec = new CcsdsConcatDecoder { NoRs = true, FrameSize = 116, Differential = false, PostDifferential = diff };
        var r = dec.Decode(soft);
        Console.WriteLine($"{name}: {soft.Count} simboli, post-diff {diff}: {r.Count} frame" + (r.Count > 0 ? $", caso {r[0].Case}, {Convert.ToHexString(r[0].Data.Take(24).ToArray())}" : ""));
    }
}
