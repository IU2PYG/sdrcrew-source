using System.Text;
using SDRCrew.Web.Services.Satellite;

// Synthetic narrow-IQ files (u8, 288 kS/s) to check SatIqPostDecoder: an AFSK 1200 AX.25 packet train on an FM carrier with Doppler offset
// and noise, and a keyed CW beacon off-centre.
const int Fs = 288_000;
var rnd = new Random(7);
var dir = args.Length > 0 ? args[0] : Path.GetTempPath();

byte[] Ax25(string src, string dst, string info)
{
    var l = new List<byte>();
    void Call(string c, bool last) { var s = c.PadRight(6); foreach (var ch in s) l.Add((byte)(ch << 1)); l.Add((byte)(0x60 | (last ? 1 : 0))); }
    Call(dst, false); Call(src, true); l.Add(0x03); l.Add(0xF0); l.AddRange(Encoding.ASCII.GetBytes(info));
    return l.ToArray();
}
ushort Crc(byte[] d) { ushort c = 0xFFFF; foreach (var b in d) { c ^= b; for (var k = 0; k < 8; k++) c = (ushort)((c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1); } return (ushort)~c; }
List<int> Bits(byte[] frame)
{
    var all = frame.Concat(new[] { (byte)(Crc(frame) & 0xFF), (byte)(Crc(frame) >> 8) }).ToArray();
    var bits = new List<int>();
    for (var i = 0; i < 40; i++) bits.AddRange(new[] { 0, 1, 1, 1, 1, 1, 1, 0 });      // flags
    var ones = 0;
    foreach (var b in all) for (var k = 0; k < 8; k++)
    { var bit = (b >> k) & 1; bits.Add(bit); if (bit == 1) { ones++; if (ones == 5) { bits.Add(0); ones = 0; } } else ones = 0; }
    for (var i = 0; i < 6; i++) bits.AddRange(new[] { 0, 1, 1, 1, 1, 1, 1, 0 });
    return bits;
}

void Write(string path, Func<int, (double, double)> gen, int n)
{
    var buf = new byte[n * 2];
    for (var i = 0; i < n; i++)
    {
        var (re, im) = gen(i);
        re += (rnd.NextDouble() - 0.5) * 0.12 + (rnd.NextDouble() - 0.5) * 0.12; im += (rnd.NextDouble() - 0.5) * 0.12 + (rnd.NextDouble() - 0.5) * 0.12;
        buf[i * 2] = (byte)Math.Clamp(127.5 + re * 100, 0, 255); buf[i * 2 + 1] = (byte)Math.Clamp(127.5 + im * 100, 0, 255);
    }
    File.WriteAllBytes(path, buf);
}

// 1) AFSK 1200 on FM (deviation 3 kHz), Doppler +2.4 kHz, three different packets
var pk = new List<int>();
foreach (var info in new[] { "!4530.00N/00900.00E-ISS TEST PACKET ONE", "!4530.00N/00900.00E-TELEM 12.3V 21C", ">SDRCrew synthetic", "\u0001\u0002\u0010 \u0003\u0010\u0000d\u0011\u0001" })
{ pk.AddRange(Bits(Ax25("IU2PYG", "APRS", info))); pk.AddRange(new int[1200]); }
// NRZI: 0 = change of tone
var nrzi = new List<int>(); var cur = 1; foreach (var b in pk) { if (b == 0) cur ^= 1; nrzi.Add(cur); }
var n1 = Fs * 1 + (int)((double)nrzi.Count / 1200 * Fs) + Fs / 2;
double phAfsk = 0, phCar = 0;
Write(Path.Combine(dir, "afsk.cu8"), i =>
{
    var idx = (int)((i - Fs / 4) * 1200L / Fs); double tone = 0;
    if (i >= Fs / 4 && idx < nrzi.Count) tone = nrzi[idx] == 1 ? 1200 : 2200;
    phAfsk += 2 * Math.PI * tone / Fs;
    var audio = tone > 0 ? Math.Sin(phAfsk) : 0;
    phCar += 2 * Math.PI * (2400 + 3000 * audio) / Fs;
    return (0.7 * Math.Cos(phCar), 0.7 * Math.Sin(phCar));
}, n1);

// 2) CW beacon at +17.3 kHz, 18 wpm, "CAS2T DE BG2TLM 123 456"
var morse = new Dictionary<char, string> { ['A'] = ".-", ['B'] = "-...", ['C'] = "-.-.", ['D'] = "-..", ['E'] = ".", ['G'] = "--.", ['L'] = ".-..", ['M'] = "--", ['T'] = "-", ['S'] = "...", ['2'] = "..---", ['1'] = ".----", ['3'] = "...--", ['4'] = "....-", ['5'] = ".....", ['6'] = "-...." };
var key = new List<bool>(); var dot = (int)(Fs * 1.2 / 18);
void Mark(int units) { for (var i = 0; i < units * dot; i++) key.Add(true); }
void Space(int units) { for (var i = 0; i < units * dot; i++) key.Add(false); }
Space(8);
for (var rep = 0; rep < 2; rep++)
{
    foreach (var w in "CAS2T DE BG2TLM 123 456".Split(' '))
    {
        foreach (var ch in w) { foreach (var s in morse[ch]) { Mark(s == '.' ? 1 : 3); Space(1); } Space(2); }
        Space(4);
    }
    Space(8);
}
double phCw = 0;
Write(Path.Combine(dir, "cw.cu8"), i => { phCw += 2 * Math.PI * 17300.0 / Fs; var a = i < key.Count && key[i] ? 0.5 : 0.0; return (a * Math.Cos(phCw), a * Math.Sin(phCw)); }, key.Count + Fs);

foreach (var f in new[] { "afsk.cu8", "cw.cu8" })
{
    var path = Path.Combine(dir, f);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var r = SatIqPostDecoder.Decode(path, Path.Combine(dir, "out_" + Path.GetFileNameWithoutExtension(f)));
    Console.WriteLine($"{f}: {r.Report}  ({sw.Elapsed.TotalSeconds:0.0} s)");
    if (r.CwText.Length > 0) Console.WriteLine("  CW: " + r.CwText);
    var pf = Path.Combine(dir, "out_" + Path.GetFileNameWithoutExtension(f), "packets.txt");
    if (File.Exists(pf)) foreach (var l in File.ReadAllLines(pf)) Console.WriteLine("  " + l);
}
