using SDRCrew.Web.Services.Satellite;

// HritFileBench folder out.png   assembles the segments (uncompressed 16-bit HRIT image files, already bunzip2-ed) of one image into a PNG
var files = Directory.GetFiles(args[0]).Where(f => !f.EndsWith(".bz2") && !f.EndsWith(".zip") && !f.EndsWith(".png")).OrderBy(f => f).ToList();
var segs = files.Select(f => HritAssembler.FromBytes(File.ReadAllBytes(f))).Where(f => f.ImageStructure != null).ToList();
Console.WriteLine($"{segs.Count} segmenti con record di struttura dell'immagine");
var st = segs[0].ImageStructure!.Value; Console.WriteLine($"{st.Bits} bit, {st.Columns} colonne, {st.Lines} righe per segmento, compressione {st.Compression}; primo segmento: {segs[0].Name}");
var w = st.Columns; var h = st.Lines * segs.Count; var v = new int[w * h];
for (var s = 0; s < segs.Count; s++)
{
    var d = segs[s].Data; var lines = segs[s].ImageStructure!.Value.Lines;
    for (var i = 0; i < w * lines; i++) v[s * st.Lines * w + i] = (d[2 * i] << 8) | d[2 * i + 1];
}
var valid = v.Where(x => x < 1000).OrderBy(x => x).ToArray(); double lo = valid[(int)(valid.Length * 0.01)], hi = valid[(int)(valid.Length * 0.99)];
var px = new byte[w * h]; for (var i = 0; i < px.Length; i++) px[i] = v[i] >= 1000 ? (byte)0 : (byte)Math.Clamp((v[i] - lo) / (hi - lo) * 255, 0, 255);
// shrink by 4 for a manageable picture
var sw = w / 4; var sh = h / 4; var small = new byte[sw * sh];
for (var y = 0; y < sh; y++) for (var x = 0; x < sw; x++) { var sum = 0; for (var dy = 0; dy < 4; dy++) for (var dx = 0; dx < 4; dx++) sum += px[(y * 4 + dy) * w + x * 4 + dx]; small[y * sw + x] = (byte)(sum / 16); }
PngWriter.Save(args[1], small, sw, sh, 1); Console.WriteLine($"immagine {w}x{h} ridotta a {sw}x{sh}: {args[1]}");
