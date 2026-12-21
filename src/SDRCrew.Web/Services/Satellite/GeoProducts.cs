using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using PureHDF;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Ready-made product files of other weather satellites, read from the NetCDF-4 / HDF5 container with a managed reader and laid out as in the corresponding readers of SatDump:
    /// MTG FCI (chunks of the full disk), GK-2A AMI, MetOp-SG METimage, FengYun-4 AGRI and GHI, GPM GMI.
    /// </summary>
    public static class GeoProducts
    {
        public enum Kind { None, Abi, Fci, Ami, Metimage, Agri, Ghi, Gmi, Ssmis, Svissr, Mersi }

        private static bool Has(IH5Group g, string path) { try { return g.LinkExists(path); } catch { return false; } }

        /// <summary>Which of the container-based products the file is (by its variables, not by its name).</summary>
        public static Kind Detect(string path)
        {
            try
            {
                var n = path.ToLowerInvariant();
                if (!(n.EndsWith(".nc") || n.EndsWith(".hdf") || n.EndsWith(".h5") || n.EndsWith(".hdf5"))) return Kind.None;
                using var f = H5File.OpenRead(path);
                if (Has(f, "Rad") && Has(f, "band_id")) return Kind.Abi;
                if (Has(f, "l1c_channels_present")) return Kind.Fci;
                if (Has(f, "image_pixel_values")) return Kind.Ami;
                if (Has(f, "data/measurement_data")) return Kind.Metimage;
                if (Has(f, "Data") && Has(f, "Data/NOMChannel01")) return Kind.Ghi;
                if (Has(f, "NOMChannel01") || Has(f, "NOMChannel02") || Has(f, "NOMChannel07")) return Kind.Agri;
                if (Has(f, "S1/Tb")) return Kind.Gmi;
                if (Has(f, "S1/Tc") && Has(f, "S4/Tc")) return Kind.Ssmis;
                if (Has(f, "NOMChannelVIS1KM")) return Kind.Svissr;
                if (Has(f, "Data/EV_1KM_Emissive") || Has(f, "Data/EV_250_RefSB_b1") || Has(f, "Data/EV_Reflectance") || Has(f, "Data/EV_1KM_RefSB")) return Kind.Mersi;
            }
            catch { }
            return Kind.None;
        }

        public static List<string> Process(string path, string outDir, Action<string>? log = null)
        {
            var kind = Detect(path); Directory.CreateDirectory(outDir);
            return kind switch
            {
                Kind.Abi => AbiNc.Process(path, outDir, log),
                Kind.Fci => Fci(path, outDir, log),
                Kind.Ami => Ami(path, outDir, log),
                Kind.Metimage => Metimage(path, outDir, log),
                Kind.Agri => Fy4(path, outDir, log, false),
                Kind.Ghi => Fy4(path, outDir, log, true),
                Kind.Gmi => Gmi(path, outDir, log),
                Kind.Ssmis => Ssmis(path, outDir, log),
                Kind.Svissr => SvissrHdf(path, outDir, log),
                Kind.Mersi => Mersi(path, outDir, log),
                _ => new List<string>()
            };
        }

        private static string Str(IH5Group g, string name) { try { return ProductHdf.Text(g.Attribute(name)); } catch { return ""; } }
        private static double Num(IH5Group g, string name, double dflt = double.NaN) { try { return ProductHdf.Number(g.Attribute(name)); } catch { return dflt; } }
        private static double Num(IH5Dataset d, string name, double dflt = double.NaN) { try { return ProductHdf.Number(d.Attribute(name)); } catch { return dflt; } }

        // ───────────── MTG FCI ─────────────
        private static readonly string[] FciNormal = { "vis_04", "vis_05", "vis_06", "vis_08", "vis_09", "nir_13", "nir_16", "nir_22", "ir_38", "wv_63", "wv_73", "ir_87", "ir_97", "ir_105", "ir_123", "ir_133" };
        private static readonly string[] FciHr = { "_", "_", "vis_06_hr", "_", "_", "_", "_", "nir_22_hr", "ir_38_hr", "_", "_", "_", "_", "ir_105_hr", "_", "_" };
        private static readonly double[] FciWavelengths = { 0.444e-6, 0.51e-6, 0.64e-6, 0.865e-6, 0.914e-6, 1.38e-6, 1.61e-6, 2.25e-6, 3.8e-6, 6.3e-6, 7.35e-6, 8.7e-6, 9.66e-6, 10.5e-6, 12.3e-6, 13.3e-6 };

        private static List<string> FciChunks(string path)
        {
            var n = Path.GetFileName(path); var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            var cut = n.LastIndexOf('_'); if (cut < 0) return new List<string> { path };
            var cut2 = n.LastIndexOf('_', cut - 1); if (cut2 < 0) return new List<string> { path };
            var prefix = n.Substring(0, cut2);                                  // senza «_NNNN_NNNN.nc»
            var l = Directory.GetFiles(dir, "*.nc").Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal).ToList();
            return l.Count > 0 ? l : new List<string> { path };
        }

        private static List<string> Fci(string path, string outDir, Action<string>? log)
        {
            var written = new List<string>(); var chunks = FciChunks(path);
            var final = new ushort[16][]; var width = new int[16]; var scale = new double[16]; var offs = new double[16]; var platform = "MTG"; var lines = new int[16];
            foreach (var f in chunks)
            {
                try
                {
                    var bytes = ProductHdf.Load(f); using var h5 = ProductHdf.Open(bytes);
                    var present = h5.Dataset("l1c_channels_present").Space.Dimensions;
                    var hr = present.Length > 0 && present[0] == 4;
                    var p = Str(h5, "platform"); if (p == "MTI1") platform = "MTG-I1"; else if (p == "MTI2") platform = "MTG-I2";
                    for (var ch = 0; ch < 16; ch++)
                    {
                        var name = hr ? FciHr[ch] : FciNormal[ch]; if (name == "_" || !Has(h5, "data/" + name)) continue;
                        var ds = h5.Dataset($"data/{name}/measured/effective_radiance"); var dims = ds.Space.Dimensions; if (dims.Length != 2) continue;
                        scale[ch] = Num(ds, "scale_factor"); offs[ch] = Num(ds, "add_offset");
                        var startRow = (int)ProductHdf.Numbers(h5.Dataset($"data/{name}/measured/start_position_row"))[0]; if (startRow == -1000000 || startRow < 0) continue;
                        var raw = ProductHdf.Words2D(bytes, $"data/{name}/measured/effective_radiance", out var w, out var h);
                        if (final[ch] == null) { final[ch] = new ushort[(long)w * w]; width[ch] = w; }   // come SatDump: immagine quadrata
                        if (w != width[ch]) continue;
                        for (var y = 0; y < h && startRow + y < w; y++)
                            for (var x = 0; x < w; x++) { var v = raw[y * w + x]; final[ch][(long)(startRow + y) * w + x] = v == 65535 ? (ushort)0 : (ushort)(v << 4); }
                        lines[ch] += h;
                    }
                }
                catch (Exception e) { log?.Invoke($"FCI {Path.GetFileName(f)}: {e.Message}"); }
            }
            for (var ch = 0; ch < 16; ch++)
            {
                if (final[ch] == null) continue;
                var w = width[ch]; var img = final[ch];
                for (var y = 0; y < w / 2; y++) for (var x = 0; x < w; x++) { var a = y * w + x; var b = (w - 1 - y) * w + x; (img[a], img[b]) = (img[b], img[a]); }   // capovolta
                var name = $"fci_ch{ch + 1:00}";
                ProductOutput.RawAndPreview(outDir, name, img, w, w, written);
                if (scale[ch] != 0 && offs[ch] != 0)
                {
                    var nu = ProductOutput.WavenumberOfMetres(FciWavelengths[ch]); var thermal = ch >= 8; var phys = new double[img.Length];
                    for (var i = 0; i < phys.Length; i++) { var c = img[i] >> 4; if (c == 0) { phys[i] = double.NaN; continue; } var r = offs[ch] + c * scale[ch]; phys[i] = thermal ? ProductOutput.BrightnessTemperature(r, nu) : r; }
                    if (thermal) ProductOutput.Temperature(outDir, name, phys, w, w, written); else ProductOutput.Stretched(outDir, name, phys, w, w, written);
                }
                log?.Invoke($"MTG FCI canale {ch + 1}: {w} x {w}, {lines[ch]} righe da {chunks.Count} file");
            }
            return written;
        }

        // ───────────── GK-2A AMI ─────────────
        private static List<string> Ami(string path, string outDir, Action<string>? log)
        {
            var written = new List<string>();
            var bytes = ProductHdf.Load(path); using var h5 = ProductHdf.Open(bytes);
            var parts = Str(h5, "file_name").Split('_'); var channel = (parts.Length > 3 ? parts[3] : "CH").ToUpperInvariant();
            var ds = h5.Dataset("image_pixel_values"); var dims = ds.Space.Dimensions; if (dims.Length != 2) return written;
            var bits = (int)Num(ds, "number_of_valid_bits_per_pixel", 14);
            var gain = Num(h5, "DN_to_Radiance_Gain") / Math.Pow(2, 16 - bits); var off = Num(h5, "DN_to_Radiance_Offset");
            var kappa = Num(h5, "Radiance_to_Albedo_c", 0);
            var raw = ProductHdf.Words2D(bytes, "image_pixel_values", out var w, out var h); var maxv = (1 << bits) - 1; var px = new ushort[raw.Length];
            for (var i = 0; i < px.Length; i++) px[i] = raw[i] == maxv ? (ushort)0 : (ushort)(raw[i] << (16 - bits));
            var name = "ami_" + channel.ToLowerInvariant();
            ProductOutput.RawAndPreview(outDir, name, px, w, h, written);
            double nm = 0; if (channel.Length > 2) double.TryParse(channel.Substring(2).TrimStart('0'), NumberStyles.Float, CultureInfo.InvariantCulture, out nm); nm *= 100;
            var phys = new double[px.Length];
            for (var i = 0; i < phys.Length; i++)
            {
                if (px[i] == 0 || gain == 0) { phys[i] = double.NaN; continue; }
                var rad = off + px[i] * gain;
                if (kappa > 0) phys[i] = rad * kappa;
                else if (nm > 0) phys[i] = ProductOutput.BrightnessTemperature(rad, 1e7 / nm);   // radianza in mW/m²/sr/cm⁻¹, come ABI
                else phys[i] = rad;
            }
            if (kappa > 0) ProductOutput.Stretched(outDir, name, phys, w, h, written, "_albedo"); else if (nm > 0) ProductOutput.Temperature(outDir, name, phys, w, h, written);
            log?.Invoke($"GK-2A AMI {channel}: {w} x {h}" + (kappa > 0 ? ", riflettente" : ""));
            return written;
        }

        // ───────────── MetOp-SG METimage (livello 1B) ─────────────
        private static readonly string[] MetimageChannels = { "vii_443", "vii_555", "vii_668", "vii_752", "vii_763", "vii_865", "vii_914", "vii_1240", "vii_1375", "vii_1630", "vii_2250", "vii_3740", "vii_3959", "vii_4050", "vii_6725", "vii_7325", "vii_8540", "vii_10690", "vii_12020", "vii_13345" };

        private static List<string> Metimage(string path, string outDir, Action<string>? log)
        {
            var written = new List<string>(); var bytes = ProductHdf.Load(path); using var h5 = ProductHdf.Open(bytes);
            for (var i = 0; i < MetimageChannels.Length; i++)
            {
                var p = "data/measurement_data/" + MetimageChannels[i]; if (!Has(h5, p)) continue;
                var ds = h5.Dataset(p); var dims = ds.Space.Dimensions; if (dims.Length != 2) continue;
                var maxv = (int)Num(ds, "valid_max", 65535); var shift = maxv == 1023 ? 6 : maxv == 4095 ? 4 : maxv == 8191 ? 3 : maxv == 16383 ? 2 : 0;
                var raw = ProductHdf.Words2D(bytes, p, out var mw, out var mh); var px = new ushort[raw.Length]; for (var k = 0; k < px.Length; k++) px[k] = (ushort)(raw[k] << shift);
                ProductOutput.RawAndPreview(outDir, $"metimage_ch{i + 1:00}", px, mw, mh, written);
                log?.Invoke($"MetOp-SG METimage canale {i + 1}: {dims[1]} x {dims[0]}");
            }
            return written;
        }

        // ───────────── FengYun-4 AGRI e GHI ─────────────
        private static List<string> Fy4(string path, string outDir, Action<string>? log, bool ghi)
        {
            var written = new List<string>(); var bytes = ProductHdf.Load(path); using var h5 = ProductHdf.Open(bytes);
            var n = ghi ? 7 : 14; var prefix = ghi ? "Data/NOMChannel" : "NOMChannel";
            for (var i = 0; i < n; i++)
            {
                var p = prefix + (i + 1).ToString("00", CultureInfo.InvariantCulture); if (!Has(h5, p)) continue;
                var ds = h5.Dataset(p); var dims = ds.Space.Dimensions; if (dims.Length != 2) continue;
                var raw = ProductHdf.Words2D(bytes, p, out var fw, out var fh); var px = new ushort[raw.Length]; for (var k = 0; k < px.Length; k++) px[k] = (ushort)(raw[k] << 4);
                ProductOutput.RawAndPreview(outDir, $"{(ghi ? "ghi" : "agri")}_ch{i + 1:00}", px, fw, fh, written);
                log?.Invoke($"FengYun-4 {(ghi ? "GHI" : "AGRI")} canale {i + 1}: {dims[1]} x {dims[0]}");
            }
            return written;
        }

        // ───────────── GPM GMI e DMSP SSMIS (stesso schema: swath/Tb o swath/Tc, scansione x pixel x canale) ─────────────
        private static List<string> Swaths(string path, string outDir, Action<string>? log, string prefix, string[] swaths, string var, string name)
        {
            var written = new List<string>(); using var h5 = ProductHdf.Open(path); var ch = 0;
            foreach (var swath in swaths)
            {
                if (!Has(h5, swath + "/" + var)) continue;
                var ds = h5.Dataset(swath + "/" + var); var d = ds.Space.Dimensions; if (d.Length != 3) { log?.Invoke(name + ": rango non 3"); continue; }
                var v = ds.Read<float[]>(); var rows = (int)d[0]; var cols = (int)d[1]; var chs = (int)d[2];
                for (var c = 0; c < chs; c++)
                {
                    var px = new ushort[rows * cols];
                    for (var y = 0; y < rows; y++) for (var x = 0; x < cols; x++) px[y * cols + x] = (ushort)Math.Clamp(v[(y * cols + x) * chs + c] * 100, 0, 65535);
                    ProductOutput.RawAndPreview(outDir, $"{prefix}_ch{++ch:00}", px, cols, rows, written);
                }
                log?.Invoke($"{name} {swath}: {cols} x {rows}, {chs} canali (temperatura x 100)");
            }
            return written;
        }

        private static List<string> Gmi(string path, string outDir, Action<string>? log) => Swaths(path, outDir, log, "gmi", new[] { "S1", "S2" }, "Tb", "GPM GMI");
        private static List<string> Ssmis(string path, string outDir, Action<string>? log) => Swaths(path, outDir, log, "ssmis", new[] { "S1", "S2", "S3", "S4" }, "Tc", "DMSP SSMIS");

        // ───────────── FengYun-2 S-VISSR (HDF) ─────────────
        private static List<string> SvissrHdf(string path, string outDir, Action<string>? log)
        {
            var written = new List<string>(); var bytes = ProductHdf.Load(path); using var h5 = ProductHdf.Open(bytes);
            string[] names = { "NOMChannelVIS1KM", "NOMChannelIR1", "NOMChannelIR2", "NOMChannelIR3", "NOMChannelIR4" };
            for (var i = 0; i < names.Length; i++)
            {
                if (!Has(h5, names[i])) continue;
                var raw = ProductHdf.Words2D(bytes, names[i], out var w, out var h); var px = new ushort[raw.Length];
                for (var k = 0; k < px.Length; k++) px[k] = raw[k] == 65535 ? (ushort)0 : i == 0 ? (ushort)(raw[k] << 10) : (ushort)(65535 - (raw[k] << 6));
                ProductOutput.RawAndPreview(outDir, $"svissr_ch{i + 1}", px, w, h, written);
                log?.Invoke($"FengYun-2 S-VISSR canale {i + 1}: {w} x {h}");
            }
            return written;
        }

        // ───────────── FengYun-3 MERSI (HDF) ─────────────
        private static List<string> Mersi(string path, string outDir, Action<string>? log)
        {
            var written = new List<string>(); var bytes = ProductHdf.Load(path); using var h5 = ProductHdf.Open(bytes);
            var sat = Str(h5, "Satellite Name"); var idx = 0;
            void Single(string p, int shift)
            {
                idx++; if (!Has(h5, p)) return;
                var raw = ProductHdf.Words2D(bytes, p, out var w, out var h); var px = new ushort[raw.Length]; for (var k = 0; k < px.Length; k++) px[k] = (ushort)(raw[k] << shift);
                ProductOutput.RawAndPreview(outDir, $"mersi_ch{idx:00}", px, w, h, written); log?.Invoke($"MERSI {sat} {p}: {w} x {h}");
            }
            void Multi(string p, int shift)
            {
                if (!Has(h5, p)) return; var ds = h5.Dataset(p); var d = ds.Space.Dimensions; if (d.Length != 3) return;
                var v = ProductHdf.Words(ds); var n = (int)d[0]; var h = (int)d[1]; var w = (int)d[2];
                for (var c = 0; c < n; c++)
                {
                    var px = new ushort[w * h]; for (var k = 0; k < px.Length; k++) px[k] = (ushort)(v[c * w * h + k] << shift);
                    ProductOutput.RawAndPreview(outDir, $"mersi_ch{++idx:00}", px, w, h, written);
                }
                log?.Invoke($"MERSI {sat} {p}: {w} x {h}, {n} canali");
            }
            if (sat == "FY-3E")        // MERSI-LL
            {
                Single("Data/EV_250_Emissive_b6", 0); Single("Data/EV_250_Emissive_b7", 0); Multi("Data/EV_1KM_Emissive", 0);
                Single("Data/EV_1KM_SWIR", 4); Single("Data/EV_1KM_HGS", 4); Single("Data/EV_1KM_HGS_ACC", 4); Single("Data/EV_1KM_LGS", 4); Single("Data/EV_1KM_MGS", 4);
            }
            else if (sat == "FY-3G")   // MERSI-RM
            {
                Multi("Data/EV_Reflectance", 0); Multi("Data/EV_Emissive", 0);
            }
            else                       // MERSI-2 (FY-3D), MERSI-3 (FY-3F/3H): come nel lettore di SatDump
            {
                Single("Data/EV_250_RefSB_b1", 4); Single("Data/EV_250_RefSB_b2", 4); Single("Data/EV_250_RefSB_b3", 4); Single("Data/EV_250_RefSB_b4", 4);
                Single("Data/EV_250_Emissive_b24", 0); Single("Data/EV_250_Emissive_b25", 0);
                Multi("Data/EV_1KM_RefSB", 4); Multi("Data/EV_1KM_Emissive", 0);
            }
            return written;
        }
    }
}
