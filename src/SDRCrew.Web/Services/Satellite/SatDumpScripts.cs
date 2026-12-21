using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The colour composites of SatDump (GPL-3, credited in the program), run from their own formulas: the names and expressions of its instrument
    /// configuration files are embedded, with their colour tables. After a decode the channel pictures of an output folder are recognised by name and
    /// every composite whose channels are there is written. Calibrated channels: temperatures are read back from our temperature pictures; albedo is taken
    /// from our AVHRR albedo pictures, or else from the raw counts (so those composites are only approximately like SatDump's). The sun's angle and the map
    /// underneath need a position file beside the pictures (<see cref="GeoRef"/>), radiances of reflected light a calibration in it.
    /// </summary>
    public static class SatDumpScripts
    {
        private static readonly Lazy<Dictionary<string, List<(string Name, string Expression)>>> All = new(() =>
        {
            using var s = Resource("satdump_composites.json.gz");
            using var z = new GZipStream(s, CompressionMode.Decompress);
            using var doc = JsonDocument.Parse(z);
            return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(e => (e[0].GetString()!, e[1].GetString()!)).ToList());
        });

        private static readonly Dictionary<string, PngReader.Picture> Luts = new();

        private static Stream Resource(string name) =>
            typeof(SatDumpScripts).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Satellite.Data." + name) ?? throw new FileNotFoundException(name);

        public static IReadOnlyDictionary<string, List<(string Name, string Expression)>> Composites => All.Value;

        private static readonly Dictionary<string, PngReader.Picture> Maps = new();

        /// <summary>One of the world maps of SatDump (latitude / longitude, the whole Earth), used underneath some composites.</summary>
        internal static PngReader.Picture Map(string name)
        {
            lock (Maps)
            {
                if (Maps.TryGetValue(name, out var p)) return p;
                using var s = Resource("satdump_maps.zip");
                using var zip = new ZipArchive(s, ZipArchiveMode.Read);
                var entry = zip.GetEntry(name + ".png") ?? throw new FileNotFoundException(name);
                using var from = entry.Open();
                var bytes = new MemoryStream();
                from.CopyTo(bytes);
                return Maps[name] = PngReader.Read(bytes.ToArray());
            }
        }

        internal static PngReader.Picture Lut(string path)
        {
            lock (Luts)
            {
                if (Luts.TryGetValue(path, out var p)) return p;
                using var s = Resource("satdump_luts.zip");
                using var zip = new ZipArchive(s, ZipArchiveMode.Read);
                var entry = zip.GetEntry(path) ?? throw new FileNotFoundException(path);
                using var from = entry.Open();
                var bytes = new MemoryStream();
                from.CopyTo(bytes);
                return Luts[path] = PngReader.Read(bytes.ToArray());
            }
        }

        public sealed class Channel
        {
            public required int Width, Height;
            /// <summary>Counts as 0..1; null when only a calibrated picture exists.</summary>
            public Func<float[]>? Raw;
            /// <summary>Brightness temperature in kelvin (NaN = no data).</summary>
            public Func<float[]>? Kelvin;
            /// <summary>Albedo 0..1.</summary>
            public Func<float[]>? Albedo;
            /// <summary>Where the pixels are and when they were taken, if the decoder could tell.</summary>
            public GeoRef? Geo;
            /// <summary>Radiance of reflected sunlight, in the units SatDump uses for this instrument (NaN = no data).</summary>
            public Func<float[]>? Radiance;
            /// <summary>cm⁻¹, for the thermal channels whose radiance can be asked for (0 = not known).</summary>
            public double Wavenumber;
        }

        private static readonly (string Pattern, string Instrument, Func<string, string[]> Names)[] Files =
        {
            (@"^virr_ch(\d+)$", "virr", One),
            (@"^(?:.*_)?avhrr_ch(\d[ab]?)$", "avhrr_3", Avhrr),
            (@"^(?:.*_)?msumr_ch(\d)$", "msu_mr", One),
            (@"^(?:.*_)?apid(6[4-9])$", "msu_mr", a => new[] { (int.Parse(a) - 63).ToString() }),
            (@"^metimage_(\d+)$", "metimage", One),
            (@"^ahi_ch0*(\d+)$", "ahi", One),
            (@"^abi_ch0*(\d+)$", "abi", One),
            (@"^fci_ch0*(\d+)$", "fci", One),
            (@"^ami_([a-z]{2}\d{3})$", "ami", a => new[] { a.ToUpperInvariant() }),
            // FY-2: IR1 10.8, IR2 12, IR3 6.7, IR4 3.7 um; SatDump numbers them by product order (visible = 1)
            (@"^fy2_ir([1-4])$", "fy2-svissr", a => new[] { a switch { "1" => "4", "2" => "5", "3" => "3", _ => "2" } }),
            (@"^gvar\d+_ir([1-4])$", "goesn_imager", a => new[] { (int.Parse(a) + 1).ToString() }),
            (@"^modis_(\w+)$", "modis", One),
            (@"^mersi_ch0*(\d+)$", "mersi", One),
            (@"^ocm_(\d)$", "ocm_oc2", One),
            (@"^mtvza_0*(\d+)$", "mtvza", One),
            (@"^avhrr_(\d)$", "avhrr_3", Avhrr),
            (@"^mersi2_(\d+)$", "mersi2", One),
            (@"^viirs_([A-Za-z]+\d*)$", "viirs", a => new[] { Regex.Replace(a.ToLowerInvariant(), @"^([a-z]+)0*(?=\d)", "$1") }),
            (@"^atms_0*(\d+)$", "atms", One),
            (@"^mhs_h?0*(\d+)$", "mhs", One),
            (@"^amsu_a_0*(\d+)$", "amsu_a", One),
            (@"^amsu_a1_(\d+)$", "amsu_a", a => new[] { (int.Parse(a) + 2).ToString() }),
            (@"^amsu_a2_(\d+)$", "amsu_a", One),
            (@"^hirs_0*(\d+)$", "hirs", One),
            (@"^airs_(\d+)$", "airs", One),
            (@"^airs_hd_(\d+)$", "airs_hd", One),
            (@"^mwri_(\d+)$", "mwri", One),
            (@"^mwts2_(\d+)$", "mwts2", One),
            (@"^mwhs2_0*(\d+)$", "mwhs2", One),
            (@"^mws_(\d+)$", "metopsg_mws", One),
            (@"^msugs_vis(\d)_a$", "msu_gs", One),
            (@"^msugs_ir(\d+)$", "msu_gs", One),
            (@"^msg_ch0*(\d+)_\w+$", "seviri", One),
            (@"^seviri_ch0*(\d+)$", "seviri", One),
            (@"^ascat_(\d)$", "ascat", One),
            (@"^iasi_sample_0*(\d+)$", "iasi", One),
            (@"^ceres_(longwave|shortwave|total)$", "ceres", a => new[] { a[..1] }),
            (@"^kmss1_(\d)$", "kmss_msu100", One),
            (@"^msu100_1_(\d)$", "kmss_msu100", One),
        };

        private static string[] One(string a) => new[] { a };
        private static string[] Avhrr(string a) => a == "3" ? new[] { "3", "3a", "3b" } : new[] { a };

        /// <summary>Finds the channel pictures of one folder, grouped by instrument.</summary>
        public static Dictionary<string, Dictionary<string, Channel>> Channels(string folder)
        {
            var found = new Dictionary<string, Dictionary<string, Channel>>();
            foreach (var path in Directory.EnumerateFiles(folder, "*.png").OrderBy(p => p, StringComparer.Ordinal))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                var kind = "";
                foreach (var suffix in new[] { "_16bit", "_temperatura", "_bt", "_albedo", "_calibrato", "_riflettanza" })
                    if (name.EndsWith(suffix, StringComparison.Ordinal)) { kind = suffix; name = name[..^suffix.Length]; break; }
                if (kind is "_calibrato" or "_riflettanza") continue;
                // calibrated sounder pictures with a fixed grey scale: mhs_tb_ch1, hirs_tb_ch01, atms_01_tb
                var tb = Regex.Match(name, @"^(mhs|amsu_a1|amsu_a2|hirs)_tb_ch0*(\d+)$");
                if (tb.Success)
                {
                    kind = "_tb";
                    name = tb.Groups[1].Value switch { "amsu_a1" or "amsu_a2" => "amsu_a_" + tb.Groups[2].Value, var other => other + "_" + tb.Groups[2].Value };
                }
                else if (name.StartsWith("atms_", StringComparison.Ordinal) && name.EndsWith("_tb", StringComparison.Ordinal)) { kind = "_tb"; name = name[..^3]; }
                foreach (var (pattern, instrument, names) in Files)
                {
                    var m = Regex.Match(name, pattern);
                    if (!m.Success) continue;
                    var size = Size(path);
                    if (size.Width == 0) break;
                    if (!found.TryGetValue(instrument, out var set)) found[instrument] = set = new();
                    foreach (var channel in names(m.Groups[1].Value))
                    {
                        if (!set.TryGetValue(channel, out var c)) set[channel] = c = new Channel { Width = size.Width, Height = size.Height };
                        else if (c.Width != size.Width || c.Height != size.Height) continue;
                        var file = path;
                        var values = new Lazy<float[]>(() => PngReader.Read(File.ReadAllBytes(file)).Samples);
                        // MODIS and MSU-MR temperature pictures use the Meteor grey scale, the others 330..180 K
                        var meteorScale = instrument is "modis" or "msu_mr";
                        if (kind == "_temperatura")
                            c.Kelvin = () => values.Value.Select(v => v <= 0 ? float.NaN
                                : meteorScale ? 273.15f + (float)(MeteorMsuCalibration.WarmestC - v * (MeteorMsuCalibration.WarmestC - MeteorMsuCalibration.ColdestC))
                                : 330 - v * 150).ToArray();
                        else if (kind == "_tb")
                        {
                            var (bottom, span) = instrument == "hirs" ? (150f, 180f) : (100f, 220f);
                            c.Kelvin = () => values.Value.Select(v => v <= 0 ? float.NaN : bottom + v * span).ToArray();
                        }
                        else if (kind == "_bt") c.Kelvin = () => values.Value.Select(v => v <= 0 ? float.NaN : 273.15f + 50 - v * 140).ToArray();
                        else if (kind == "_albedo") { if (instrument == "avhrr_3") c.Albedo = () => values.Value; }
                        else c.Raw = () => values.Value;                      // the 16-bit picture sorts after the preview and wins
                        c.Geo ??= GeoRef.Load(GeoRef.PathFor(folder, name)) is { } own && (own.Geos != null || own.Grid != null) ? own
                            : GeoRef.Load(GeoRef.PathFor(folder, "scena_" + instrument));
                        c.Wavenumber = WavenumberOf(instrument, channel);
                        if (GeoRef.Load(GeoRef.PathFor(folder, name))?.Radiance is { } rad)
                            c.Radiance = () =>
                            {
                                var from = rad.From == "albedo" ? c.Albedo : c.Raw;
                                return from == null ? Array.Empty<float>() : from().Select(v => v <= 0 ? float.NaN : (float)Math.Max(0, rad.Offset + rad.Gain * v)).ToArray();
                            };
                    }
                    break;
                }
            }
            return found;
        }

        /// <summary>Centre of the thermal channels named by the composites that ask for a radiance (cm⁻¹); 0 for the others.</summary>
        private static double WavenumberOf(string instrument, string channel)
        {
            var um = (instrument, channel) switch
            {
                ("ami", "IR105") => 10.5,
                ("goesn_imager", "2") => 3.9, ("goesn_imager", "4") => 10.7, ("goesn_imager", "5") => 12.0,
                ("msu_gs", "4") => 3.8, ("msu_gs", "5") => 6.4, ("msu_gs", "6") => 8.0, ("msu_gs", "7") => 8.7, ("msu_gs", "8") => 9.7, ("msu_gs", "9") => 10.7, ("msu_gs", "10") => 11.9,
                ("seviri", "4") => 3.9, ("seviri", "5") => 6.2, ("seviri", "6") => 7.3, ("seviri", "7") => 8.7, ("seviri", "8") => 9.7, ("seviri", "9") => 10.8, ("seviri", "10") => 12.0, ("seviri", "11") => 13.4,
                _ => 0,
            };
            if (um > 0) return 1e4 / um;
            if (instrument != "mhs") return 0;
            var ghz = channel switch { "1" => 89.0, "2" => 157.0, "3" or "4" => 183.31, "5" => 190.31, _ => 0.0 };
            return ghz / 29.9792458;
        }

        private static (int Width, int Height) Size(string path)
        {
            using var f = File.OpenRead(path);
            var b = new byte[24];
            if (f.ReadAtLeast(b, 24, throwOnEndOfStream: false) < 24) return (0, 0);
            return (b[16] << 24 | b[17] << 16 | b[18] << 8 | b[19], b[20] << 24 | b[21] << 16 | b[22] << 8 | b[23]);
        }

        /// <summary>Writes, in every folder below <paramref name="root"/> that holds channel pictures, the composites that can be built from them.</summary>
        public static List<string> ApplyToFolder(string root, Action<string>? log = null)
        {
            var written = new List<string>();
            if (!Directory.Exists(root)) return written;
            foreach (var folder in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Prepend(root).ToList())
            {
                foreach (var (instrument, channels) in Channels(folder))
                {
                    // the MERSI generation is told by how many channels there are
                    var config = instrument != "mersi" ? instrument : channels.Count > 22 ? "mersi2" : channels.Count == 20 ? "mersi1" : channels.Count == 19 ? "mersirm" : "mersill";
                    if (!All.Value.TryGetValue(config, out var list)) continue;
                    foreach (var (name, expression) in list)
                    {
                        try
                        {
                            if (Render(expression, channels) is not { } picture) continue;
                            var dir = Path.Combine(folder, "composizioni");
                            Directory.CreateDirectory(dir);
                            var path = Path.Combine(dir, $"{config}_{string.Concat(name.Split(Path.GetInvalidFileNameChars())).Replace(' ', '_')}.png");
                            PngWriter.Save(path, picture.Pixels, picture.Width, picture.Height, picture.Channels);
                            written.Add(path);
                        }
                        catch (Exception e) when (e is FormatException or InvalidDataException or IOException)
                        {
                            log?.Invoke($"Composizione {name}: {e.Message}");
                        }
                    }
                }
            }
            if (written.Count > 0) log?.Invoke($"Composizioni a colori: {written.Count}");
            return written;
        }

        /// <summary>One composite (8-bit grey or RGB); null when a channel it needs is not there.</summary>
        public static (byte[] Pixels, int Width, int Height, int Channels)? Render(string expression, IReadOnlyDictionary<string, Channel> channels)
        {
            var script = new SatDumpExpression(expression, channels);
            if (!script.Ready) return null;
            var (width, height) = (script.Width, script.Height);
            var outputs = script.Outputs;
            var n = outputs.Count >= 3 ? 3 : 1;
            var pixels = new byte[(long)width * height * n];
            System.Threading.Tasks.Parallel.For(0, height, y =>
            {
                for (var x = 0; x < width; x++)
                {
                    var i = y * width + x;
                    for (var c = 0; c < n; c++)
                    {
                        var v = outputs[c](i);
                        pixels[(long)i * n + c] = double.IsNaN(v) ? (byte)0 : (byte)Math.Clamp(v * 255, 0, 255);
                    }
                }
            });
            return (pixels, width, height, n);
        }
    }
}
