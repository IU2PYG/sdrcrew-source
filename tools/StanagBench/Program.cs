using System.Text;
using SDRCrew.Web.Services.Modes;

// STANAG 4285 bench.
//   StanagBench file.wav     feeds a mono 16-bit 8 kHz WAV to the decoder and prints decoded text (status lines go to stderr)
//   StanagBench --framing    self-test of the text-framing detector on synthetic streams, plus a false-positive run on random bits
if (args.Length > 0 && args[0] == "--framing") { Framing(); return; }

var data = File.ReadAllBytes(args[0]);
var pcm = new short[(data.Length - 44) / 2];
Buffer.BlockCopy(data, 44, pcm, 0, pcm.Length * 2);
var dec = new Stanag4285Decoder();
long pos = 0;
dec.Info += s => Console.Error.WriteLine($"[{pos / 8000.0,7:0.0}s] {s}");
dec.Text += s => Console.Write(s);
for (pos = 0; pos < pcm.Length; pos += 800) dec.Feed(pcm.AsSpan((int)pos, (int)Math.Min(800, pcm.Length - pos)));
Console.WriteLine();

static void Framing()
{
    const string msg = "TO ALL STATIONS THE WEATHER FOR THE COMING NIGHT IS CLEAR WITH LIGHT WINDS FROM THE WEST AND A TEMPERATURE OF ABOUT TEN DEGREES"+"\r\n"+"THE VESSEL WILL ARRIVE IN THE PORT OF GENOA ON TUESDAY MORNING AND WILL LEAVE AGAIN IN THE EVENING AFTER THE LOADING IS FINISHED"+"\r\n"+"THIS IS THE END OF THE MESSAGE NNNN"+"\r\n";
    var rng = new Random(7);
    var fail = 0;
    string Run(List<byte> bits)
    {
        var f = new FramedText(); var sb = new StringBuilder();
        foreach (var b in bits) f.Add(b, s => sb.Append(s));
        return sb.ToString();
    }
    List<byte> Noise(int n) { var l = new List<byte>(); for (var i = 0; i < n; i++) l.Add((byte)rng.Next(2)); return l; }
    void Async(List<byte> o, int[] bitsLsb, int dataBits, int parity, bool msb, bool inv, int stop)
    {
        var fr = new List<byte> { 0 };
        for (var k = 0; k < dataBits; k++) fr.Add((byte)(msb ? bitsLsb[dataBits - 1 - k] : bitsLsb[k]));
        if (parity != 0) { var ones = bitsLsb.Take(dataBits).Sum(); fr.Add((byte)(parity == 1 ? ones & 1 : 1 - (ones & 1))); }
        for (var s = 0; s < stop; s++) fr.Add(1);
        foreach (var b in fr) o.Add((byte)(inv ? 1 - b : b));
        if (rng.Next(4) == 0) o.Add((byte)(inv ? 0 : 1));        // an occasional extra idle bit
    }
    int[] ToBits(int v, int n) => Enumerable.Range(0, n).Select(k => (v >> k) & 1).ToArray();
    void Check(string name, List<byte> bits, string expect)
    {
        var got = Run(bits);
        var ok = got.Contains(expect);
        if (!ok) fail++;
        Console.WriteLine($"{(ok ? "OK  " : "FAIL"),-5}{name,-34} {(ok ? "" : got.Replace("\r", "").Replace("\n", "|"))}");
    }
    const string Ltrs = "\0E\nA SIU\rDRJNFCKTZLWHYPQOBG\0MXV\0";
    foreach (var inv in new[] { false, true })
    foreach (var msb in new[] { false, true })
    {
        // ITA2 5N1 and 5N2
        foreach (var stop in new[] { 1, 2 })
        {
            var o = Noise(97);
            for (var rep = 0; rep < 3; rep++)
            {
                foreach (var ch in msg) { var i = Ltrs.IndexOf(ch); if (i < 0) continue; Async(o, ToBits(i, 5), 5, 0, msb, inv, stop); }
                for (var k = 0; k < 20; k++) Async(o, ToBits(31, 5), 5, 0, msb, inv, stop);
            }
            Check($"ITA2 5N{stop}{(msb ? " msb" : "")}{(inv ? " inv" : "")}", o, "IN THE EVENING AFTER THE LOADING");
        }
        foreach (var d in new[] { 7, 8 })
        foreach (var par in new[] { 0, 1, 2 })
        {
            var o = Noise(131);
            for (var rep = 0; rep < 3; rep++) foreach (var ch in msg) Async(o, ToBits(ch, d), d, par, msb, inv, 1);
            Check($"ASCII {d}{"NEO"[par]}1{(msb ? " msb" : "")}{(inv ? " inv" : "")}", o, "IN THE EVENING AFTER THE LOADING");
        }
    }
    foreach (var msb in new[] { false, true })
    foreach (var al in new[] { 0, 3, 5 })
    {
        var o = Noise(al + 64);
        for (var rep = 0; rep < 3; rep++) foreach (var ch in msg) for (var k = 0; k < 8; k++) o.Add((byte)(msb ? (ch >> (7 - k)) & 1 : (ch >> k) & 1));
        Check($"ASCII 8 sync{(msb ? " msb" : "")} align {al}", o, "IN THE EVENING AFTER THE LOADING");
    }
    // false positives on random bits
    long locks = 0; var fr = new FramedText();
    long n = 40_000_000;
    for (long i = 0; i < n; i++) { fr.Add((byte)rng.Next(2), s => { if (s.StartsWith("[")) locks++; }); if (!fr.Active) continue; }
    Console.WriteLine($"random bits: {n:N0}, false locks: {locks}");
    Console.WriteLine(fail == 0 ? "ALL OK" : $"{fail} FAILED");
}
