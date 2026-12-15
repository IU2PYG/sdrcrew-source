using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>One AVHRR/3 scan line as received (raw 10-bit counts) with its calibration data.</summary>
    public sealed class AvhrrLine
    {
        public int Scid; public int Day; public long Ms; public bool Is3A; public DateTime? Utc;
        public ushort[][] Earth = Array.Empty<ushort[]>();   // [channel 0..4][2048]
        public ushort[][] Space = Array.Empty<ushort[]>();   // [channel][10]
        public ushort[][] Bb = Array.Empty<ushort[]>();      // [channel][10] internal calibration target (back scan)
        public int[] Prt = new int[3];
    }

    /// <summary>
    /// Thermal-infrared calibration of MetOp AVHRR/3 lines to brightness temperature (channels 3B, 4, 5), following the NOAA KLM User's Guide (section 7.1.2.4) / EUMETSAT chain:
    /// platinum thermometer counts to temperature (quadratic), mean of the four thermometers as target temperature, effective temperature T* = A + B T, Planck radiance of the target,
    /// two-point linear radiance from the mean space and target counts of five lines, quadratic non-linearity correction (channels 4 and 5), inverse Planck, T = (T* - A) / B.
    /// Coefficients (A, B, central wavenumbers, space radiance, non-linearity terms, thermometer polynomials) are the published values for MetOp-A/B/C (read via the Apache-2.0 pygac
    /// coefficient file, see THIRD_PARTY_NOTICES.md). Verified for plausibility only (no reference product): on a real MetOp-B pass the target comes out at about 12.7 C and the
    /// channel 4 / 5 scene temperatures are physical, with channel 4 - channel 5 of a few tenths of a kelvin over cloud and sea.
    /// </summary>
    public static class AvhrrCalibration
    {
        private const double C1 = 1.1910427e-5, C2 = 1.4387752;
        private sealed record Ch(double Nu, double A, double B, double Ns, double B0, double B1, double B2);
        private static readonly Dictionary<int, (double[][] Prt, Ch Ch3b, Ch Ch4, Ch Ch5)> Sats = new()
        {
            [12] = (PrtAB, new Ch(2687.0392, 2.0582306816, 0.9965700053, 0, 0, 0, 0), new Ch(927.2763, 0.5641819694, 0.9984932737, -4.98, 5.44, -0.10152, 0.00046964), new Ch(837.80762, 0.3842947904, 0.9988748673, -3.4, 3.84, -0.06249, 0.00025239)),
            [11] = (PrtAB, new Ch(2664.3384, 1.7658464450, 0.9970158319, 0, 0, 0, 0), new Ch(933.71521, 0.5178945149, 0.9986240957, -4.98, 5.44, -0.10152, 0.00046964), new Ch(839.72764, 0.4001296383, 0.9988311678, -3.4, 3.84, -0.06249, 0.00025239)),
            [119] = (PrtN19, new Ch(2670.2425, 1.6820200170457578, 0.9974112191806167, 0, 0, 0, 0), new Ch(927.92374, 0.39366677255917354, 0.9986718662850276, -5.49, 5.7, -0.11187, 0.00054668), new Ch(831.28619, 0.2633947633588976, 0.9990463103920997, -3.39, 3.58, -0.05991, 0.00024985)),
            // NOAA-18 and NOAA-15: KLM tables D.4-1..3, D.4-7 and D.1-8, D.1-11, D.1-14 (not in the pygac file read for the others)
            [118] = (PrtN18, new Ch(2659.7952, 1.698704, 0.996960, 0, 0, 0, 0), new Ch(928.1460, 0.436645, 0.998607, -5.53, 5.82, -0.11069, 0.00052337), new Ch(833.2532, 0.253179, 0.999057, -2.22, 2.67, -0.04360, 0.00017715)),
            [115] = (PrtN15, new Ch(2695.9743, 1.621256, 0.998015, 0, 0, 0, 0), new Ch(925.4075, 0.337810, 0.998719, -4.50, 4.76, -0.0932, 0.0004524), new Ch(839.8979, 0.304558, 0.999024, -3.61, 3.83, -0.0659, 0.0002811)),
            [13] = (PrtC, new Ch(2707.6457, 1.7824614097, 0.9976376937, 0, 0, 0, 0), new Ch(931.89092, 0.5647288036, 0.9984918779, -6.27, 6.58, -0.13203, 0.00065922), new Ch(832.69445, 0.3916217084, 0.9988509219, -2.55, 3.23, -0.05692, 0.00024963)),
        };
        private static double[][] PrtAB => new[] { new[] { 276.6194, 0.050919, 1.471e-6 }, new[] { 276.6511, 0.050892, 1.489e-6 }, new[] { 276.6597, 0.050845, 1.521e-6 }, new[] { 276.3685, 0.050992, 1.482e-6 } };
        private static double[][] PrtN19 => new[] { new[] { 276.6067, 0.051111, 1.405783e-6 }, new[] { 276.6119, 0.05109, 1.496037e-6 }, new[] { 276.6311, 0.051033, 1.49699e-6 }, new[] { 276.6268, 0.051058, 1.49311e-6 } };
        private static double[][] PrtN18 => new[] { new[] { 276.601, 0.05090, 1.657e-6 }, new[] { 276.683, 0.05101, 1.482e-6 }, new[] { 276.565, 0.05117, 1.313e-6 }, new[] { 276.615, 0.05103, 1.484e-6 } };
        private static double[][] PrtN15 => new[] { new[] { 276.60157, 0.051045, 1.36328e-6 }, new[] { 276.62531, 0.050909, 1.47266e-6 }, new[] { 276.67413, 0.050907, 1.47656e-6 }, new[] { 276.59258, 0.050966, 1.47656e-6 } };
        private static double[][] PrtC => new[] { new[] { 276.5862, 0.051051, 1.474208e-6 }, new[] { 276.6136, 0.051029, 1.472138e-6 }, new[] { 276.5975, 0.051065, 1.469268e-6 }, new[] { 276.4595, 0.05099, 1.506223e-6 } };

        public sealed record Result(IReadOnlyList<string> Images, double MeanTargetC, int CalibratedLines);

        /// <summary>Calibrated brightness-temperature pictures (8 bit, white = cold, -90..+50 C) of channels 3B/4/5 and a statistics file.</summary>
        public static Result Process(IReadOnlyList<AvhrrLine> lines, string outDir, Action<string>? log = null, Func<(string L1, string L2)?>? tle = null)
        {
            var images = new List<string>(); var n = lines.Count; if (n < 20) return new Result(images, double.NaN, 0);
            try { images.AddRange(AvhrrVisible.Write(lines, outDir, tle, log)); } catch (Exception ex) { log?.Invoke("Albedo AVHRR non riuscito: " + ex.Message); }
            var scid = lines.GroupBy(l => l.Scid).OrderByDescending(g => g.Count()).First().Key; if (!Sats.TryGetValue(scid, out var k)) { log?.Invoke($"Calibrazione AVHRR: satellite {scid} senza coefficienti."); return new Result(images, double.NaN, 0); }
            // target temperature: a line with three zero thermometer counts starts a set; the next four lines carry thermometers 1..4
            var tbb = new double[n]; for (var i = 0; i < n; i++) tbb[i] = double.NaN; var temps = new List<double>(); var phase = -1; double current = double.NaN; var firstSetStart = -1;
            for (var i = 0; i < n; i++)
            {
                var p = lines[i].Prt; var sum = p[0] + p[1] + p[2];
                if (sum < 20) { phase = 0; temps.Clear(); if (!double.IsNaN(current)) { } continue; }
                if (phase >= 0 && phase < 4)
                {
                    var c = (p[0] + p[1] + p[2]) / 3.0; var co = k.Prt[phase]; temps.Add(co[0] + co[1] * c + co[2] * c * c); phase++;
                    if (phase == 4) { current = temps.Average(); if (firstSetStart < 0) firstSetStart = i; }
                }
                tbb[i] = current;
            }
            if (firstSetStart < 0) { log?.Invoke("Calibrazione AVHRR: nessun ciclo completo dei termometri."); return new Result(images, double.NaN, 0); }
            var first = tbb.First(t => !double.IsNaN(t)); for (var i = 0; i < n; i++) if (double.IsNaN(tbb[i])) tbb[i] = first;
            var chans = new[] { (Idx: 2, C: k.Ch3b, Name: "ch3b"), (Idx: 3, C: k.Ch4, Name: "ch4"), (Idx: 4, C: k.Ch5, Name: "ch5") };
            var stats = new List<string> { $"MetOp SCID {scid}, {n} righe, temperatura media del corpo nero interno {tbb.Average() - 273.15:0.00} C" }; var calibrated = 0;
            foreach (var (idx, c, name) in chans)
            {
                var sel = name == "ch3b" ? Enumerable.Range(0, n).Where(i => !lines[i].Is3A).ToArray() : Enumerable.Range(0, n).ToArray(); if (sel.Length < 20) continue;
                var img = new byte[2048 * n]; var all = new List<double>(); var okLines = 0;
                for (var li = 0; li < n; li++)
                {
                    var L = lines[li]; if (name == "ch3b" && L.Is3A) continue;
                    double cs = 0, cb = 0; var m = 0;
                    for (var w = Math.Max(0, li - 2); w <= Math.Min(n - 1, li + 2); w++) { if (name == "ch3b" && lines[w].Is3A) continue; cs += lines[w].Space[idx].Average(v => (double)v); cb += lines[w].Bb[idx].Average(v => (double)v); m++; }
                    if (m == 0) continue; cs /= m; cb /= m; if (Math.Abs(cs - cb) < 30) continue;
                    var ts = c.A + c.B * tbb[li]; var nbb = C1 * Math.Pow(c.Nu, 3) / (Math.Exp(C2 * c.Nu / ts) - 1); okLines++;
                    for (var px = 0; px < 2048; px++)
                    {
                        var ce = (double)L.Earth[idx][px]; var nl = c.Ns + (nbb - c.Ns) * (cs - ce) / (cs - cb);
                        var ne = nl + c.B0 + c.B1 * nl + c.B2 * nl * nl; double t;
                        if (ne <= 0.001) t = 150; else { var tstar = C2 * c.Nu / Math.Log(1 + C1 * Math.Pow(c.Nu, 3) / ne); t = (tstar - c.A) / c.B; }
                        var tc = t - 273.15; if (px % 64 == 0) all.Add(tc);
                        img[li * 2048 + px] = (byte)Math.Clamp((int)Math.Round((50 - tc) / 140 * 255), 0, 255);
                    }
                }
                if (okLines < 20) continue; calibrated = Math.Max(calibrated, okLines);
                all.Sort(); stats.Add($"{name}: {okLines} righe calibrate, temperatura di brillanza 5%/50%/95% = {all[all.Count / 20]:0.0} / {all[all.Count / 2]:0.0} / {all[all.Count * 19 / 20]:0.0} C");
                var png = Path.Combine(outDir, $"avhrr_{name}_bt.png"); PngWriter.Save(png, img, 2048, n, 1); images.Add(png);
            }
            File.WriteAllLines(Path.Combine(outDir, "avhrr_calibrazione.txt"), stats); foreach (var s in stats) log?.Invoke("Calibrazione AVHRR: " + s);
            return new Result(images, tbb.Average() - 273.15, calibrated);
        }
    }
}
