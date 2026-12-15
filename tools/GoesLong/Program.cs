using SDRCrew.Web.Services.Satellite;

// GoesLong file.wav outDir [segmentSeconds] [maxSegments]   long GOES HRIT baseband (16-bit stereo I/Q, any rate): read in segments, BPSK 927 kbaud, CCSDS
// concatenated FEC, VCDUs de-duplicated by (virtual channel, counter), assembled into LRIT files; image files written as raw 8-bit planes + PNG.
var path = args[0]; var outDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "goes_long");
var segSec = args.Length > 2 ? double.Parse(args[2]) : 8; var maxSeg = args.Length > 3 ? int.Parse(args[3]) : 1000;
var cf32 = !path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);                       // raw complex float32 (gqrx style): sample rate and baud rate on the command line
var baud = args.Length > 5 ? double.Parse(args[5]) : 927_000;
Directory.CreateDirectory(outDir);
using var fs = File.OpenRead(path);
var hdr = new byte[4096]; fs.Read(hdr, 0, hdr.Length);
int rate = args.Length > 4 ? int.Parse(args[4]) : 2_000_000, ch = 2; long dataStart = 0, dataLen = cf32 ? fs.Length : 0; var pos = 12;
var bytesPer = cf32 ? 8 : 4;
while (!cf32 && pos + 8 <= hdr.Length)
{
    var id = System.Text.Encoding.ASCII.GetString(hdr, pos, 4); var len = BitConverter.ToInt32(hdr, pos + 4);
    if (id == "fmt ") { ch = BitConverter.ToInt16(hdr, pos + 10); rate = BitConverter.ToInt32(hdr, pos + 12); }
    if (id == "data") { dataStart = pos + 8; dataLen = Math.Min(len & 0xFFFFFFFFL, fs.Length - dataStart); break; }
    pos += 8 + len + (len & 1);
}
var total = dataLen / bytesPer; Console.WriteLine($"{rate} Hz, {total / (double)rate:0.0} s");
var segN = (int)(segSec * rate); var overlapN = (int)(0.5 * rate);
var frames = new List<(long key, byte[] data)>(); var seen = new HashSet<(int, int)>();
CcsdsConcatDecoder? dec = null; int[]? cases = null; double? fc = null;
for (var s = 0; s < maxSeg; s++)
{
    long start = (long)s * (segN - overlapN); if (start >= total - 100_000) break;
    var n = (int)Math.Min(segN, total - start);
    var raw = new byte[n * bytesPer]; fs.Position = dataStart + start * bytesPer; var got = fs.Read(raw, 0, raw.Length); n = got / bytesPer;
    var i = new float[n]; var q = new float[n];
    if (cf32) for (var k = 0; k < n; k++) { i[k] = BitConverter.ToSingle(raw, 8 * k); q[k] = BitConverter.ToSingle(raw, 8 * k + 4); }
    else for (var k = 0; k < n; k++) { i[k] = BitConverter.ToInt16(raw, 4 * k) / 32768f; q[k] = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f; }
    var carrier = BpskIq.FindCarrier(i, q, rate, n / 8, Math.Min(1 << 20, n / 2)); fc = carrier;
    var soft = BpskIq.Demodulate(i, q, rate, baud, carrier);
    var added = 0;
    const int Chunk = 1_000_000, Overlap = 40_000;
    if (dec == null)
    {
        foreach (var dual in new[] { false, true })
        foreach (var post in new[] { false, true })
        {
            var d = new CcsdsConcatDecoder { Depth = 4, DualBasis = dual, PostDifferential = post };
            var r = d.Decode(soft.Take(Chunk).ToList());
            if (r.Count > 0) { dec = d; cases = new[] { r[0].Case }; Console.WriteLine($"codice trovato: base {(dual ? "duale" : "convenzionale")}, NRZ-M dopo Viterbi {post}, caso {r[0].Case}"); break; }
        }
        if (dec == null) { Console.WriteLine($"segmento {s}: nessun frame, provo il prossimo"); continue; }
    }
    dec.Cases = cases;
    for (var st = 0; st < soft.Length; st += Chunk - Overlap)
    {
        var len = Math.Min(Chunk, soft.Length - st); if (len < 40_000) break;
        foreach (var f in dec.Decode(soft.Skip(st).Take(len).ToList()))
        {
            var vc = f.Data[1] & 0x3F; var cnt = (f.Data[2] << 16) | (f.Data[3] << 8) | f.Data[4];
            if (seen.Add((vc, cnt))) { frames.Add((start * 2 + st * 2L + f.BitPosition * 2L, f.Data)); added++; }
        }
    }
    Console.WriteLine($"segmento {s} ({start / (double)rate:0.0} s): portante {carrier:0} Hz, {added} frame nuovi, totale {frames.Count}");
}
frames = frames.OrderBy(x => x.key).ToList();
Console.WriteLine("VCDU per canale virtuale: " + string.Join(", ", frames.GroupBy(f => f.data[1] & 0x3F).OrderBy(g => g.Key).Select(g => $"VCID {g.Key}: {g.Count()}")));

var asm = new HritAssembler(); var packets = new Dictionary<(int, int), List<byte[]>>(); var nfile = 0; var imageFiles = 0;
asm.OnPacketData = (vc, apid, fl, seq, d) =>
{
    if (fl == 1 || fl == 3 || !packets.ContainsKey((vc, apid))) packets[(vc, apid)] = new List<byte[]>();
    packets[(vc, apid)].Add(d);
};
asm.OnFile = f =>
{
    nfile++;
    var st = f.ImageStructure; var pk = packets.TryGetValue((f.VcId, f.Apid), out var pl) ? pl : new List<byte[]>();
    var name = string.IsNullOrEmpty(f.Name) ? $"file{nfile}" : f.Name.Replace('/', '_').Replace('\\', '_');
    Console.WriteLine($"file {nfile}: VC {f.VcId} APID {f.Apid} tipo {f.FileType}, {f.Bytes.Length} byte, intestazioni {f.HeaderLength}, dati {f.DataLength}, «{f.Name}»" + (st != null ? $", immagine {st.Value.Columns}x{st.Value.Lines} {st.Value.Bits} bit compressione {st.Value.Compression}, pacchetti {pk.Count}" : ""));
    File.WriteAllBytes(Path.Combine(outDir, $"{nfile:000}_{name}.lrit"), f.Bytes);
    if (st != null && st.Value.Compression == 1 && pk.Count > 2)
    {
        var cols = st.Value.Columns; var rows = new List<byte[]>();
        for (var k = 1; k < pk.Count; k++) rows.Add(HritAssembler.LritFile.DecodeRiceLine(pk[k], cols));
        var img = new byte[rows.Count * cols]; for (var r = 0; r < rows.Count; r++) Array.Copy(rows[r], 0, img, r * cols, cols);
        PngWriter.Save(Path.Combine(outDir, $"{nfile:000}_{name}.png"), img, cols, rows.Count, 1); imageFiles++;
    }
    else if (f.DecodeJpeg2000() is { } j2k) { imageFiles++; Console.WriteLine($"   JPEG 2000 {j2k.Width}x{j2k.Height}"); }
};
foreach (var f in frames) asm.PushVcdu(f.data);
Console.WriteLine($"VCDU {asm.Frames}, pacchetti {asm.Packets}, persi {asm.PacketsLost}, file completi {asm.FilesDone}, interrotti {asm.FilesBroken}, immagini {imageFiles}");
