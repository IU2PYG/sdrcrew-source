using SDRCrew.Web.Services.DigitalVoice;

// How fast and how right the native "auto" digital voice decoding is.
// DvIdentBench [--snr dB] [--offset Hz] [--filter] [--no-afc] [--show-afc] [--fmout folder] <file or folder>...   files: .wav (48 kHz mono FM-demodulated audio), .cs16 / .cf32 (48 kHz baseband)
double? snr = null; double offset = 0; string? fmOut = null; var noAfc = false; var filter = false; var showAfc = false; var files = new List<string>();
for (var a = 0; a < args.Length; a++)
{
    if (args[a] == "--snr") snr = double.Parse(args[++a], System.Globalization.CultureInfo.InvariantCulture);
    else if (args[a] == "--offset") offset = double.Parse(args[++a], System.Globalization.CultureInfo.InvariantCulture);
    else if (args[a] == "--fmout") fmOut = args[++a];
    else if (args[a] == "--no-afc") noAfc = true;
    else if (args[a] == "--filter") filter = true;
    else if (args[a] == "--show-afc") showAfc = true;
    else files.Add(args[a]);
}
foreach (var path in files.SelectMany(a => Directory.Exists(a) ? Directory.GetFiles(a).OrderBy(x => x).ToArray() : new[] { a }))
{
    var ext = Path.GetExtension(path).ToLowerInvariant();
    float[] i, q;
    if (ext == ".wav")
    {
        var x = ReadWav(path, out var channels);
        if (channels == 2) { i = x.Where((_, k) => k % 2 == 0).ToArray(); q = x.Where((_, k) => k % 2 == 1).ToArray(); }
        else (i, q) = Modulate(x);
    }
    else if (ext == ".iq")   // dsd-neo capture: 48 kHz cu8 baseband
    {
        var b = File.ReadAllBytes(path); var n = b.Length / 2; i = new float[n]; q = new float[n];
        for (var k = 0; k < n; k++) { i[k] = (b[2 * k] - 127.5f) / 127.5f; q[k] = (b[2 * k + 1] - 127.5f) / 127.5f; }
    }
    else if (ext is ".cs16" or ".cf32")
    {
        var b = File.ReadAllBytes(path); var n = b.Length / (ext == ".cs16" ? 4 : 8); i = new float[n]; q = new float[n];
        for (var k = 0; k < n; k++)
        {
            i[k] = ext == ".cs16" ? BitConverter.ToInt16(b, 4 * k) / 32768f : BitConverter.ToSingle(b, 8 * k);
            q[k] = ext == ".cs16" ? BitConverter.ToInt16(b, 4 * k + 2) / 32768f : BitConverter.ToSingle(b, 8 * k + 4);
        }
    }
    else continue;
    if (snr != null || offset != 0) Degrade(i, q, snr, offset);
    if (fmOut != null) WriteFm(Path.Combine(fmOut, Path.GetFileNameWithoutExtension(path) + ".wav"), i, q);
    var now = 0.0; double? audioAt = null; double audioSec = 0;
    var lines = new List<(double t, string s)>(); var seen = new HashSet<string>();
    var p = new NativeDvPipeline(s => { var kind = System.Text.RegularExpressions.Regex.Replace(s, @"\d+", "#"); if (seen.Add(kind)) lines.Add((now, s)); },
        (slot, tgt, src) => { if (seen.Add($"DMRCALL{slot}")) lines.Add((now, $"DMR call {src} -> {tgt} slot {slot}")); },
        pcm => { audioAt ??= now; audioSec += pcm.Length / 8000.0; });
    const int block = 480;
    var chain = new ChannelChain(!noAfc, snr != null || offset != 0 || filter);
    var bi = new float[block]; var bq = new float[block];
    for (var k = 0; k + block <= i.Length; k += block) { now = (k + block) / 48000.0; chain.Run(i.AsSpan(k, block), q.AsSpan(k, block), bi, bq); p.Process(bi, bq); }
    if (showAfc) Console.WriteLine($"   correzione {chain.CorrectionHz:0} Hz");
    Console.WriteLine($"== {Path.GetFileName(path)}  {i.Length / 48000.0:0.0} s | audio {(audioAt is { } a ? $"da {a:0.00} s, {audioSec:0.0} s" : "nessuno")} | frame DMR {p.DmrFrames} P25 {p.P25Frames} NXDN {p.NxdnFrames} YSF {p.YsfFrames} D-STAR {p.DStarFrames} M17 {p.M17Frames} dPMR {p.DpmrFrames} P25p2 {p.P25Phase2Frames} EDACS {p.EdacsFrames} PV {p.ProVoiceFrames} X2 {p.X2TdmaFrames}");
    foreach (var (t, s) in lines.Take(6)) Console.WriteLine($"   {t,6:0.00} s  {s}");
}

