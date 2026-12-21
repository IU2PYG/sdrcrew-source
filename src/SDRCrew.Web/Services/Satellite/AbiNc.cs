using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using PureHDF;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// GOES-R ABI Level 1b radiance files (NetCDF-4/HDF5, "OR_ABI-L1b-Rad…nc") as in the ABI reader of SatDump: raw counts of the "Rad" variable, the scale/offset of the radiance, the
    /// kappa factor of the reflective channels and the projection numbers. Several channels of the same scan can be given together; the pictures are written per channel.
    /// </summary>
    public static class AbiNc
    {
        private static readonly double[] WavelengthsNm = { 470, 640, 860, 1380, 1610, 2260, 3900, 6190, 6950, 7340, 8500, 9610, 10350, 11200, 12300, 13300 };

        public static bool Looks(string path) => Path.GetFileName(path).StartsWith("OR_ABI-L1b", StringComparison.Ordinal) && path.EndsWith(".nc", StringComparison.OrdinalIgnoreCase);

        public static List<string> Siblings(string path)
        {
            var n = Path.GetFileName(path); var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            // OR_ABI-L1b-RadF-M6C13_G19_s2025160120021_e…: stessa scansione = stesso inizio "s…"
            var i = n.IndexOf("_s", StringComparison.Ordinal); var k = n.IndexOf("_e", StringComparison.Ordinal);
            if (i < 0 || k < i) return new List<string> { path };
            var scan = n.Substring(i, k - i); var product = n.Substring(0, n.IndexOf("-M", StringComparison.Ordinal) + 3);
            var list = Directory.GetFiles(dir, "*.nc").Where(f => { var b = Path.GetFileName(f); return b.StartsWith(product.Substring(0, Math.Max(0, product.Length - 1)), StringComparison.Ordinal) && b.Contains(scan, StringComparison.Ordinal); }).OrderBy(f => f, StringComparer.Ordinal).ToList();
            return list.Count > 0 ? list : new List<string> { path };
        }

        private static double D(IH5Attribute a) => ProductHdf.Number(a);

        public static List<string> Process(string path, string outDir, Action<string>? log = null)
        {
            var written = new List<string>(); var info = new List<object>();
            foreach (var f in Siblings(path))
            {
                try
                {
                    var swT = System.Diagnostics.Stopwatch.StartNew(); var bytes = ProductHdf.Load(f); using var h5 = ProductHdf.Open(bytes);
                    var rad = h5.Dataset("Rad");
                    var dims = rad.Space.Dimensions; if (dims.Length != 2) continue;
                    var band = (int)ProductHdf.Numbers(h5.Dataset("band_id"))[0];
                    var scale = D(rad.Attribute("scale_factor")); var offset = D(rad.Attribute("add_offset"));
                    var bits = (int)D(rad.Attribute("sensor_band_bit_depth"));
                    var kappa = ProductHdf.Numbers(h5.Dataset("kappa0"))[0];
                    var raw = ProductHdf.Words2D(bytes, "Rad", out var w, out var h); var maxv = (1 << bits) - 1;
                    var px = new ushort[raw.Length];
                    for (var i = 0; i < px.Length; i++) { var v = raw[i]; px[i] = v == maxv ? (ushort)0 : (ushort)(v << (16 - bits)); }
                    var name = $"abi_ch{band:00}";
                    ProductOutput.RawAndPreview(outDir.Length == 0 ? "." : EnsureDir(outDir), name, px, w, h, written);
                    var reflective = kappa > 0; var nu = 1e7 / WavelengthsNm[band - 1];
                    var phys = new double[px.Length];
                    for (var i = 0; i < phys.Length; i++)
                    {
                        var c = px[i] >> (16 - bits); if (c == 0) { phys[i] = double.NaN; continue; }
                        var r = offset + c * scale; phys[i] = reflective ? r * kappa : ProductOutput.BrightnessTemperature(r, nu);
                    }
                    // la radianza di ABI è in mW/m²/sr/cm⁻¹: la temperatura di brillanza si ricava direttamente
                    if (reflective) ProductOutput.Stretched(outDir, name, phys.Select(v => v).ToArray(), w, h, written, "_albedo");
                    else ProductOutput.Temperature(outDir, name, phys, w, h, written);
                    var lon = D(h5.Dataset("goes_imager_projection").Attribute("longitude_of_projection_origin"));
                    var alt = D(h5.Dataset("goes_imager_projection").Attribute("perspective_point_height"));
                    // the scan angles of the file (x east, y north, radians) rewritten in the form of the LRIT/HRIT navigation header
                    var ax = h5.Dataset("x"); var ay = h5.Dataset("y");
                    double xs = D(ax.Attribute("scale_factor")), xo = D(ax.Attribute("add_offset")), ys = D(ay.Attribute("scale_factor")), yo = D(ay.Attribute("add_offset"));
                    var stamp = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(f), @"_s(\d{4})(\d{3})(\d{2})(\d{2})");
                    DateTime? taken = stamp.Success
                        ? new DateTime(int.Parse(stamp.Groups[1].Value), 1, 1, int.Parse(stamp.Groups[3].Value), int.Parse(stamp.Groups[4].Value), 0, DateTimeKind.Utc).AddDays(int.Parse(stamp.Groups[2].Value) - 1)
                        : null;
                    new GeoRef { Width = w, Height = h, Utc = taken, Geos = new(lon, 65536 / (xs * 180 / Math.PI), 65536 / (-ys * 180 / Math.PI), 1 - xo / xs, 1 - yo / ys) }.Save(outDir.Length == 0 ? "." : outDir, name);
                    info.Add(new { canale = band, file = Path.GetFileName(f), larghezza = w, altezza = h, riflettente = reflective, longitudine = lon, altezza_orbita_m = alt, scala = scale, offset, kappa });
                    log?.Invoke($"GOES ABI canale {band}: {w} x {h}" + (reflective ? ", riflettente" : ", termico"));
                }
                catch (Exception e) { log?.Invoke($"ABI {Path.GetFileName(f)}: {e.Message}"); }
            }
            if (info.Count > 0) File.WriteAllText(Path.Combine(outDir, "abi_info.json"), JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
            return written;
        }

        private static string EnsureDir(string d) { Directory.CreateDirectory(d); return d; }
    }
}
