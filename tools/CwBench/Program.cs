using System.Globalization;
using System.Text;
using SDRCrew.Web.Services.Modes;

// CW benchmark: classic decoder (CwDecoder) against the neural one (CwNeuralDecoder) on the same audio.
//   CwBench                       synthetic matrix (speed x tone x SNR, optional QSB and uneven keying)
//   CwBench file.wav [reference]  decode a recording (any rate, mono or stereo PCM) and, with a reference text, give the error
//   CwBench --quick               short matrix for a fast check

const int Rate = 8000;                                   // the SDR audio chain feeds the decoders at 8 kHz
var morse = new Dictionary<char, string>
{
    ['A'] = ".-", ['B'] = "-...", ['C'] = "-.-.", ['D'] = "-..", ['E'] = ".", ['F'] = "..-.", ['G'] = "--.", ['H'] = "....",
    ['I'] = "..", ['J'] = ".---", ['K'] = "-.-", ['L'] = ".-..", ['M'] = "--", ['N'] = "-.", ['O'] = "---", ['P'] = ".--.",
    ['Q'] = "--.-", ['R'] = ".-.", ['S'] = "...", ['T'] = "-", ['U'] = "..-", ['V'] = "...-", ['W'] = ".--", ['X'] = "-..-",
    ['Y'] = "-.--", ['Z'] = "--..", ['0'] = "-----", ['1'] = ".----", ['2'] = "..---", ['3'] = "...--", ['4'] = "....-",
    ['5'] = ".....", ['6'] = "-....", ['7'] = "--...", ['8'] = "---..", ['9'] = "----.", ['.'] = ".-.-.-", [','] = "--..--",
    ['?'] = "..--..", ['/'] = "-..-.",
};

if (args.Length >= 1 && File.Exists(args[0])) { FileMode(args[0], args.Length > 1 ? args[1] : null); return; }
Matrix(args.Contains("--quick"));

void Matrix(bool quick)
{
    var texts = new[] { "CQ CQ CQ DE IU2PYG IU2PYG PSE K", "TNX FER QSO UR RST 579 NAME PAOLO QTH MILANO 73 ES GL", "THE QUICK BROWN FOX JUMPS OVER 12 LAZY DOGS" };
    var wpms = quick ? new[] { 18 } : new[] { 12, 20, 28 };
    var tones = quick ? new[] { 700.0 } : new[] { 600.0, 900.0 };
    var snrs = quick ? new[] { 20.0, 0.0, -5.0 } : new[] { 20.0, 10.0, 5.0, 0.0, -5.0 };
    var variants = quick ? new[] { (qsb: false, uneven: false) } : new[] { (qsb: false, uneven: false), (qsb: true, uneven: false), (qsb: false, uneven: true) };
    var rng = new Random(1234);
    var sumC = new Dictionary<string, (double c, double n, int k)>();
    Console.WriteLine($"{"case",-34} {"CER classic",11} {"CER neural",11}");
    foreach (var wpm in wpms) foreach (var tone in tones) foreach (var snr in snrs) foreach (var v in variants)
    {
        double ec = 0, en = 0; string lastC = "", lastN = "";
        foreach (var text in texts)
        {
            var audio = Synth(text, wpm, tone, snr, v.qsb, v.uneven, rng);
            var (c, n) = (Classic(audio), Neural(audio));
            ec += Cer(text, c); en += Cer(text, n); lastC = c; lastN = n;
        }
        ec /= texts.Length; en /= texts.Length;
        var label = $"{wpm} wpm {tone:0} Hz {snr:+0;-0} dB{(v.qsb ? " QSB" : "")}{(v.uneven ? " uneven" : "")}";
        Console.WriteLine($"{label,-34} {ec,10:P0} {en,10:P0}");
        var key = $"SNR {snr:+0;-0} dB{(v.qsb ? " QSB" : "")}{(v.uneven ? " uneven" : "")}";
        sumC.TryGetValue(key, out var s); sumC[key] = (s.c + ec, s.n + en, s.k + 1);
    }
    Console.WriteLine("\nMean error by condition:");
    foreach (var kv in sumC) Console.WriteLine($"  {kv.Key,-24} classic {kv.Value.c / kv.Value.k,6:P0}   neural {kv.Value.n / kv.Value.k,6:P0}");
}

void FileMode(string path, string? reference)
{
    var (rate, samples) = ReadWav(path);
    var audio = Resample(samples, rate, Rate);
    Console.WriteLine($"{path}: {samples.Length / (double)rate:0.0} s at {rate} Hz");
    var c = Classic(audio); var n = Neural(audio);
    Console.WriteLine("classic: " + c); Console.WriteLine("neural : " + n);
    if (reference != null)
    {
        var r = File.Exists(reference) ? File.ReadAllText(reference) : reference;
        Console.WriteLine($"CER classic {Cer(r, c):P1}   neural {Cer(r, n):P1}");
    }
}

string Classic(short[] audio)
{
    var sb = new StringBuilder();
    using var d = new CwDecoder();
    d.Text += t => sb.Append(t);
    for (var i = 0; i < audio.Length; i += 1024) d.Feed(audio.AsSpan(i, Math.Min(1024, audio.Length - i)));
    d.Feed(new short[Rate * 2]);                           // trailing silence flushes the last letter
    return sb.ToString();
}

