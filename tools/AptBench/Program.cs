using SDRCrew.Web.Services.Satellite;

// AptBench file.wav|file.cu8 outFolder [iqRate]      /      AptBench --mkiq file.wav out.cu8   (FM-modulates a recorded audio into a noisy 288 kS/s IQ file, +9 kHz off)
if (args[0] == "--mkiq")
{
    var bb = File.ReadAllBytes(args[1]); var p2 = 12; float[]? au = null; var sr = 0;
    while (p2 + 8 <= bb.Length)
    {
        var id = System.Text.Encoding.ASCII.GetString(bb, p2, 4); var len = BitConverter.ToInt32(bb, p2 + 4);
        if (id == "fmt ") sr = BitConverter.ToInt32(bb, p2 + 12);
        if (id == "data") { len = Math.Min(len, bb.Length - p2 - 8); au = new float[len / 2]; for (var i = 0; i < au.Length; i++) au[i] = BitConverter.ToInt16(bb, p2 + 8 + i * 2) / 32768f; break; }
        p2 += 8 + len + (len & 1);
    }
    var a288 = AptDecoder.Resample(au!, sr, 288000.0);
    var peak = a288.Max(Math.Abs); var rnd = new Random(3); double ph = 0;
    var o = new byte[a288.Length * 2];
    for (var i = 0; i < a288.Length; i++)
    {
        ph += 2 * Math.PI * (9000 + 17000 * a288[i] / peak) / 288000.0;
        var re = 0.5 * Math.Cos(ph) + (rnd.NextDouble() - 0.5) * 0.25; var im = 0.5 * Math.Sin(ph) + (rnd.NextDouble() - 0.5) * 0.25;
        o[i * 2] = (byte)Math.Clamp(127.5 + re * 127, 0, 255); o[i * 2 + 1] = (byte)Math.Clamp(127.5 + im * 127, 0, 255);
    }
    File.WriteAllBytes(args[2], o); return;
}
var input = args[0]; var outDir = args[1];
float[] audio; double rate;
if (input.EndsWith(".cu8", StringComparison.OrdinalIgnoreCase)) { audio = AptDecoder.AudioFromIq(input, args.Length > 2 ? int.Parse(args[2]) : 288000); rate = 20800; }
else
{
    var b = File.ReadAllBytes(input); var pos = 12; var fmtRate = 0; var ch = 1; float[]? a = null;
    while (pos + 8 <= b.Length)
    {
        var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
        if (id == "fmt ") { ch = BitConverter.ToInt16(b, pos + 10); fmtRate = BitConverter.ToInt32(b, pos + 12); }
        if (id == "data")
        {
            len = Math.Min(len, b.Length - pos - 8); var n = len / 2 / ch; a = new float[n];
            for (var i = 0; i < n; i++) a[i] = BitConverter.ToInt16(b, pos + 8 + i * 2 * ch) / 32768f;
            break;
        }
        pos += 8 + len + (len & 1);
    }
    audio = a ?? throw new Exception("no data chunk"); rate = fmtRate;
}
var sw = System.Diagnostics.Stopwatch.StartNew();
var r = AptDecoder.DecodeAudio(audio, rate);
Console.WriteLine($"{r.Lines} righe, {r.SyncedLines} agganciate, calibrato dalle barre: {r.Calibrated} (canale A {r.ChannelA}, B {r.ChannelB}), correlazione media {r.MeanSyncCorrelation:0.00}  ({sw.Elapsed.TotalSeconds:0.0} s)");
foreach (var f in AptDecoder.SavePictures(r, outDir)) Console.WriteLine(f);
