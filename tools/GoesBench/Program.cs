using SDRCrew.Web.Services.Satellite;

// GoesBench file.wav   GOES HRIT baseband (2 MS/s I/Q 16 bit): BPSK 927 kbaud, convolutional 1/2, ASM, PN, RS(255,223) x4
if (args.Length > 1 && args[1] == "rice") { RiceProbe.Run(); return; }
var path = args[0];
var b = File.ReadAllBytes(path); var pos = 12; int rate = 2_000_000, ch = 2; int dataStart = 0, dataLen = 0;
while (pos + 8 <= b.Length)
{
    var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
    if (id == "fmt ") { ch = BitConverter.ToInt16(b, pos + 10); rate = BitConverter.ToInt32(b, pos + 12); }
    if (id == "data") { dataStart = pos + 8; dataLen = Math.Min(len, b.Length - dataStart); break; }
    pos += 8 + len + (len & 1);
}
var n = dataLen / 2 / ch; var i = new float[n]; var q = new float[n];
for (var k = 0; k < n; k++) { i[k] = BitConverter.ToInt16(b, dataStart + 4 * k) / 32768f; q[k] = BitConverter.ToInt16(b, dataStart + 4 * k + 2) / 32768f; }
Console.WriteLine($"{rate} Hz, {n / (double)rate:0.00} s");
var fc = BpskIq.FindCarrier(i, q, rate, n / 8, 1 << 20); Console.WriteLine($"portante {fc:0} Hz");
var sw = System.Diagnostics.Stopwatch.StartNew();
var soft = BpskIq.Demodulate(i, q, rate, 927_000, fc); Console.WriteLine($"{soft.Length} simboli ({sw.Elapsed.TotalSeconds:0.0} s)");
const int Chunk = 1_000_000, Overlap = 40_000;
var seen = new HashSet<long>(); var total = 0; var errsTotal = 0; int? chosen = null; var frames = new List<byte[]>();
foreach (var dual in new[] { false, true })
{
    var dec = new CcsdsConcatDecoder { Depth = 4, DualBasis = dual, PostDifferential = false };
    var r = dec.Decode(soft.Skip(0).Take(Chunk).ToList());
    Console.WriteLine($"primo blocco, base {(dual ? "duale" : "convenzionale")}: {r.Count} frame RS validi" + (r.Count > 0 ? $", caso {r[0].Case}" : ""));
    if (r.Count == 0) { var dec2 = new CcsdsConcatDecoder { Depth = 4, DualBasis = dual, PostDifferential = true }; var r2 = dec2.Decode(soft.Take(Chunk).ToList()); Console.WriteLine($"   con NRZ-M dopo il Viterbi: {r2.Count}"); if (r2.Count > 0) { dec = dec2; r = r2; } }
    if (r.Count == 0) continue;
    chosen = r[0].Case; var case1 = new[] { r[0].Case };
    for (var start = 0; start < soft.Length; start += Chunk - Overlap)
    {
        var len = Math.Min(Chunk, soft.Length - start); if (len < 40_000) break;
        dec.Cases = case1; var res = dec.Decode(soft.Skip(start).Take(len).ToList());
        foreach (var f in res) { var key = start + f.BitPosition * 2; if (seen.Add(key / 30)) { total++; errsTotal += f.Corrected; frames.Add(f.Data); } }
    }
    break;
}
Console.WriteLine($"frame VCDU decodificati: {total}, byte corretti {errsTotal}, {sw.Elapsed.TotalSeconds:0.0} s");
if (total > 0)
{
    var vc = frames.GroupBy(f => (f[1] & 0x3F)).OrderBy(g => g.Key).Select(g => $"VCID {g.Key}: {g.Count()}");
    Console.WriteLine("VCDU per canale virtuale: " + string.Join(", ", vc));
    Console.WriteLine("primo frame: " + Convert.ToHexString(frames[0].Take(24).ToArray()));
    var asm = new HritAssembler(); var nfile = 0;
    asm.OnFile = f => { if (nfile++ < 12) Console.WriteLine($"  file: VC {f.VcId} APID {f.Apid} contatore {f.FileCounter}, {f.Bytes.Length} byte, tipo {f.FileType}, intestazioni {f.HeaderLength}, dati {f.DataLength}, nome «{f.Name}»  "); if (f.FileType == 2 && nfile <= 2) Console.WriteLine("    testo: " + new string(f.Data.Take(300).Select(x => x >= 32 && x < 127 ? (char)x : (x == 10 || x == 13 ? ' ' : '.')).ToArray())); };
    var dump = new List<string>(); asm.OnPacketData = (vc, apid, fl, seq, d) => dump.Add($"{vc},{apid},{fl},{seq},{Convert.ToHexString(d)}");
    foreach (var f in frames) asm.PushVcdu(f);
    File.WriteAllLines(Path.Combine(Path.GetTempPath(), "goes_packets.csv"), dump);
    Console.WriteLine($"VCDU {asm.Frames}, pacchetti {asm.Packets}, persi {asm.PacketsLost}, file completi {asm.FilesDone}, interrotti {asm.FilesBroken}");
}

if (args.Length > 1 && args[1] == "rice") RiceProbe.Run();