// noise (signal to noise ratio measured in a 12.5 kHz channel) and a tuning error; the channel filter comes after, in ChannelChain, as in the app
static void Degrade(float[] i, float[] q, double? snr, double offset)
{
    var rnd = new Random(7);
    double power = 0; for (var n = 0; n < i.Length; n++) power += i[n] * i[n] + q[n] * q[n]; power /= i.Length;
    var sigma = snr is { } db ? Math.Sqrt(power / Math.Pow(10, db / 10) * (48000.0 / 12500.0) / 2) : 0;
    for (var n = 0; n < i.Length; n++)
    {
        var w = 2 * Math.PI * offset * n / 48000.0; var c = Math.Cos(w); var s = Math.Sin(w);
        var re = i[n] * c - q[n] * s; var im = i[n] * s + q[n] * c;
        var r = sigma * Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())); var th = 2 * Math.PI * rnd.NextDouble();
        i[n] = (float)(re + r * Math.Cos(th)); q[n] = (float)(im + r * Math.Sin(th));
    }
}

static void WriteFm(string path, float[] i, float[] q)
{
    using var bw = new BinaryWriter(File.Create(path)); var len = i.Length * 2;
    bw.Write("RIFF"u8.ToArray()); bw.Write(36 + len); bw.Write("WAVEfmt "u8.ToArray()); bw.Write(16); bw.Write((short)1); bw.Write((short)1); bw.Write(48000); bw.Write(96000); bw.Write((short)2); bw.Write((short)16); bw.Write("data"u8.ToArray()); bw.Write(len);
    float pr = 0, pi = 0;
    for (var n = 0; n < i.Length; n++)
    {
        var d = Math.Atan2(q[n] * pr - i[n] * pi, i[n] * pr + q[n] * pi); pr = i[n]; pi = q[n];
        bw.Write((short)Math.Clamp(d / (2 * Math.PI) * 48000 / 5000 * 32767, -32767, 32767));
    }
}

static float[] ReadWav(string path, out int channels)
{
    var b = File.ReadAllBytes(path); var k = 12; channels = BitConverter.ToInt16(b, 22);
    while (System.Text.Encoding.ASCII.GetString(b, k, 4) != "data") k += 8 + BitConverter.ToInt32(b, k + 4);
    var len = Math.Min(BitConverter.ToInt32(b, k + 4), b.Length - k - 8) / 2; var x = new float[len];
    for (var n = 0; n < len; n++) x[n] = BitConverter.ToInt16(b, k + 8 + 2 * n) / 32768f;
    return x;
}

// FM demodulated audio back to a baseband signal (half scale = 2.5 kHz of deviation), with a little noise
static (float[], float[]) Modulate(float[] audio)
{
    var i = new float[audio.Length]; var q = new float[audio.Length]; var ph = 0.0; var rnd = new Random(1);
    for (var n = 0; n < audio.Length; n++)
    {
        ph += 2 * Math.PI * audio[n] * 5000.0 / 48000.0;
        i[n] = (float)(Math.Cos(ph) + 0.01 * (rnd.NextDouble() - 0.5)); q[n] = (float)(Math.Sin(ph) + 0.01 * (rnd.NextDouble() - 0.5));
    }
    return (i, q);
}

// What the app does in front of the receivers: mixer (moved by the automatic frequency correction) and 7.5 kHz channel filter.
sealed class ChannelChain
{
    private const int Taps = 101;
    private readonly bool _afc, _filter; private readonly double[] _h = new double[Taps]; private readonly float[] _hi = new float[Taps], _hq = new float[Taps]; private int _pos; private double _phase;
    private readonly CarrierCentering _centre = new();
    public double CorrectionHz => _centre.CorrectionHz;

    public ChannelChain(bool afc, bool filter)
    {
        _afc = afc; _filter = filter; double sum = 0;
        for (var k = 0; k < Taps; k++)
        {
            var m = k - Taps / 2; var fc = 7500.0 / 48000.0;
            _h[k] = (m == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * m) / (Math.PI * m)) * (0.54 - 0.46 * Math.Cos(2 * Math.PI * k / (Taps - 1))); sum += _h[k];
        }
        for (var k = 0; k < Taps; k++) _h[k] /= sum;
    }

    public void Run(ReadOnlySpan<float> i, ReadOnlySpan<float> q, float[] oi, float[] oq)
    {
        for (var n = 0; n < i.Length; n++)
        {
            _phase -= 2 * Math.PI * _centre.CorrectionHz / 48000.0;
            var c = Math.Cos(_phase); var s = Math.Sin(_phase);
            var re = (float)(i[n] * c - q[n] * s); var im = (float)(i[n] * s + q[n] * c);
            if (!_filter) { oi[n] = re; oq[n] = im; continue; }
            _hi[_pos] = re; _hq[_pos] = im; _pos = (_pos + 1) % Taps;
            double a = 0, b = 0; var p = _pos;
            for (var k = 0; k < Taps; k++) { a += _h[k] * _hi[p]; b += _h[k] * _hq[p]; if (++p == Taps) p = 0; }
            oi[n] = (float)a; oq[n] = (float)b;
        }
        if (_afc) _centre.Process(oi.AsSpan(0, i.Length), oq.AsSpan(0, i.Length));
    }
}
