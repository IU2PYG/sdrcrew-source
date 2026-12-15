using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Brightness temperatures of the MHS (five channels, 89, 157, 183.31 ±1, ±3 and 190.31 GHz) of NOAA-19 from the 1286-byte science packets of HRPT.
    /// Packet bytes (0-based, found on a real pass and consistent with the earth views already read by <see cref="NoaaMhs"/>): each view is 12 bytes from 49 + 12 v,
    /// one extra word and the five channels; 90 earth views, then 4 cold space views (v 90..93) and 4 views of the on-board warm target (v 94..97). From byte 1225 five PRT words
    /// of the active electronics side, from 1235 the three counts of the resistance reference channels (PRT calibration). The counts rise with the scene temperature
    /// (cold about 11 000, warm about 47 000 on channel 2).
    /// Method: count of a PRT to resistance by the parabola through the three reference resistances of table D.6-19 (PIE-A), resistance to kelvin by the cubic of table D.6-18,
    /// warm target temperature = mean of the five PRTs, space = 2.73 K, scene radiance = straight line between the Planck radiances of the two references against the mean counts,
    /// wavenumbers of table D.6-24 (the band correction of that table is 0/1 except 183.31 GHz, where it changes a tenth of a kelvin at most and is left out).
    /// NOT applied: the non-linearity of table D.6-23 (which depends on the local oscillator and the instrument temperature, read from housekeeping not decoded here), the antenna pattern correction.
    /// The PIE-A set is assumed (PIE-B differs only by tenths of an ohm in the references and the cubic coefficients are not all legible in the table). Verified by plausibility only.
    /// </summary>
    public static class MhsCalibration
    {
        public const int PacketBytes = 1286, Views = 90, Channels = 5;
        private const int ColdAt = 49 + 12 * 90, WarmAt = 49 + 12 * 94, PrtAt = 1225, RefAt = 1235;
        private static readonly double[] Wavenumber = { 2.968720, 5.236956, 6.114597, 6.114597, 6.348092 };
        /// <summary>Thermometer coefficients and reference resistances of one instrument (PIE-A set).</summary>
        public sealed record Coefs(double[][] Prt, double[] RefOhm);
        private static readonly double[] RefOhm = { 117.988, 95.289, 80.602 };
        /// <summary>MetOp-B MHS, table D.7-18/19 (PIE-A). The table is damaged in places (A5 fk3 -3.8e-05, third reference 85.594 against 80.594 expected as for the other sets); the thermometers that disagree
        /// with the others are discarded by <see cref="WarmKelvin(byte[], Coefs?)"/>.</summary>
        public static readonly Coefs MetopB = new(new[]
        {
            new[] { 25.22634, 2.416384, 4.649441E-04, 1.63655E-06 }, new[] { 30.20554, 2.271096, 1.856288E-04, -2.779819E-07 }, new[] { 29.08906, 2.304027, 1.546938E-03, -1.813721E-07 },
            new[] { 27.69009, 2.343849, 1.173131E-03, -6.559966E-07 }, new[] { 31.28914, 2.239868, 2.168793E-03, -3.815892E-07 },
        }, new[] { 117.970, 95.279, 80.594 });
        private static readonly double[][] PrtA =
        {
            new[] { 26.47922, 2.381473, 7.897082E-04, 6.277443E-07 },
            new[] { 25.72883, 2.401215, 6.160758E-04, 1.114126E-06 },
            new[] { 26.75906, 2.375112, 8.306877E-04, 5.707352E-07 },
            new[] { 25.80272, 2.401580, 5.882624E-04, 1.307091E-06 },
            new[] { 26.78935, 2.370714, 9.064551E-04, 2.251251E-07 },      // the table prints E-05, which would give 312 K against 286.7 K for the other four: a misprint
        };

        public static readonly Coefs Noaa19 = new(PrtA, RefOhm);
        /// <summary>NOAA-18 MHS, table D.4-18/19 (PIE-A).</summary>
        public static readonly Coefs Noaa18 = new(new[]
        {
            new[] { 26.94696, 2.368751, 9.006419E-04, 3.214243E-07 }, new[] { 26.24873, 2.388640, 7.144522E-04, 8.929389E-07 }, new[] { 26.06646, 2.390943, 7.194693E-04, 7.950231E-07 },
            new[] { 28.62364, 2.319711, 1.376538E-03, -1.211872E-06 }, new[] { 27.82947, 2.340279, 1.202259E-03, -7.307023E-07 },
        }, new[] { 117.987, 95.287, 80.596 });


        private static int W(byte[] b, int at) => (b[at] << 8) | b[at + 1];

        /// <summary>Resistance (ohm) of a PRT word, from the three reference channel words (Lagrange parabola).</summary>
        public static double Ohms(double count, double c1, double c2, double c3, double[]? refOhm = null)
        {
            refOhm ??= RefOhm;
            double[] x = { c1, c2, c3 };
            if (x[0] == x[1] || x[1] == x[2] || x[0] == x[2]) return double.NaN;
            var r = 0.0;
            for (var i = 0; i < 3; i++) { var l = refOhm[i]; for (var j = 0; j < 3; j++) if (j != i) l *= (count - x[j]) / (x[i] - x[j]); r += l; }
            return r;
        }

        /// <summary>Warm target temperature (K) of a packet: the plausible thermometers, those within 1.5 K of their median averaged; NaN if none.</summary>
        public static double WarmKelvin(byte[] p, Coefs? coefs = null)
        {
            coefs ??= Noaa19;
            if (p.Length < PacketBytes) return double.NaN;
            double c1 = W(p, RefAt), c2 = W(p, RefAt + 2), c3 = W(p, RefAt + 4);
            var temps = new List<double>();
            for (var k = 0; k < coefs.Prt.Length; k++)
            {
                var r = Ohms(W(p, PrtAt + 2 * k), c1, c2, c3, coefs.RefOhm); if (double.IsNaN(r)) continue;
                var f = coefs.Prt[k]; var t = f[0] + r * (f[1] + r * (f[2] + r * f[3]));
                if (t > 200 && t < 340) temps.Add(t);
            }
            if (temps.Count == 0) return double.NaN;
            temps.Sort(); var med = temps[temps.Count / 2]; var good = temps.Where(t => Math.Abs(t - med) < 1.5).ToList();
            return good.Average();
        }

        /// <summary>[channel 0..4][view 0..89] brightness temperature of a packet, view 0 first of the scan; null if the calibration counts are unusable.</summary>
        public static double[][]? Calibrate(byte[] p, Coefs? coefs = null)
        {
            var tw = WarmKelvin(p, coefs); if (double.IsNaN(tw)) return null;
            var res = new double[Channels][];
            for (var c = 0; c < Channels; c++)
            {
                var nu = Wavenumber[c]; double cc = 0, cw = 0;
                for (var k = 0; k < 4; k++) { cc += W(p, ColdAt + 12 * k + 2 * (c + 1)); cw += W(p, WarmAt + 12 * k + 2 * (c + 1)); }
                cc /= 4; cw /= 4; if (Math.Abs(cw - cc) < 100) return null;
                double rw = AmsuCalibration.Planck(tw, nu), rc = AmsuCalibration.Planck(AmsuCalibration.CosmicK, nu);
                res[c] = new double[Views];
                for (var v = 0; v < Views; v++)
                    res[c][v] = AmsuCalibration.BrightnessTemperature(rc + (rw - rc) * (W(p, 49 + 12 * v + 2 * (c + 1)) - cc) / (cw - cc), nu);
            }
            return res;
        }

        /// <summary>Pictures mhs_tb_ch1..5.png (100..320 K, 50..350 K accepted) and a log line per channel.</summary>
        public static IReadOnlyList<string> Save(IReadOnlyList<(DateTime Utc, byte[] Packet)> packets, string outDir, Action<string>? log = null, Coefs? coefs = null, string name = "MHS")
        {
            var files = new List<string>(); var rows = new List<double[][]>();
            foreach (var (_, p) in packets) if (Calibrate(p, coefs) is { } bt) rows.Add(bt);
            if (rows.Count < 8) return files;
            for (var c = 0; c < Channels; c++)
            {
                var img = new byte[rows.Count * Views]; var good = new List<double>();
                for (var r = 0; r < rows.Count; r++)
                    for (var v = 0; v < Views; v++)
                    {
                        var t = rows[r][c][Views - 1 - v];
                        if (double.IsNaN(t) || t < 50 || t > 350) continue;
                        good.Add(t); img[r * Views + v] = (byte)Math.Clamp((int)Math.Round((t - 100) * 255 / 220), 1, 255);
                    }
                if (good.Count < Views * 4) continue;
                var path = System.IO.Path.Combine(outDir, $"{name.ToLowerInvariant()}_tb_ch{c + 1}.png"); System.IO.Directory.CreateDirectory(outDir); PngWriter.Save(path, img, Views, rows.Count, 1); files.Add(path);
                good.Sort(); log?.Invoke($"{name} canale {c + 1}: temperatura di brillanza {good[good.Count / 100]:0} K (1%), {good[good.Count / 2]:0} K (mediana), {good[good.Count * 99 / 100]:0} K (99%), senza correzione di non linearita'");
            }
            return files;
        }
    }
}
