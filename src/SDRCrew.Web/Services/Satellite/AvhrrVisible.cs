using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Visible channels of AVHRR/3 (ch1 0.63 um, ch2 0.86 um, ch3A 1.6 um) from 10-bit counts to albedo in percent. Two gains: below the break count the low-gain line applies, above it the
    /// high-gain one: albedo = slope * count + intercept. Coefficients are the NOAA operational ones (OSPO monthly visible calibration notices, Metop-B / Metop-C March 2026, NOAA-19 April 2025)
    /// and, for Metop-A, the pre-launch values of the NOAA KLM User's Guide, Appendix D (not updated in orbit: a few per cent too low for a satellite that old).
    /// Counts are not corrected for a space view: the dark count sits inside the intercept.
    /// </summary>
    public static class AvhrrVisible
    {
        public sealed record Gain(double SlopeLow, double InterceptLow, double SlopeHigh, double InterceptHigh, double Break)
        {
            public double Albedo(double count) => Math.Max(0, count <= Break ? SlopeLow * count + InterceptLow : SlopeHigh * count + InterceptHigh);
            /// <summary>The two lines meet at the break: how far apart they are there (albedo points); a typing error in a coefficient shows up here.</summary>
            public double Mismatch => Math.Abs((SlopeLow * Break + InterceptLow) - (SlopeHigh * Break + InterceptHigh));
        }

        /// <summary>Spacecraft id in the AVHRR packet header -> name, then ch1, ch2, ch3A.</summary>
        public static readonly IReadOnlyDictionary<int, (string Name, Gain Ch1, Gain Ch2, Gain Ch3A, string Source)> Sets = new Dictionary<int, (string, Gain, Gain, Gain, string)>
        {
            [11] = ("Metop-B", new(0.05817, -2.291, 0.1723, -59.45, 500.62), new(0.06649, -2.685, 0.1959, -67.76, 503.00), new(0.03353, -1.409, 0.2336, -101.59, 500.85), "NOAA OSPO, March 2026"),
            [13] = ("Metop-C", new(0.05630, -2.273, 0.1650, -56.46, 498.68), new(0.06781, -2.777, 0.1987, -68.21, 500.01), new(0.03368, -1.367, 0.2370, -102.75, 498.72), "NOAA OSPO, March 2026"),
            [119] = ("NOAA-19", new(0.05643, -2.194, 0.1665, -57.22, 496.43), new(0.06777, -2.628, 0.2019, -69.69, 500.37), new(0.027174, -1.0881, 0.18798, -81.491, 496.11), "NOAA OSPO, April 2025 (3A: KLM pre-launch)"),
            [118] = ("NOAA-18", new(0.05400, -2.130, 0.16100, -55.37, 500.54), new(0.05290, -2.084, 0.15873, -55.31, 500.40), new(0.02618, -0.982, 0.18492, -80.88, 500.56), "NOAA KLM User's Guide, pre-launch (D.4-4)"),
            [115] = ("NOAA-15", new(0.0568, -2.1874, 0.1633, -54.9928, 496), new(0.0596, -2.4096, 0.1629, -55.2436, 511), new(0.0275, -1.0684, 0.1846, -78.1691, 491), "NOAA KLM User's Guide, pre-launch (D.1-6)"),
            [12] = ("Metop-A", new(0.053714, -2.171861, 0.158723, -54.782424, 500.54), new(0.0545174, -2.167, 0.16192, -55.91, 500.40), new(0.026446, -1.087, 0.18369, -80.01, 500.56), "NOAA KLM User's Guide, pre-launch"),
        };

        /// <summary>Solar constants of channels 1, 2 and 3A from SatDump's AVHRR calibration table, by spacecraft identifier.</summary>
        private static readonly Dictionary<int, double[]> SolarConstants = new()
        {
            [115] = new[] { 138.7, 235.4, 10.6 }, [118] = new[] { 130.3, 246.0, 13.53 }, [119] = new[] { 126.773, 225.698, 10.656 },
            [11] = new[] { 140.31466, 245.00387, 13.084568 }, [13] = new[] { 133.33968, 223.41389, 13.30382 },
        };

        public static bool Has(int scid) => Sets.ContainsKey(scid);

        // ---- Sun
        /// <summary>Solar declination (rad), equation of time (minutes) and the Earth-Sun distance in AU for a UTC time (NOAA low-precision solar position, good to about 0.01 degrees).</summary>
        public static (double Declination, double EquationOfTime, double DistanceAu) Sun(DateTime utc)
        {
            var doy = utc.DayOfYear; var g = 2 * Math.PI / 365.0 * (doy - 1 + (utc.Hour - 12) / 24.0 + utc.Minute / 1440.0 + utc.Second / 86400.0);
            var decl = 0.006918 - 0.399912 * Math.Cos(g) + 0.070257 * Math.Sin(g) - 0.006758 * Math.Cos(2 * g) + 0.000907 * Math.Sin(2 * g) - 0.002697 * Math.Cos(3 * g) + 0.00148 * Math.Sin(3 * g);
            var eot = 229.18 * (0.000075 + 0.001868 * Math.Cos(g) - 0.032077 * Math.Sin(g) - 0.014615 * Math.Cos(2 * g) - 0.040849 * Math.Sin(2 * g));
            var dist = 1.000110 + 0.034221 * Math.Cos(g) + 0.001280 * Math.Sin(g) + 0.000719 * Math.Cos(2 * g) + 0.000077 * Math.Sin(2 * g); // inverse-square form of the Spencer series gives (1/r)^2
            return (decl, eot, 1 / Math.Sqrt(dist));
        }

        /// <summary>Cosine of the solar zenith angle at a place and time.</summary>
        public static double CosZenith(DateTime utc, double latDeg, double lonDeg)
        {
            var (decl, eot, _) = Sun(utc); var minutes = utc.Hour * 60 + utc.Minute + utc.Second / 60.0;
            var trueSolarTime = minutes + eot + 4 * lonDeg; var ha = (trueSolarTime / 4 - 180) * Math.PI / 180; var lat = latDeg * Math.PI / 180;
            return Math.Sin(lat) * Math.Sin(decl) + Math.Cos(lat) * Math.Cos(decl) * Math.Cos(ha);
        }

        /// <summary>
        /// Writes albedo pictures (8-bit: 0 % black, 100 % white) of the visible channels and, when a TLE gives the geography, reflectance pictures corrected for the Sun's height
        /// (albedo / cos(zenith) / (Sun-Earth distance in AU)^2... see note below), plus a statistics file. Returns the files.
        /// </summary>
        public static List<string> Write(IReadOnlyList<AvhrrLine> lines, string outDir, Func<(string L1, string L2)?>? tle, Action<string>? log = null)
        {
            var files = new List<string>(); var n = lines.Count; if (n < 20) return files;
            var scid = lines.GroupBy(l => l.Scid).OrderByDescending(g => g.Count()).First().Key; if (!Sets.TryGetValue(scid, out var set)) { log?.Invoke($"Albedo AVHRR: satellite {scid} senza coefficienti del visibile."); return files; }
            var stats = new List<string> { $"{set.Name} (id {scid}), {n} righe; coefficienti: {set.Source}" };
            double[][]? lat = null, lon = null; int[]? pxIdx = null;
            var t = tle?.Invoke(); if (t != null) { try { (lat, lon, pxIdx) = AvhrrGeo.Locate(lines, t.Value.L1, t.Value.L2); } catch { lat = null; } }
            // for the composites: where the pass is, and the radiance behind each albedo picture
            if (lat != null && pxIdx != null && lines.All(l => l.Utc != null))
                GeoRef.FromPass(2048, pxIdx, lat, lon!, lines.Select(l => l.Utc!.Value).ToList()).Save(outDir, "scena_avhrr_3");
            foreach (var (idx, gain, name) in new[] { (0, set.Ch1, "ch1"), (1, set.Ch2, "ch2"), (2, set.Ch3A, "ch3a") })
            {
                var is3 = name == "ch3a"; var sel = Enumerable.Range(0, n).Where(i => !is3 || lines[i].Is3A).ToArray(); if (sel.Length < 20) continue;
                var img = new byte[2048 * n]; var all = new List<double>(); var refl = lat != null ? new byte[2048 * n] : null;
                foreach (var li in sel)
                {
                    var L = lines[li]; var cosz = new double[2048]; double au = 1;
                    if (lat != null && L.Utc != null && pxIdx != null)
                    {
                        au = Sun(L.Utc.Value).DistanceAu; var la = lat[li]; var lo = lon![li];
                        for (var k = 0; k + 1 < pxIdx.Length; k++)
                            for (var p = pxIdx[k]; p <= pxIdx[k + 1] && p < 2048; p++)
                            {
                                if (double.IsNaN(la[k]) || double.IsNaN(la[k + 1])) { cosz[p] = double.NaN; continue; }
                                var f = (p - pxIdx[k]) / (double)Math.Max(1, pxIdx[k + 1] - pxIdx[k]);
                                var plon = lo[k] + (lo[k + 1] - lo[k]) * f; if (Math.Abs(lo[k + 1] - lo[k]) > 180) plon = lo[k];
                                cosz[p] = CosZenith(L.Utc.Value, la[k] + (la[k + 1] - la[k]) * f, plon);
                            }
                    }
                    for (var px = 0; px < 2048; px++)
                    {
                        var a = gain.Albedo(L.Earth[idx][px]); if (px % 32 == 0) all.Add(a);
                        img[li * 2048 + px] = (byte)Math.Clamp((int)Math.Round(a / 100 * 255), 0, 255);
                        if (refl != null && !double.IsNaN(cosz[px]) && cosz[px] > 0.17) // Sun at least 10 degrees above the horizon
                        {
                            // KLM defines the albedo at the mean Earth-Sun distance, so the reflectance is albedo / cos(zenith) scaled by the squared distance
                            var r = a / 100 / cosz[px] * au * au; refl[li * 2048 + px] = (byte)Math.Clamp((int)Math.Round(r * 255 / 1.2), 0, 255);
                        }
                    }
                }
                all.Sort(); stats.Add($"{name}: albedo 5%/50%/95% = {all[all.Count / 20]:0.0} / {all[all.Count / 2]:0.0} / {all[all.Count * 19 / 20]:0.0} %, massimo {all[^1]:0.0} %");
                var png = Path.Combine(outDir, $"avhrr_{name}_albedo.png"); PngWriter.Save(png, img, 2048, n, 1); files.Add(png);
                // radiance = F / pi * reflectance, with the solar constants and band factors SatDump uses
                if (SolarConstants.TryGetValue(scid, out var solar))
                {
                    var channel = name == "ch1" ? 0 : name == "ch2" ? 1 : 2;
                    var factor = new[] { 1.0345143074006786, 1.2401744729666442, 1.3026239067055392 }[channel];
                    new GeoRef { Width = 2048, Height = n, Radiance = new(solar[channel] / Math.PI * factor, 0, "albedo") }.Save(outDir, $"avhrr_{name}");
                }
                if (refl != null) { var rp = Path.Combine(outDir, $"avhrr_{name}_riflettanza.png"); PngWriter.Save(rp, refl, 2048, n, 1); files.Add(rp); }
            }
            if (files.Count > 0) { File.WriteAllLines(Path.Combine(outDir, "avhrr_albedo.txt"), stats); foreach (var s in stats) log?.Invoke("Albedo AVHRR: " + s); }
            return files;
        }
    }
}
