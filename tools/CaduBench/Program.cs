using SDRCrew.Web.Services.Satellite;

// CaduBench file.cadu outDir [maxFrames]   Real MetOp AHRPT CADU frames (1024 bytes, ASM + VCDU 892 + RS 128, already derandomised) -> AhrptNative.Assemble (AVHRR channel pictures)
var path = args[0]; var outDir = args[1]; var max = args.Length > 2 ? int.Parse(args[2]) : int.MaxValue;
IEnumerable<byte[]> Frames()
{
    using var f = File.OpenRead(path); var buf = new byte[1024]; var n = 0;
    while (n < max && f.Read(buf, 0, 1024) == 1024)
    {
        if (buf[0] != 0x1A || buf[1] != 0xCF || buf[2] != 0xFC || buf[3] != 0x1D) continue;
        n++; yield return buf.AsSpan(4, 892).ToArray();
    }
}
if (Environment.GetEnvironmentVariable("FY3") == "1") { var f3tle = Environment.GetEnvironmentVariable("TLE"); var mid = Environment.GetEnvironmentVariable("MID"); var f3dt = double.Parse(Environment.GetEnvironmentVariable("DT") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
    var f3 = Fy3Virr.Assemble(Frames(), outDir, Console.WriteLine, mid != null ? DateTime.Parse(mid, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal) : null, f3tle != null ? () => { var t = File.ReadAllLines(f3tle); return ((string, string)?)(t[0], t[1]); } : null, f3dt, Environment.GetEnvironmentVariable("FLIP") != "0"); Console.WriteLine($"righe {f3.Lines}"); foreach (var i3 in f3.Images) Console.WriteLine("  " + i3); return; }
IReadOnlyList<AvhrrLine>? got = null;
var tleAuto = Environment.GetEnvironmentVariable("TLEAUTO"); var r = AhrptNative.Assemble(Frames(), outDir, Console.WriteLine, l => got = l, tleAuto != null ? () => { var t = File.ReadAllLines(tleAuto); return ((string, string)?)(t[0], t[1]); } : null);
if (tleAuto != null) { Console.WriteLine("AUTO ok: " + string.Join(", ", r.Images.Where(i => i.Contains("mappa")))); return; }
var tlePath = Environment.GetEnvironmentVariable("TLE");
if (tlePath != null && got != null)
{
    var tl = File.ReadAllLines(tlePath); var dt = double.Parse(Environment.GetEnvironmentVariable("DT") ?? "0", System.Globalization.CultureInfo.InvariantCulture); var flip = Environment.GetEnvironmentVariable("FLIP") != "0"; var dLat = double.Parse(Environment.GetEnvironmentVariable("DLAT") ?? "0", System.Globalization.CultureInfo.InvariantCulture); var dLon = double.Parse(Environment.GetEnvironmentVariable("DLON") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
    foreach (var ch in new[] { "ch2", "ch4" })
    {
        var png = Path.Combine(outDir, $"avhrr_{ch}.png"); // 8-bit raw image written by Assemble: reload through its pixels
        var n = got.Count; var img = new byte[2048 * n]; var idx = ch == "ch2" ? 1 : 3;
        for (var li = 0; li < n; li++) for (var p = 0; p < 2048; p++) img[li * 2048 + p] = (byte)(got[li].Earth[idx][p] >> 2);
        // stretch 1-99%
        var hist = new int[256]; foreach (var b in img) hist[b]++; long acc = 0; int lo = 0, hi = 255; for (var i = 0; i < 256; i++) { acc += hist[i]; if (acc >= img.Length * 0.01) { lo = i; break; } } acc = 0; for (var i = 255; i >= 0; i--) { acc += hist[i]; if (acc >= img.Length * 0.01) { hi = i; break; } }
        for (var i = 0; i < img.Length; i++) img[i] = (byte)Math.Clamp((img[i] - lo) * 255 / Math.Max(1, hi - lo), 0, 255);
        if (ch == "ch2" && Environment.GetEnvironmentVariable("FIT") == "1")
        {
            // coastline fit: shift the coast mask by (dx, dy) pixels of a coarse map and take the mean Sobel gradient along it
            byte[]? g = null; int gw = 0, gh = 0; double glon = 0, glat = 0, gcos = 1, gres = 1;
            AvhrrGeo.Project(got, img, tl[0], tl[1], Path.Combine(outDir, "fit_tmp.png"), null, dt, flip, 1400, (m0, w0, h0, lo0, la0, c0, r0) => { g = m0; gw = w0; gh = h0; glon = lo0; glat = la0; gcos = c0; gres = r0; });
            var grad = new double[gw * gh]; for (var y = 1; y < gh - 1; y++) for (var x = 1; x < gw - 1; x++) { double gx = g![y * gw + x + 1] - g[y * gw + x - 1], gy = g[(y + 1) * gw + x] - g[(y - 1) * gw + x]; grad[y * gw + x] = Math.Sqrt(gx * gx + gy * gy); }
            // valid image area mask: coastline points that fall on non-zero image
            var pts = new List<(int X, int Y)>(); using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("COAST")!)))
            {
                void Add(System.Text.Json.JsonElement coords) { System.Text.Json.JsonElement? prev = null; (double, double)? pl = null; foreach (var c in coords.EnumerateArray()) { var lo = c[0].GetDouble(); var la = c[1].GetDouble(); if (pl != null) { var (plo, pla) = pl.Value; var steps = (int)Math.Max(1, Math.Max(Math.Abs(lo - plo), Math.Abs(la - pla)) / gres); for (var s2 = 0; s2 < steps; s2++) { var f = s2 / (double)steps; pts.Add(((int)((plo + (lo - plo) * f - glon) * gcos / gres), (int)((glat - (pla + (la - pla) * f)) / gres))); } } pl = (lo, la); } }
                foreach (var feat in doc.RootElement.GetProperty("features").EnumerateArray()) { var gg = feat.GetProperty("geometry"); var ty = gg.GetProperty("type").GetString(); if (ty == "LineString") Add(gg.GetProperty("coordinates")); else if (ty == "MultiLineString") foreach (var part in gg.GetProperty("coordinates").EnumerateArray()) Add(part); }
            }
            (double Score, int Dx, int Dy) best = (-1, 0, 0); double zero = 0;
            for (var dy = -40; dy <= 40; dy++) for (var dx = -40; dx <= 40; dx++)
            {
                double s = 0; var cnt = 0; foreach (var (px0, py0) in pts) { int x = px0 + dx, y = py0 + dy; if (x < 2 || x >= gw - 2 || y < 2 || y >= gh - 2 || g![y * gw + x] == 0) continue; s += grad[y * gw + x]; cnt++; }
                if (cnt < 2000) continue; s /= cnt; if (dx == 0 && dy == 0) zero = s; if (s > best.Score) best = (s, dx, dy);
            }
            Console.WriteLine($"adattamento coste: punteggio senza spostamento {zero:0.0}, migliore {best.Score:0.0} a dx {best.Dx} dy {best.Dy} pixel ({best.Dx * gres / gcos:0.00} gradi di longitudine, {-best.Dy * gres:0.00} gradi di latitudine, risoluzione {gres:0.000} gradi)");
        }
        var m = AvhrrGeo.Project(got, img, tl[0], tl[1], Path.Combine(outDir, $"mappa_{ch}.png"), Environment.GetEnvironmentVariable("COAST"), dt, flip, 4200, null, dLat, dLon);
        Console.WriteLine(m == null ? "mappa: non riuscita" : $"mappa {ch}: lat {m.LatMin:0.0}..{m.LatMax:0.0}, lon {m.LonMin:0.0}..{m.LonMax:0.0}, {m.Width}x{m.Height} {m.Png}");
    }
}
Console.WriteLine($"VCDU {r.Vcdus}, pacchetti {r.Packets}, righe AVHRR {r.AvhrrLines}, immagini {r.Images.Count}"); foreach (var i in r.Images) Console.WriteLine("  " + i);