string Neural(short[] audio)
{
    var sb = new StringBuilder();
    using var d = new CwNeuralDecoder { Synchronous = true };
    d.Text += t => sb.Append(t);
    for (var i = 0; i < audio.Length; i += 1024) d.Feed(audio.AsSpan(i, Math.Min(1024, audio.Length - i)));
    d.Finish();
    return sb.ToString();
}

// ---- synthetic CW ------------------------------------------------------------------------------------

short[] Synth(string text, double wpm, double tone, double snrDb, bool qsb, bool uneven, Random rng)
{
    var dot = 1.2 / wpm;                                   // seconds per dot (PARIS)
    var keys = new List<(bool on, double len)> { (false, 1.0) };
    foreach (var word in text.Split(' '))
    {
        foreach (var ch in word)
        {
            if (!morse.TryGetValue(ch, out var code)) continue;
            foreach (var el in code)
            {
                keys.Add((true, dot * (el == '.' ? 1 : 3) * (uneven ? 0.75 + 0.5 * rng.NextDouble() : 1)));
                keys.Add((false, dot * (uneven ? 0.7 + 0.7 * rng.NextDouble() : 1)));
            }
            keys.Add((false, dot * 2 * (uneven ? 0.8 + 0.5 * rng.NextDouble() : 1)));          // letter gap = 3 dots (1 already added)
        }
        keys.Add((false, dot * 4 * (uneven ? 0.8 + 0.5 * rng.NextDouble() : 1)));              // word gap = 7 dots
    }
    keys.Add((false, 2.0));
    var total = (int)(keys.Sum(k => k.len) * Rate);
    var env = new double[total]; var pos = 0.0;
    foreach (var (on, len) in keys) { var n = (int)(len * Rate); for (var i = 0; i < n && (int)pos + i < total; i++) env[(int)pos + i] = on ? 1 : 0; pos += len * Rate; }
    var smooth = (int)(0.005 * Rate);                     // 5 ms rise/fall
    var sm = new double[total]; double acc = 0;
    for (var i = 0; i < total; i++) { acc += env[i] - (i >= smooth ? env[i - smooth] : 0); sm[i] = acc / smooth; }
    // noise: white, variance chosen so that the SNR is measured in a 2500 Hz bandwidth
    var amp = 1.0; var sigma = Math.Sqrt(amp * amp / 2 / Math.Pow(10, snrDb / 10) / (2500.0 / (Rate / 2.0)));
    var qsbDepth = qsb ? 0.9 : 0; var qsbPeriod = 6.0;
    var peak = amp + 5 * sigma; var scale = 12000 / peak;
    var o = new short[total];
    for (var i = 0; i < total; i++)
    {
        var t = i / (double)Rate;
        var fade = 1 - qsbDepth * 0.5 * (1 - Math.Cos(2 * Math.PI * t / qsbPeriod));
        var u1 = 1 - rng.NextDouble(); var u2 = rng.NextDouble();
        var noise = sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
        o[i] = (short)Math.Clamp((sm[i] * amp * fade * Math.Sin(2 * Math.PI * tone * t) + noise) * scale, -32767, 32767);
    }
    return o;
}

// ---- helpers -----------------------------------------------------------------------------------------

double Cer(string reference, string decoded)
{
    static string Norm(string s) => string.Join(' ', s.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    var a = Norm(reference); var b = Norm(decoded);
    if (a.Length == 0) return 0;
    var d = new int[a.Length + 1, b.Length + 1];
    for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
    for (var j = 0; j <= b.Length; j++) d[0, j] = j;
    for (var i = 1; i <= a.Length; i++) for (var j = 1; j <= b.Length; j++)
        d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
    return Math.Min(1.0, d[a.Length, b.Length] / (double)a.Length);
}

(int rate, float[] samples) ReadWav(string path)
{
    using var br = new BinaryReader(File.OpenRead(path));
    br.ReadBytes(12); int rate = 8000, ch = 1, bits = 16; float[] data = Array.Empty<float>();
    while (br.BaseStream.Position < br.BaseStream.Length - 8)
    {
        var id = new string(br.ReadChars(4)); var len = br.ReadInt32();
        if (id == "fmt ") { br.ReadInt16(); ch = br.ReadInt16(); rate = br.ReadInt32(); br.ReadInt32(); br.ReadInt16(); bits = br.ReadInt16(); br.ReadBytes(len - 16); }
        else if (id == "data")
        {
            var n = len / (bits / 8) / ch; data = new float[n];
            for (var i = 0; i < n; i++) { float s = 0; for (var c = 0; c < ch; c++) s += bits == 16 ? br.ReadInt16() / 32768f : bits == 8 ? (br.ReadByte() - 128) / 128f : br.ReadInt32() / 2147483648f; data[i] = s / ch; }
            break;
        }
        else br.ReadBytes(len);
    }
    return (rate, data);
}

short[] Resample(float[] x, int from, int to)
{
    var n = (int)((long)x.Length * to / from); var o = new short[n];
    for (var i = 0; i < n; i++) { var p = i * (double)from / to; var i0 = (int)p; var f = (float)(p - i0); var a = x[i0]; var b = x[Math.Min(i0 + 1, x.Length - 1)]; o[i] = (short)Math.Clamp((a + (b - a) * f) * 32767, -32768, 32767); }
    return o;
}
