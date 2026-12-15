using SDRCrew.Web.Services.Satellite;

// LrptBench file.raw rate [seconds] [skipSeconds]   (Gqrx float32 I/Q)

if (args[0] == "--synth")
{
    var rnd = new Random(1); var rs = new Ccsds.ReedSolomon(); var all = new List<byte>();
    for (var f = 0; f < 12; f++)
    {
        var body = new byte[1020]; var blk = new byte[892]; rnd.NextBytes(blk);
        var cws = new byte[4][]; for (var c = 0; c < 4; c++) { var d = new byte[223]; for (var i = 0; i < 223; i++) d[i] = blk[i * 4 + c]; cws[c] = rs.ToDual(rs.Encode(d)); }
        for (var i = 0; i < 255; i++) for (var c = 0; c < 4; c++) body[i * 4 + c] = cws[c][i];
        Ccsds.Randomize(body);
        all.Add(0x1A); all.Add(0xCF); all.Add(0xFC); all.Add(0x1D); all.AddRange(body);
    }
    var bits = new byte[all.Count * 8]; for (var i = 0; i < all.Count; i++) for (var k = 0; k < 8; k++) bits[i * 8 + k] = (byte)((all[i] >> (7 - k)) & 1);
    var sym = Ccsds.Conv.Encode(bits);
    var variant = int.Parse(args[1]); var gn = new Random(2);
    var srails = new List<float>(); srails.Add(0.3f); // odd start offset
    for (var i = 0; i < sym.Length; i += 2)
    {
        float a = sym[i] == 1 ? 1 : -1, b = sym[i + 1] == 1 ? 1 : -1;
        // inverse of the transforms in LrptFrameSync.Map
        float x, y; switch (variant) { case 0: x = a; y = b; break; case 1: x = b; y = -a; break; case 2: x = -a; y = -b; break; case 3: x = -b; y = a; break; case 4: x = b; y = a; break; case 5: x = -a; y = b; break; case 6: x = -b; y = -a; break; default: x = a; y = -b; break; }
        srails.Add(x + (float)(gn.NextDouble() - 0.5) * 0.6f); srails.Add(y + (float)(gn.NextDouble() - 0.5) * 0.6f);
    }
    var sy = new LrptFrameSync { Log = s => Console.WriteLine("  " + s), Differential = false }; var got = 0; sy.OnFrame = f => got++;
    sy.Push(srails); Console.WriteLine($"synth variante {variant}: {got} frame, buoni {sy.FramesGood} cattivi {sy.FramesBad}");
    return;
}
if (args[0].EndsWith(".cu8"))
{
    var rr = LrptNative.DecodeCu8(args[0], int.Parse(args[1]), 72000, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0]))!, "cu8out"), s => Console.Write("\u000d" + s), s => Console.WriteLine("  " + s));
    Console.WriteLine();
    Console.WriteLine($"{rr.FramesGood} buoni, {rr.FramesBad} cattivi, {rr.Segments} segmenti, {rr.Locks} agganci");
    foreach (var im in rr.Images) Console.WriteLine(im);
    return;
}
var path = args[0]; var rate = double.Parse(args[1]); var secs = args.Length > 2 ? double.Parse(args[2]) : 1e9; var skip = args.Length > 3 ? double.Parse(args[3]) : 0;
var demod = new LrptDemod(rate); var sync = new LrptFrameSync { Log = s => Console.WriteLine("  " + s) };
var dump = args.Length > 4 ? args[4] : null; var dumpList = new List<float>();
var frames = new List<byte[]>(); var img = new LrptImage(); sync.OnFrame = f => { frames.Add(f); img.PushFrame(f); };
using var fs = File.OpenRead(path); fs.Seek((long)(skip * rate) * 8, SeekOrigin.Begin);
var chunk = (int)rate; { var probe = new byte[(int)rate * 8]; var pf = new float[(int)rate * 2]; var got = fs.Read(probe, 0, probe.Length); Buffer.BlockCopy(probe, 0, pf, 0, got); Console.WriteLine("offset stimato: " + LrptDemod.EstimateOffset(pf, rate).ToString("0.0") + " Hz"); fs.Seek((long)(skip * rate) * 8, SeekOrigin.Begin); } var bytes = new byte[chunk * 8]; var fl = new float[chunk * 2]; var rails = new List<float>();
var sw = System.Diagnostics.Stopwatch.StartNew(); var t = 0;
while (t < secs)
{
    var n = fs.Read(bytes, 0, bytes.Length); if (n < 8) break;
    Buffer.BlockCopy(bytes, 0, fl, 0, n);
    demod.Push(fl.AsSpan(0, n / 4), rails);
    if (rails.Count > 0) { var neg = 0; foreach (var v in rails) if (v < 0) neg++; }
    if (dump != null) dumpList.AddRange(rails);
    sync.Push(rails); t++;
    if (t % 10 == 0 || secs <= 12) Console.WriteLine($"t={t}s carrier={demod.CarrierHz:0} Hz  lock={demod.LockQuality:0.00} adj={demod.TimingAdj:0.0000}  frames good={sync.FramesGood} bad={sync.FramesBad} resync={sync.Resyncs}  ({sw.Elapsed.TotalSeconds:0.0}s)");
}
if (dump != null) { var ba = new byte[dumpList.Count * 4]; Buffer.BlockCopy(dumpList.ToArray(), 0, ba, 0, ba.Length); File.WriteAllBytes(dump, ba); }
Console.WriteLine($"Pacchetti {img.Packets}, segmenti {img.Segments}, scartati {img.BadSegments}, perdite {img.PacketsLost}");
foreach (var fpath in img.Save(Path.GetDirectoryName(path)!, "meteor")) Console.WriteLine(fpath);
Console.WriteLine($"Fine: {sync.FramesGood} frame buoni, {sync.FramesBad} cattivi, {sync.Resyncs} agganci");
if (frames.Count > 0) { Console.WriteLine("Primo frame: " + BitConverter.ToString(frames[0], 0, 32)); File.WriteAllBytes(Path.ChangeExtension(path, ".frames"), frames.SelectMany(x => x).ToArray()); }
