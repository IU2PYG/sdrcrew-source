using SDRCrew.Web.Services.Satellite;

// AmsatEaBench file.wav baud [cut]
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
// self test: CRC vector and scrambler round trip
Console.WriteLine($"CRC 'EASAT-2' = {AmsatEa.Crc(System.Text.Encoding.ASCII.GetBytes("EASAT-2")):X4} (atteso 7D58)");
var t = Enumerable.Range(0, 31).Select(i => (byte)(i * 37 + 5)).ToArray(); var c = (byte[])t.Clone(); AmsatEa.Scramble(c, 1, 29); AmsatEa.Descramble(c, 1, 29);
Console.WriteLine("scrambler andata e ritorno: " + (c.SequenceEqual(t) ? "ok" : "ERRORE"));
if (args[0] == "synth") { Synth(args[1]); return; }
if (args[0] == "bank") { ViaBank(args[1]); return; }
// sky file.wav dirWithBins: Skylink deframer with several clock settings, how many reference frames each one (and all together) finds
if (args[0] == "sky")
{
    var au = Load(args[1], out var sr);
    var refs = Directory.GetFiles(args[2], "*.bin").Select(f => Convert.ToHexString(File.ReadAllBytes(f))).ToHashSet();
    var all = new HashSet<string>(); var allRs = new HashSet<string>();
    foreach (var cut in new[] { 0.5, 0.6, 0.75, 0.9, 1.1 })
        foreach (var kp in new[] { 0.01, 0.02, 0.04 })
        {
            var de = new Ax100Deframer(Ax100Deframer.SkylinkSync); var got = new HashSet<string>();
            de.OnFrame = (d, n) => { got.Add(Convert.ToHexString(d)); allRs.Add(Convert.ToHexString(d)); };
            var clk = new FskSymbolClock(sr, 9600, cut) { Kp = kp, Ki = kp * 0.01 }; clk.OnSymbol = de.PushSoft;
            clk.Push(au);
            var hit = got.Count(g => refs.Contains(g)); foreach (var g in got) if (refs.Contains(g)) all.Add(g);
            Console.WriteLine($"cut {cut} kp {kp}: {got.Count} frame RS validi, {hit}/{refs.Count} di riferimento");
        }
    Console.WriteLine($"unione: {allRs.Count} frame RS validi, {all.Count}/{refs.Count} di riferimento");
    return;
}
// wavbank file.wav [dirWithBins]: the whole amateur-satellite bank on a recording; with a folder of reference .bin frames, counts how many the bank found
if (args[0] == "wavbank")
{
    var lines = SatHamAudioFile.Decode(args[1]);
    foreach (var l in lines) Console.WriteLine(l.Split((char)10)[0]);
    if (args.Length > 2)
    {
        var refs = Directory.GetFiles(args[2], "*.bin").Select(f => Convert.ToHexString(File.ReadAllBytes(f)).Substring(0, Math.Min(48, File.ReadAllBytes(f).Length * 2))).ToList();
        var found = refs.Count(r => lines.Any(l => l.Contains(r)));
        Console.WriteLine($"{lines.Count} frame decodificati; {found}/{refs.Count} dei frame di riferimento SatNOGS ritrovati");
    }
    return;
}
var audio = Load(args[0], out var rate);
if (args.Length > 3 && args[3].StartsWith("afsk")) { var car = double.Parse(args[3][4..]); audio = AfskFront.Discriminate(audio, rate, car, 1600); } var baud = double.Parse(args[1]);
var cuts = args.Length > 2 ? new[] { double.Parse(args[2]) } : new[] { 0.5, 0.75, 1.0 };
foreach (var cut in cuts)
{
    var rx = new AmsatEaReceiver(rate, baud, cut); var n = 0;
    rx.OnSyncDebug = (d, inv) => { if (Environment.GetEnvironmentVariable("DBG") == "1") Console.WriteLine($"   sync{(inv ? " inv" : "")}: {Convert.ToHexString(d)}"); };
    rx.OnFrame = f => { if (n++ < 6) Console.WriteLine("  " + f); };
    rx.Process(audio); rx.Finish();
    Console.WriteLine($"{Path.GetFileName(args[0])} {baud} bit/s taglio {cut}: sync {rx.SyncHits}, pacchetti con CRC giusto {rx.Frames}");
}

