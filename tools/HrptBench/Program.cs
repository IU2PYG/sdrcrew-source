using SDRCrew.Web.Services.Satellite;

// HrptBench file.wav [outFolder]   16-bit stereo (I/Q) baseband recording of NOAA HRPT
var path = args[0]; var outDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "hrpt_out");
if (args.Length > 2 && args[2] == "mcu8") { var mm = MeteorHrpt.DecodeCu8(path, 3_000_000, outDir, null, Console.WriteLine); Console.WriteLine($"meteor cu8: righe {mm.Lines.Count}, immagini {mm.Images.Count}"); return; }
if (args.Length > 3 && args[2] == "gcu8") { var gg = GoesHritNative.DecodeCu8(path, double.Parse(args[3]), outDir, 927_000, 8, null, Console.WriteLine); Console.WriteLine($"goes cu8: VCDU {gg.Vcdus}, file {gg.Files}, immagini {gg.Images.Count}"); return; }
if (args.Length > 2 && args[2] == "cu8") { var rr = HrptNative.DecodeCu8(path, 3_000_000, outDir, null, Console.WriteLine); Console.WriteLine($"cu8: frame {rr.FramesTotal}, buoni {rr.FramesGood}, immagini {rr.Images.Count}"); return; }
var b = File.ReadAllBytes(path); var pos = 12; int rate = 3_000_000, ch = 2; int dataStart = 0, dataLen = 0;
while (pos + 8 <= b.Length)
{
    var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
    if (id == "fmt ") { ch = BitConverter.ToInt16(b, pos + 10); rate = BitConverter.ToInt32(b, pos + 12); }
    if (id == "data") { dataStart = pos + 8; dataLen = Math.Min(len, b.Length - dataStart); break; }
    pos += 8 + len + (len & 1);
}
var n = dataLen / 2 / ch; var i = new float[n]; var q = new float[n];
for (var k = 0; k < n; k++) { i[k] = BitConverter.ToInt16(b, dataStart + 4 * k) / 32768f; q[k] = BitConverter.ToInt16(b, dataStart + 4 * k + 2) / 32768f; }
Console.WriteLine($"{rate} Hz, {n} campioni ({n / (double)rate:0.00} s)");
var sw = System.Diagnostics.Stopwatch.StartNew();
if (args.Length > 2 && args[2] == "meteor")
{
    var m = MeteorHrpt.Decode(i, q, rate, outDir, "meteor", Console.WriteLine);
    Console.WriteLine($"Meteor: frame {m.Frames}, righe MSU-MR {m.Lines.Count}, immagini {m.Images.Count}");
    foreach (var l in m.Lines.Take(5)) Console.WriteLine($"   {l.Hour:00}:{l.Minute:00}:{l.Second:00} (ora di Mosca) satellite {l.Satellite}");
    return;
}
var r = HrptNative.Decode(i, q, rate, outDir, "hrpt", Console.WriteLine);
Console.WriteLine($"frame {r.FramesTotal}, con sincronismo esatto {r.FramesGood}, immagini {r.Images.Count}, {sw.Elapsed.TotalSeconds:0.0} s");
foreach (var f in r.Images) Console.WriteLine("  " + f);

if (args.Length > 2 && args[2] == "stream")
{
    // the same recording fed in 0.25 s pieces, as a dongle would deliver it
    var st = new HrptStream(rate) { ChunkSeconds = 1.5 }; var swS = System.Diagnostics.Stopwatch.StartNew();
    var piece = rate / 4; for (var o = 0; o + piece <= n; o += piece) { var pi = new float[piece]; var pq = new float[piece]; Array.Copy(i, o, pi, 0, piece); Array.Copy(q, o, pq, 0, piece); st.Push(pi, pq, piece); }
    Console.WriteLine($"flusso: frame {st.FramesTotal}, buoni {st.FramesGood}, riagganci {st.Relocks}, {swS.Elapsed.TotalSeconds:0.0} s per {n / (double)rate:0.0} s di segnale");
}
