using SDRCrew.Web.Services.Satellite;

// TlmBench dir   dumps decoded frames (hex) of the recordings used to check telemetry layouts: GOMX-3, VZLUSat-2, Koyo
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
{
    var a = Load(Path.Combine(dir, "gomx_3.wav"), out var r); var rx = new Ax100RsAudioReceiver(r, 19200); var seen = new HashSet<string>();
    rx.OnFrame = (d, c) => { if (seen.Add(Convert.ToHexString(d))) Console.WriteLine("gomx3 " + Convert.ToHexString(d)); }; rx.Process(a);
}
foreach (var baud in new[] { 9600, 4800 })
{
    var a = Load(Path.Combine(dir, "vzlusat2.wav"), out var r); var rx = new Ax100AudioReceiver(r, baud); var seen = new HashSet<string>();
    rx.OnFrame = (d, c) => { if (seen.Add(Convert.ToHexString(d))) Console.WriteLine($"vzlu{baud} " + Convert.ToHexString(d)); }; rx.Process(a);
}
{
    var a = Load(Path.Combine(dir, "koyo.wav"), out var r); var rx = new FskPacketEnsemble(r, 9600); var seen = new HashSet<string>();
    rx.OnFrame = (f, s) => { if (seen.Add(Convert.ToHexString(f))) Console.WriteLine("koyo " + Convert.ToHexString(f)); }; rx.Process(a);
}

// telemetry text of the frames above through the program's own formats
var shown = new HashSet<string>();
foreach (var line in File.Exists(Path.Combine(dir, "..", "tlm_frames.txt")) ? File.ReadAllLines(Path.Combine(dir, "..", "tlm_frames.txt")) : Array.Empty<string>())
{
    var p = line.Split(' '); if (p.Length < 2) continue; var frame = Convert.FromHexString(p[1].Trim());
    var t = p[0] == "koyo" ? SatTelemetry.Describe(frame) : SatTelemetry.DescribeCsp(frame);
    if (t.Count > 0 && shown.Add(p[0] + (frame.Length > 100 ? "L" : "S"))) { Console.WriteLine("== " + p[0] + " (" + frame.Length + " byte)"); foreach (var x in t) Console.WriteLine(x); }
}

// IQ path check: the audio of a recording is frequency-modulated onto a 288 kS/s u8 file and run through SatIqPostDecoder (the app's file decoder)
if (args.Length > 1)
{
    var a = Load(Path.Combine(dir, args[1] + ".wav"), out var r); if (r != 48000) { Console.WriteLine("serve un file a 48 kHz"); return; }
    var peak = a.Max(Math.Abs); var iq = new byte[a.Length * 6 * 2]; double ph = 0; var rnd = new Random(1);
    for (var k = 0; k < a.Length; k++) for (var j = 0; j < 6; j++)
    {
        ph += a[k] / peak * 0.05; var n = (a.Length * 6) > 0 ? 0 : 0;
        var idx = (k * 6 + j) * 2; iq[idx] = (byte)Math.Clamp(127.5 + 100 * Math.Cos(ph) + rnd.NextDouble() * 4, 0, 255); iq[idx + 1] = (byte)Math.Clamp(127.5 + 100 * Math.Sin(ph) + rnd.NextDouble() * 4, 0, 255);
    }
    var tmp = Path.Combine(Path.GetTempPath(), "tlm_fm.cu8"); File.WriteAllBytes(tmp, iq);
    var res = SatIqPostDecoder.Decode(tmp, Path.Combine(Path.GetTempPath(), "tlm_fm_out"));
    Console.WriteLine(res.Report);
    var pk = Path.Combine(Path.GetTempPath(), "tlm_fm_out", "packets.txt"); if (File.Exists(pk)) foreach (var l in File.ReadLines(pk).Take(14)) Console.WriteLine(l.Length > 150 ? l[..150] : l);
}