// synthetic round trip: every AMSAT-EA reference packet is scrambled, framed, sent as FSK (FM discriminator levels) with noise, and decoded again
void Synth(string refDir)
{
    var rnd = new Random(7); var okAll = 0; var total = 0;
    foreach (var (baud, sizeByte) in new[] { (200, false), (800, true) })
    foreach (var f in Directory.GetFiles(refDir, "*.txt", SearchOption.AllDirectories))
    {
        if (f.Contains("src_") ) continue;
        var plain = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), @"[0-9A-Fa-f]{2}").Select(m => Convert.ToByte(m.Value, 16)).ToArray();
        if (plain.Length < 9 || (plain[0] >> 4) == 0 || (plain[0] >> 4) is 10 or 11 or 13) continue;      // types 10, 11, 13 of HADES-SA (SSDV, voice, PN9 test) carry no CRC-16: not covered
        var isSa = f.Contains("HADES-SA"); if (isSa != sizeByte) continue;
        var air = (byte[])plain.Clone(); AmsatEa.Scramble(air, 1, air.Length - 2);
        var bytes = new List<byte>(); for (var i = 0; i < 16; i++) bytes.Add(0xAA); bytes.Add(0xBF); bytes.Add(0x35); if (sizeByte) bytes.Add((byte)air.Length); bytes.AddRange(air); for (var i = 0; i < 4; i++) bytes.Add(0xAA);
        var bits = new List<bool>(); for (var i = 0; i < 40; i++) bits.Add(i % 2 == 0);                       // lead-in
        foreach (var by in bytes) for (var k = 7; k >= 0; k--) bits.Add((by >> k & 1) != 0);
        for (var i = 0; i < 40; i++) bits.Add(i % 2 == 0);
        const int rate = 48000; var per = rate / (double)baud; var n = (int)(bits.Count * per); var a = new float[n];
        for (var i = 0; i < n; i++) a[i] = (bits[Math.Min(bits.Count - 1, (int)(i / per))] ? 0.6f : -0.6f) + (float)((rnd.NextDouble() - 0.5) * 0.9);
        var rx = new AmsatEaReceiver(rate, baud); AmsatEa.Frame? got = null; rx.OnFrame = fr => got = fr; rx.Process(a); rx.Finish();
        total++; var ok = got != null && got.Body.SequenceEqual(plain); if (ok) okAll++;
        Console.WriteLine($"{baud} bit/s {Path.GetFileName(f),-28} {plain.Length,4} byte: {(ok ? "ok" : "ERRORE")}{(got != null && !ok ? " (CRC ok, contenuto diverso)" : "")}");
    }
    Console.WriteLine($"{okAll}/{total} pacchetti di riferimento ritrovati dopo il giro completo");
}

// through the whole amateur-satellite bank (SatHamLive), as the Satellite tab uses it
void ViaBank(string refDir)
{
    var rnd = new Random(3); var bits = new List<bool>();
    foreach (var f in Directory.GetFiles(refDir, "*.txt"))
    {
        var plain = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), @"[0-9A-Fa-f]{2}").Select(m => Convert.ToByte(m.Value, 16)).ToArray();
        var air = (byte[])plain.Clone(); AmsatEa.Scramble(air, 1, air.Length - 2);
        var bytes = new List<byte>(); for (var i = 0; i < 16; i++) bytes.Add(0xAA); bytes.Add(0xBF); bytes.Add(0x35); bytes.AddRange(air);
        for (var i = 0; i < 200; i++) bits.Add(rnd.Next(2) == 0);
        foreach (var by in bytes) for (var k = 7; k >= 0; k--) bits.Add((by >> k & 1) != 0);
    }
    const int rate = 48000; var per = rate / 200.0; var a = new short[(int)(bits.Count * per)];
    for (var i = 0; i < a.Length; i++) a[i] = (short)(((bits[Math.Min(bits.Count - 1, (int)(i / per))] ? 0.5 : -0.5) + (rnd.NextDouble() - 0.5) * 0.3) * 32767);
    var path = Path.Combine(Path.GetTempPath(), "amsatea_bank.wav");
    using (var w = new BinaryWriter(File.Create(path)))
    {
        w.Write("RIFF"u8.ToArray()); w.Write(36 + a.Length * 2); w.Write("WAVEfmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8.ToArray()); w.Write(a.Length * 2);
        foreach (var s in a) w.Write(s);
    }
    { var rx = new AmsatEaReceiver(rate, 200); var got = 0; rx.OnFrame = f => { got++; Console.Write(f.Type + " "); }; var fa = a.Select(s => s / 32768f).ToArray(); if (Environment.GetEnvironmentVariable("MEAN") == "1") { double m = 0; for (var i = 0; i < fa.Length; i++) { m += (fa[i] - m) * 0.0005; fa[i] = (float)(fa[i] - m); } } for (var i = 0; i < fa.Length; i += 4800) rx.Process(fa.AsSpan(i, Math.Min(4800, fa.Length - i))); rx.Finish(); Console.WriteLine($"ricevitore solo: {got} pacchetti"); }
    var lines = SatHamAudioFile.Decode(path); File.Delete(path);
    foreach (var l in lines.Where(l => l.StartsWith("AMSAT-EA"))) Console.WriteLine("  " + l[..Math.Min(150, l.Length)]);
    Console.WriteLine($"banco satelliti radioamatori: {lines.Count(l => l.StartsWith("AMSAT-EA"))} pacchetti AMSAT-EA su 12 (altri formati: {lines.Count(l => !l.StartsWith("AMSAT-EA"))})");
}
