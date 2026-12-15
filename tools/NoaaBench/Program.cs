using System.Globalization;
using SDRCrew.Web.Services.Satellite;

// NoaaBench file.raw16 outDir [year=2024]   env: TLE (2 lines), COAST (geojson), FIT=1 (search the along-track shift dt by coastline contrast), DT, DLAT, DLON
var inv = CultureInfo.InvariantCulture; var path = args[0]; var outDir = args[1]; var year = args.Length > 2 ? int.Parse(args[2]) : 2024;
var tleP = Environment.GetEnvironmentVariable("TLE"); var coast = Environment.GetEnvironmentVariable("COAST"); var dt = double.Parse(Environment.GetEnvironmentVariable("DT") ?? "0", inv);
var dLat = double.Parse(Environment.GetEnvironmentVariable("DLAT") ?? "0", inv); var dLon = double.Parse(Environment.GetEnvironmentVariable("DLON") ?? "0", inv);
var tl = tleP != null ? File.ReadAllLines(tleP) : null;
if (Environment.GetEnvironmentVariable("METOPFULL") == "1") { var me = AhrptNative.Assemble(MetopMhs.ReadCadu(path), outDir, msg => Console.WriteLine(msg)); Console.WriteLine($"immagini: {me.Images.Count}"); return; }
if (Environment.GetEnvironmentVariable("METOPDUMP") == "1")
{
    var bufs = new Dictionary<int, List<byte>>(); var last = new Dictionary<int, int>(); var pk = new Dictionary<int, List<byte[]>>();
    foreach (var v in MetopMhs.ReadCadu(path))
    {
        if (v.Length < 892) continue; var vc = v[1] & 0x3F; if (vc != MetopAmsuA.Vc && vc != MetopMhs.Vc) continue;
        var cnt = (v[2] << 16) | (v[3] << 8) | v[4]; if (!bufs.TryGetValue(vc, out var buf)) { bufs[vc] = buf = new List<byte>(); last[vc] = -1; }
        var synced = buf.Count > 0; if (last[vc] >= 0 && cnt != ((last[vc] + 1) & 0xFFFFFF)) { buf.Clear(); synced = false; } last[vc] = cnt;
        var fhp = ((v[8] << 8) | v[9]) & 0x7FF; var zone = new ReadOnlySpan<byte>(v, 10, 882);
        if (!synced) { if (fhp >= 882) continue; buf.Clear(); buf.AddRange(zone.Slice(fhp).ToArray()); } else buf.AddRange(zone.ToArray());
        var pos = 0;
        while (buf.Count - pos >= 6)
        {
            var plen = ((buf[pos + 4] << 8) | buf[pos + 5]) + 1; if (buf.Count - pos < 6 + plen) break;
            var apid = ((buf[pos] & 7) << 8) | buf[pos + 1]; var key = vc * 1000 + apid;
            if (!pk.TryGetValue(key, out var l)) pk[key] = l = new List<byte[]>();
            if (l.Count < 400) l.Add(buf.GetRange(pos, 6 + plen).ToArray());
            pos += 6 + plen;
        }
        if (pos > 0) buf.RemoveRange(0, pos);
    }
    foreach (var (key, l) in pk) Console.WriteLine($"VC {key / 1000} APID {key % 1000}: {l.Count} pacchetti, lunghezze {string.Join(",", l.Select(x => x.Length).Distinct().Take(5))}");
    foreach (var apid in new[] { 3039, 3040 })
    {
        if (!pk.TryGetValue(apid, out var l)) continue; var full = l.Where(x => x.Length == (apid == 3039 ? 2102 : 1142)).Take(4).ToList();
        foreach (var x in full)
        {
            var words = new List<int>(); for (var i = 28; i + 1 < x.Length; i += 2) { var w = (x[i] << 8) | x[i + 1]; if (w != 1) words.Add(w); }
            var skip = apid == 3039 ? 4 : 2; var stride = apid == 3039 ? 17 : 4; var after = skip + 30 * stride;
            Console.WriteLine($"-- APID {apid % 1000}: {words.Count} parole; testa {string.Join(" ", words.Take(skip).Select(w => w.ToString("X4")))}; vista0 {string.Join(" ", words.Skip(skip).Take(stride).Select(w => w.ToString("X4")))}");
            Console.WriteLine("   coda: " + string.Join(" ", words.Skip(after).Select(w => w.ToString("X4"))));
            { var raw = new List<string>(); for (var i = 28; i + 1 < x.Length; i += 2) raw.Add(((x[i] << 8) | x[i + 1]).ToString("X4")); Console.WriteLine($"   grezzo ({raw.Count} parole, 1 = riempimento): " + string.Join(" ", raw.Skip(raw.Count - (apid == 3040 ? 60 : 0)))); }
        }
    }
    return;
}
if (Environment.GetEnvironmentVariable("MHSDUMP") == "1")
{
    var by = File.ReadAllBytes(path); var ww = new ushort[by.Length / 2]; for (var i = 0; i < ww.Length; i++) ww[i] = (ushort)((by[2 * i] | (by[2 * i + 1] << 8)) & 0x3FF);
    var pk = NoaaMhs.PacketsTimed(ww, 2025); Console.WriteLine($"pacchetti {pk.Count}");
    foreach (var k in new[] { 100, 101, 102 }) { var b = pk[k].Packet; Console.WriteLine($"-- pacchetto {k}"); for (var v = 0; v < 100; v++) { if (v > 1 && v < 88) continue; var o = 47 + 12 * v; Console.WriteLine($"v{v,3} @{o}: " + string.Join(" ", Enumerable.Range(0, 6).Select(j => ((b[o + 2 * j] << 8) | b[o + 2 * j + 1]).ToString("X4")))); } Console.WriteLine("coda " + Convert.ToHexString(b, 1247, 39)); }
    return;
}
if (Environment.GetEnvironmentVariable("FULL") == "1") { var full = NoaaHrpt.DecodeRaw16File(path, outDir, msg => Console.WriteLine(msg)); Console.WriteLine($"immagini: {full.Images.Count}"); return; }
if (Environment.GetEnvironmentVariable("FIT") == "1" && tl != null && coast != null)
{
    var lines = NoaaHrpt.ReadRaw16(path, year); Console.WriteLine($"righe {lines.Count}, {lines[0].Utc:yyyy-MM-dd HH:mm:ss} .. {lines[^1].Utc:HH:mm:ss}");
    var n = lines.Count; var idx = int.Parse(Environment.GetEnvironmentVariable("CH") ?? "3"); var img = new byte[2048 * n]; for (var li = 0; li < n; li++) for (var p = 0; p < 2048; p++) img[li * 2048 + p] = (byte)(lines[li].Earth[idx][p] >> 2);
    var hist = new int[256]; foreach (var b in img) hist[b]++; long acc = 0; int lo = 0, hi = 255; for (var i = 0; i < 256; i++) { acc += hist[i]; if (acc >= img.Length * 0.01) { lo = i; break; } } acc = 0; for (var i = 255; i >= 0; i--) { acc += hist[i]; if (acc >= img.Length * 0.01) { hi = i; break; } }
    for (var i = 0; i < img.Length; i++) img[i] = (byte)Math.Clamp((img[i] - lo) * 255 / Math.Max(1, hi - lo), 0, 255);
    var pts = new List<(double Lon, double Lat)>(); using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(coast)))
        foreach (var feat in doc.RootElement.GetProperty("features").EnumerateArray()) { var gg = feat.GetProperty("geometry"); var ty = gg.GetProperty("type").GetString(); void Add(System.Text.Json.JsonElement c) { foreach (var q in c.EnumerateArray()) pts.Add((q[0].GetDouble(), q[1].GetDouble())); } if (ty == "LineString") Add(gg.GetProperty("coordinates")); else if (ty == "MultiLineString") foreach (var part in gg.GetProperty("coordinates").EnumerateArray()) Add(part); }
    double Score(double dts, double dlat, double dlon, out int dx, out int dy)
    {
        byte[]? g = null; int gw = 0, gh = 0; double glon = 0, glat = 0, gcos = 1, gres = 1;
        var m = AvhrrGeo.Project(lines, img, tl[0], tl[1], Path.Combine(Path.GetTempPath(), "noaa_fit.png"), null, dts, true, 1000, (m0, w0, h0, lo0, la0, c0, r0) => { g = m0; gw = w0; gh = h0; glon = lo0; glat = la0; gcos = c0; gres = r0; }, dlat, dlon);
        dx = 0; dy = 0; if (m == null || g == null) return -1;
        var grad = new double[gw * gh]; for (var y = 1; y < gh - 1; y++) for (var x = 1; x < gw - 1; x++) { double gx = g[y * gw + x + 1] - g[y * gw + x - 1], gy = g[(y + 1) * gw + x] - g[(y - 1) * gw + x]; grad[y * gw + x] = Math.Sqrt(gx * gx + gy * gy); }
        var cp = new List<(int X, int Y)>(); foreach (var (lo2, la2) in pts) { var x = (int)((lo2 - glon) * gcos / gres); var y = (int)((glat - la2) / gres); if (x > 2 && x < gw - 2 && y > 2 && y < gh - 2 && g[y * gw + x] != 0) cp.Add((x, y)); }
        if (cp.Count < 300) return -1; double best = -1; for (var sy = -8; sy <= 8; sy++) for (var sx = -8; sx <= 8; sx++) { double s = 0; var c = 0; foreach (var (x, y) in cp) { int xx = x + sx, yy = y + sy; if (xx < 1 || xx >= gw - 1 || yy < 1 || yy >= gh - 1 || g[yy * gw + xx] == 0) continue; s += grad[yy * gw + xx]; c++; } if (c > 300 && s / c > best) { best = s / c; dx = sx; dy = sy; } }
        return best;
    }
    var results = new List<(double Dt, double S)>();
    for (var d = -300; d <= 300; d += 20) { var s = Score(d, 0, 0, out _, out _); results.Add((d, s)); Console.WriteLine($"  dt {d,5} s: punteggio {s:0.0}"); }
    var bd = results.OrderByDescending(r => r.S).First().Dt; Console.WriteLine($"migliore grossolano: dt {bd}");
    (double Dt, double S, int Dx, int Dy) fine = (0, -1, 0, 0); for (var d = bd - 20; d <= bd + 20; d += 2) { var s = Score(d, 0, 0, out var dx, out var dy); if (s > fine.S) fine = (d, s, dx, dy); }
    Console.WriteLine($"migliore fine: dt {fine.Dt} s, punteggio {fine.S:0.0}, scarto residuo dx {fine.Dx} dy {fine.Dy} pixel");
    return;
}
if (Environment.GetEnvironmentVariable("TIMES") == "1") { var ls = NoaaHrpt.ReadRaw16(path, year); for (var i = 0; i < ls.Count; i += Math.Max(1, ls.Count / 25)) Console.WriteLine($"  riga {i}: {ls[i].Utc:HH:mm:ss.fff}"); Console.WriteLine($"ultima {ls[^1].Utc:HH:mm:ss.fff}, righe {ls.Count}"); return; }
if (path.EndsWith(".cu8")) { var fsv = double.Parse(Environment.GetEnvironmentVariable("FS") ?? "3000000", inv); var rc = NoaaHrptDemod.DecodeCu8(path, fsv, year, outDir, null, Console.WriteLine); Console.WriteLine($"da IQ: {rc.Frames} righe, {rc.Images.Count} immagini"); return; }
var r = NoaaHrpt.Decode(path, year, outDir, Console.WriteLine, tl != null ? () => ((string, string)?)(tl[0], tl[1]) : null, dt);
Console.WriteLine($"righe {r.Frames}, immagini {r.Images.Count}"); foreach (var i in r.Images) Console.WriteLine("  " + i);
