using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Brightness temperatures of the MODIS thermal bands (20-25 and 27-36) from the readings carried by the frames themselves: every scan looks at an on-board blackbody
    /// and at deep space, and the engineering packets give the temperatures of the blackbody, scan mirror, cavity and instrument. The formulas, the engineering
    /// coefficients and the pre-launch detector tables of Terra and Aqua are those of SatDump (GPL-3.0, credited), which follows the NASA level 1B algorithm; no
    /// later in-orbit updates of the tables are applied, so the result is good for looking at temperatures, not for measurements. Reflective bands are left in counts.
    /// Call with the pictures as read from the packets (before the bow-tie correction): each line belongs to one detector.
    /// </summary>
    public static class ModisCalibration
    {
        /// <summary>The readings of one scan: blackbody and space views (10 detectors x 83 words for every frame of the view) and the raw engineering values.</summary>
        public sealed class Scan
        {
            public int Mirror = -1;
            public readonly Dictionary<int, int[]> Blackbody = new(), Space = new();
            public int[]? BbTemp;            // 12 thermistors
            public int[]? MirrorTemp;        // 2
            public int[]? InstrumentTemp;    // 2
            public int[]? CavityTemp;        // 2
        }

        /// <summary>The emissive bands in the order of the tables, as indices into the pictures of <see cref="EosModis"/>.</summary>
        public static readonly int[] Bands = { 21, 22, 23, 24, 25, 26, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37 };

        private static readonly double[] Microns = { 3.75, 3.959, 3.959, 4.050, 4.515, 4.515, 6.715, 7.325, 8.550, 9.730, 11.030, 12.020, 13.335, 13.635, 13.935, 14.235 };

        private sealed record Engineering(double Rp, double V0, double I, double[] Mirror, double[] Cavity, double[] Instrument, double[][] Blackbody);

        private sealed record Tables(int Points, float[] EpsBb, float[] EpsCav, float[] Beta, float[] Delta, float[] Response, float[] Wavelength, float[] A0, float[] A2, float[] Rvs, int BbFrame, int SvFrame, int[] Counts);

        private static Tables Load(bool aqua)
        {
            var name = $"SDRCrew.Web.Services.Satellite.Data.modis_emissive_{(aqua ? "aqua" : "terra")}.bin.gz";
            using var res = typeof(ModisCalibration).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException("missing " + name);
            using var r = new BinaryReader(new GZipStream(res, CompressionMode.Decompress));
            float[] F(int n) { var a = new float[n]; for (var i = 0; i < n; i++) a[i] = r.ReadSingle(); return a; }
            var points = r.ReadInt32();
            float[] bb = F(160), cav = F(160), beta = F(160), delta = F(160), rsr = F(160 * points), wl = F(160 * points), a0 = F(960), a2 = F(960), rvs = F(960);
            int bbFrame = r.ReadInt16(), svFrame = r.ReadInt16();
            var counts = new int[160]; for (var i = 0; i < 160; i++) counts[i] = r.ReadInt16();
            return new Tables(points, bb, cav, beta, delta, rsr, wl, a0, a2, rvs, bbFrame, svFrame, counts);
        }

        private static double Planck(double micron, double t) => 1.19106e8 / Math.Pow(micron, 5) / (Math.Exp(1.43879e4 / (micron * t)) - 1);

        /// <summary>Radiance of a body at temperature <paramref name="t"/> seen through the spectral response of one detector.</summary>
        private static double BandRadiance(Tables tab, int detector, double t)
        {
            var n = Math.Min(tab.Counts[detector], tab.Points); var o = detector * tab.Points;
            if (n < 2 || t <= 0) return 0;
            double sum = 0, weight = 0;
            for (var i = 0; i < n; i++)
            {
                var width = i == 0 ? 0.5 * (tab.Wavelength[o + 1] - tab.Wavelength[o]) : i == n - 1 ? 0.5 * (tab.Wavelength[o + i] - tab.Wavelength[o + i - 1])
                    : 0.5 * (tab.Wavelength[o + i + 1] - tab.Wavelength[o + i - 1]);
                sum += tab.Response[o + i] * Planck(tab.Wavelength[o + i], t) * width;
                weight += tab.Response[o + i] * width;
            }
            return weight > 0 ? sum / weight : 0;
        }

        private static double Poly(double[] c, int dn) => c[0] + dn * (c[1] + dn * (c[2] + dn * (c[3] + dn * (c[4] + dn * c[5]))));

        /// <summary>A raw engineering value of a scan, replaced by the usual one of the pass when it is missing or far from it (-1 when there is none).</summary>
        private static int[] Usual(IReadOnlyList<Scan> scans, Func<Scan, int[]?> pick, int item)
        {
            var values = new int[scans.Count];
            var good = scans.Select(pick).Where(v => v != null && v[item] > 0).Select(v => v![item]).ToList();
            var usual = good.Count == 0 ? -1 : good.GroupBy(v => v).OrderByDescending(g => g.Count()).First().Key;
            for (var i = 0; i < scans.Count; i++)
            {
                var v = pick(scans[i])?[item] ?? 0;
                values[i] = v <= 0 || (usual > 0 && Math.Abs(v - usual) > 200) ? usual : v;
            }
            return values;
        }

        private static double[] Mean(IReadOnlyList<int[][]> columns, int scans, int limit, Func<int, int, double> convert)
        {
            var res = new double[scans];
            for (var s = 0; s < scans; s++)
            {
                double sum = 0; var n = 0;
                for (var k = 0; k < columns.Count; k++) { var dn = columns[k][0][s]; if (dn > 0 && dn < limit) { var v = convert(k, dn); if (double.IsFinite(v)) { sum += v; n++; } } }
                res[s] = n == 0 ? -1 : sum / n;
            }
            return res;
        }

        private static int ViewMean(Dictionary<int, int[]> view, int word)
        {
            long sum = 0; var n = 0;
            foreach (var frame in view.Values) if (frame[word] != 0) { sum += frame[word]; n++; }
            return n == 0 ? 0 : (int)(sum / n);
        }

        /// <summary>Brightness temperature in kelvin of one emissive band (0..15 in <see cref="Bands"/>), [line][column]; 0 where it cannot be computed.</summary>
        public static List<float[]> Temperature(bool aqua, IReadOnlyList<ushort[]> counts, IReadOnlyList<Scan> scans, int band)
        {
            var tab = Load(aqua);
            var e = aqua ? Aqua : Terra;
            var n = scans.Count;
            int[][] Column(Func<Scan, int[]?> pick, int item) => new[] { Usual(scans, pick, item) };
            var tbb = Mean(Enumerable.Range(0, 12).Select(k => Column(s => s.BbTemp, k)).ToList(), n, 4095, (k, dn) =>
            {
                var rc = (5.0 * dn / 4096.0 - (e.V0 + 2.5)) / e.I;
                var ln = Math.Log(rc * e.Rp / (e.Rp - rc));
                var a = e.Blackbody[k];
                return 1.0 / (a[0] + ln * (a[1] + ln * (a[2] + ln * a[3])));
            });
            var tmir = Mean(Enumerable.Range(0, 2).Select(k => Column(s => s.MirrorTemp, k)).ToList(), n, 4095, (_, dn) => 273.15 + Poly(e.Mirror, dn));
            var tcav = Mean(Enumerable.Range(0, 2).Select(k => Column(s => s.CavityTemp, k)).ToList(), n, 511, (_, dn) => 273.15 + Poly(e.Cavity, dn));
            var tins = Mean(Enumerable.Range(0, 2).Select(k => Column(s => s.InstrumentTemp, k)).ToList(), n, 4095, (_, dn) => 273.15 + Poly(e.Instrument, dn));

            var channel = band >= 6 ? band + 1 : band;           // the word of the band in a calibration frame skips band 26
            var lambda = Microns[band];
            var result = new List<float[]>(counts.Count);
            for (var y = 0; y < counts.Count; y++) result.Add(new float[EosModis.Width]);
            for (var s = 0; s < n && s * 10 + 10 <= counts.Count; s++)
            {
                if (scans[s].Mirror < 0 || tbb[s] < 0 || tmir[s] < 0 || tcav[s] < 0 || tins[s] < 0) continue;
                var ms = scans[s].Mirror;
                for (var line = 0; line < 10; line++)
                {
                    var det = 9 - line; var d = band * 10 + det; var word = det * 83 + 66 + channel;
                    int sv = ViewMean(scans[s].Space, word), bb = ViewMean(scans[s].Blackbody, word);
                    if (sv <= 0 || sv >= 4095 || bb <= sv) continue;
                    var ti = tins[s];
                    var a0 = tab.A0[ms * 160 + d] + ti * (tab.A0[320 + ms * 160 + d] + ti * tab.A0[640 + ms * 160 + d]);
                    var a2 = tab.A2[ms * 160 + d] + ti * (tab.A2[320 + ms * 160 + d] + ti * tab.A2[640 + ms * 160 + d]);
                    var o = (d * 2 + ms) * 3;
                    double Rvs(int f) => tab.Rvs[o] + f * tab.Rvs[o + 1] + (double)f * f * tab.Rvs[o + 2];
                    double rvsBb = Rvs(tab.BbFrame), rvsSv = Rvs(tab.SvFrame);
                    var lsm = BandRadiance(tab, d, tmir[s]);
                    var lbb = BandRadiance(tab, d, tbb[s] + tab.Beta[d] * (tcav[s] - tbb[s]) + tab.Delta[d]);
                    var lcav = BandRadiance(tab, d, tcav[s]);
                    var dl = rvsBb * tab.EpsBb[d] * lbb + (rvsSv - rvsBb) * lsm + (1.0 - tab.EpsBb[d]) * tab.EpsCav[d] * rvsBb * lcav;
                    double dnBb = bb - sv;
                    var b1 = (dl - a0 - a2 * dnBb * dnBb) / dnBb;
                    var row = counts[s * 10 + line]; var res = result[s * 10 + line];
                    for (var x = 0; x < EosModis.Width; x++)
                    {
                        if (row[x] == 0 || row[x] >= 4095) continue;
                        double dn = row[x] - sv, rvsEv = Rvs(x);
                        var radiance = (a0 + b1 * dn + a2 * dn * dn - (rvsSv - rvsEv) * lsm) / rvsEv;
                        if (radiance <= 0) continue;
                        var t = 1.4387752e4 / (lambda * Math.Log(1.191042e8 / (Math.Pow(lambda, 5) * radiance) + 1));
                        if (t > 100 && t < 500) res[x] = (float)t;
                    }
                }
            }
            return result;
        }

        private static readonly Engineering Terra = new(2e7, -3.216341, 0.000332142,
            new[] { 86.953, -0.070286, 4.1191e-05, -1.6989e-08, 3.6372e-12, -3.2037e-16 },
            new[] { 86.954, -0.56241, 0.0026375, -8.703e-06, 1.4904e-08, -1.0501e-11 },
            new[] { 86.953, -0.070286, 4.1191e-05, -1.6989e-08, 3.6372e-12, -3.2037e-16 },
            new[]
            {
                new[] { 0.0009298819, 0.0003028024, -4.973001e-06, 3.284554e-07 }, new[] { 0.0009521969, 0.0002972846, -4.348669e-06, 3.039369e-07 },
                new[] { 0.0009614388, 0.0002905839, -3.482982e-06, 2.769668e-07 }, new[] { 0.000953326, 0.0002949576, -4.035258e-06, 2.947707e-07 },
                new[] { 0.0009946773, 0.000281439, -2.494828e-06, 2.345659e-07 }, new[] { 0.0009808668, 0.0002872997, -3.192201e-06, 2.59209e-07 },
                new[] { 0.0009699586, 0.0002888108, -3.35049e-06, 2.674701e-07 }, new[] { 0.0009550755, 0.0002944409, -3.996653e-06, 2.917877e-07 },
                new[] { 0.0009491089, 0.0002977076, -4.445135e-06, 3.096761e-07 }, new[] { 0.001011649, 0.0002766499, -1.983597e-06, 2.138617e-07 },
                new[] { 0.001028646, 0.0002700306, -1.171597e-06, 1.830096e-07 }, new[] { 0.001001408, 0.0002788388, -2.21099e-06, 2.223562e-07 },
            });

        private static readonly Engineering Aqua = new(2e7, -3.225313, 0.000333193,
            new[] { 86.33, -0.069256, 4.0275e-05, -1.655e-08, 3.5331e-12, -3.1087e-16 },
            new[] { 86.334, -0.5542, 0.0025791, -8.4794e-06, 1.4482e-08, -1.0193e-11 },
            new[] { 86.33, -0.069256, 4.0275e-05, -1.655e-08, 3.5331e-12, -3.1087e-16 },
            new[]
            {
                new[] { 0.001056236, 0.000259902, -5.425454e-08, 1.415182e-07 }, new[] { 0.001044243, 0.0002644832, -5.928912e-07, 1.628909e-07 },
                new[] { 0.001047991, 0.0002626818, -3.507229e-07, 1.533612e-07 }, new[] { 0.001023606, 0.000271005, -1.348365e-06, 1.935789e-07 },
                new[] { 0.0009557013, 0.0002970908, -4.471715e-06, 3.07399e-07 }, new[] { 0.0009921567, 0.0002816634, -2.570464e-06, 2.3761e-07 },
                new[] { 0.0009778825, 0.0002874839, -3.200168e-06, 2.605131e-07 }, new[] { 0.0009724649, 0.0002883692, -3.300496e-06, 2.659593e-07 },
                new[] { 0.001061567, 0.000257938, 1.435982e-07, 1.358619e-07 }, new[] { 0.001048034, 0.00026281, -3.993544e-07, 1.53962e-07 },
                new[] { 0.001103644, 0.0002444421, 1.686106e-06, 7.536176e-08 }, new[] { 0.001083254, 0.0002507835, 9.546836e-07, 1.03851e-07 },
            });
    }
}
