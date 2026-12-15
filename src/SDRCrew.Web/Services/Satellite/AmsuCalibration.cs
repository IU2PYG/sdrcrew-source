using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Brightness temperatures of the AMSU-A2 (channels 1 and 2, 23.8 and 31.4 GHz) of NOAA-19, from the counts of the AIP frames of HRPT.
    /// Method of the NOAA KLM User's Guide section 7.3: the warm blackbody temperature is the mean of the PRT readings converted with the cubic polynomial of
    /// Appendix D (table D.6-16), the cold reference is the cosmic background (2.73 K), the scene radiance is the straight line through the two Planck radiances
    /// against the mean warm and cold counts, and the result is turned back into a temperature with the inverse Planck function at the channel wavenumber (table D.6-17).
    /// Positions of the counts in the 312-byte block from KLM section 4.1.4.2 (table 4.1.4.2-1): 30 scene positions of 8 bytes from byte 12 (reflector 4 bytes, channel 1 and 2
    /// as MSP/LSP), cold views at 252..259, temperature sensors from 260 (2 bytes each), warm views at 304..311. A word is 15 bits of data and a zero.
    /// NOT applied because the values come from the satellite's own header records, which HRPT does not carry: the warm load correction, the cold space correction (taken as 0 K),
    /// the non-linearity term, the antenna pattern correction. Verified only by plausibility (see the unit test and ROADMAP_PROGRESS.md).
    /// </summary>
    public static class AmsuCalibration
    {
        private const double C1 = 1.1910427e-5, C2 = 1.4387752;          // mW/(m2 sr cm-4) and cm K
        public const double CosmicK = 2.73;

        public static double Planck(double kelvin, double nu) => C1 * nu * nu * nu / (Math.Exp(C2 * nu / kelvin) - 1);
        public static double BrightnessTemperature(double radiance, double nu) => radiance <= 0 ? double.NaN : C2 * nu / Math.Log(1 + C1 * nu * nu * nu / radiance);

        /// <summary>The NOAA-19 AMSU-A2 warm load PRTs: sensors 13..19 (centre and six around it), coefficients fk0..fk3 of table D.6-16.</summary>
        private static readonly double[][] A2WarmN19 =
        {
            new[] { 254.4454, 1.646443E-03, 5.907230E-09, 3.059857E-14 },
            new[] { 254.3621, 1.658168E-03, 5.933477E-09, 2.513103E-14 },
            new[] { 254.8100, 1.652669E-03, 5.849476E-09, 3.025275E-14 },
            new[] { 254.1330, 1.648472E-03, 5.857347E-09, 3.302980E-14 },
            new[] { 254.9246, 1.648978E-03, 5.884300E-09, 3.126444E-14 },
            new[] { 254.7082, 1.641230E-03, 5.955578E-09, 3.155298E-14 },
            new[] { 254.6145, 1.648466E-03, 5.895623E-09, 3.138678E-14 },
        };
        /// <summary>Wavenumbers (cm-1) of A2 channel 1 and 2, table D.6-17.</summary>
        private static readonly double[] A2WavenumberN19 = { 0.7938560, 1.047380 };


        /// <summary>The satellite-specific numbers of the AMSU-A calibration: warm load thermometers of A2 (PRT 13..19) and of A1-1 (36..40) and A1-2 (41..45), channel wavenumbers.</summary>
        public sealed record Set(double[][] A2Warm, double[] A2Nu, double[]?[] A11Warm, double[]?[] A12Warm, double[] A1Nu);
        private static Set? noaa19; public static Set Noaa19 => noaa19 ??= new(A2WarmN19, A2WavenumberN19, A11WarmN19, A12WarmN19, A1WavenumberN19);      // a property: the tables are declared further down
        /// <summary>NOAA-18 (A1 S/N 109, A2 S/N 105), tables D.4-15, D.4-16 and D.4-17. The A1 table is garbled by a page break: PRT 41 has no coefficients in the text (null, skipped).</summary>
        public static readonly Set Noaa18 = new(
            new[]
            {
                new[] { 254.7616, 1.653192E-03, 5.988277E-09, 3.101395E-14 }, new[] { 254.5737, 1.652519E-03, 5.994369E-09, 3.214458E-14 }, new[] { 254.6311, 1.658779E-03, 6.059266E-09, 3.010172E-14 },
                new[] { 254.8459, 1.655427E-03, 6.099508E-09, 3.020449E-14 }, new[] { 254.8488, 1.652000E-03, 6.055910E-09, 3.032410E-14 }, new[] { 254.7966, 1.647523E-03, 6.068692E-09, 2.974657E-14 },
                new[] { 253.904, 1.657694E-03, 5.929873E-09, 3.021740E-14 },
            },
            new[] { 0.793910, 1.047375 },
            new double[]?[]
            {
                new[] { 254.9357, 1.632574E-03, 5.837758E-09, 2.895840E-14 }, new[] { 254.6461, 1.628482E-03, 5.867548E-09, 2.882307E-14 }, new[] { 254.7101, 1.628115E-03, 5.919407E-09, 2.831376E-14 },
                new[] { 254.6003, 1.605916E-03, 8.652163E-09, -4.137281E-14 }, new[] { 255.4882, 1.617997E-03, 4.542892E-09, 6.722034E-14 },
            },
            new double[]?[]
            {
                null, new[] { 254.5689, 1.632253E-03, 5.841521E-09, 2.896778E-14 }, new[] { 254.4614, 1.630541E-03, 5.753884E-09, 2.950770E-14 },
                new[] { 254.7519, 1.634664E-03, 5.835678E-09, 2.836517E-14 }, new[] { 254.8793, 1.635115E-03, 5.835015E-09, 2.919876E-14 },
            },
            new[] { 1.677819, 1.761221, 1.787769, 1.814591, 1.832612, 1.851289, 1.911, 1.911, 1.911, 1.911, 1.911, 1.911, 2.969044 });

        public const int BlockBytes = 312, Views = 30;

        private static int Word(byte[] b, int at) => ((b[at] << 8) | b[at + 1]) >> 1;      // 15 bits of data

        /// <summary>Mean of the temperatures within 1.5 K of their median (a damaged word gives a stray value); NaN if the list is empty.</summary>
        public static double RobustMean(List<double> t)
        {
            if (t.Count == 0) return double.NaN;
            var s = t.OrderBy(x => x).ToList(); var med = s[s.Count / 2];
            return s.Where(x => Math.Abs(x - med) < 1.5).Average();
        }

        public static double PrtKelvin(double[] f, double count) => f[0] + count * (f[1] + count * (f[2] + count * f[3]));

        /// <summary>Warm blackbody temperature of a block (mean of the PRTs that read a plausible value, K); NaN if none does.</summary>
        public static double WarmKelvin(byte[] block, Set? set = null)
        {
            var warm = (set ?? Noaa19).A2Warm; var list = new List<double>();
            for (var k = 0; k < warm.Length; k++)
            {
                var t = PrtKelvin(warm[k], Word(block, 260 + 2 * (12 + k)));
                if (t > 200 && t < 340) list.Add(t);
            }
            return RobustMean(list);
        }

        /// <summary>
        /// The brightness temperature of every view of one 312-byte block of NOAA-19 AMSU-A2: [channel 0..1][view 0..29], view 0 being the first of the scan
        /// (reverse it for the order of <see cref="NoaaAmsuA"/>). Null if the warm and cold counts are unusable.
        /// </summary>
        public static double[][]? CalibrateNoaa19A2(byte[] block, Set? set = null)
        {
            if (block.Length < BlockBytes) return null;
            var tw = WarmKelvin(block, set); if (double.IsNaN(tw)) return null;
            var res = new double[2][];
            for (var ch = 0; ch < 2; ch++)
            {
                var nu = (set ?? Noaa19).A2Nu[ch];
                double cw = (Word(block, 304 + 2 * ch) + Word(block, 308 + 2 * ch)) / 2.0, cc = (Word(block, 252 + 2 * ch) + Word(block, 256 + 2 * ch)) / 2.0;
                if (Math.Abs(Word(block, 304 + 2 * ch) - Word(block, 308 + 2 * ch)) > 300 || Math.Abs(Word(block, 252 + 2 * ch) - Word(block, 256 + 2 * ch)) > 300) return null;
                if (Math.Abs(cw - cc) < 100) return null;
                double rw = Planck(tw, nu), rc = Planck(CosmicK, nu);
                res[ch] = new double[Views];
                for (var v = 0; v < Views; v++)
                {
                    var cs = Word(block, 12 + 8 * v + 4 * 0 + 2 * ch);
                    res[ch][v] = BrightnessTemperature(rc + (rw - rc) * (cs - cc) / (cw - cc), nu);
                }
            }
            return res;
        }

        /// <summary>
        /// Pictures of the calibrated brightness temperature of channels 1 and 2 (amsu_a2_tb_ch1.png, _ch2.png: 100 K black to 320 K white, values outside 50..350 K left black as damaged),
        /// in the column order of the count pictures (last view first), and a log line with the percentiles.
        /// </summary>
        public static IReadOnlyList<string> SaveNoaa19A2(ushort[] words, string outDir, Action<string>? log = null, Set? set = null)
        {
            var files = new List<string>(); var blocks = A2Blocks(NoaaHirs.InstrumentFramesTimed(words, 3)); if (blocks.Count < 8) return files;
            var rows = new List<double[][]>(); foreach (var (b, _) in blocks) if (CalibrateNoaa19A2(b, set) is { } bt) rows.Add(bt);
            if (rows.Count < 8) return files;
            for (var ch = 0; ch < 2; ch++)
            {
                var img = new byte[rows.Count * Views]; var good = new List<double>();
                for (var r = 0; r < rows.Count; r++)
                    for (var v = 0; v < Views; v++)
                    {
                        var t = rows[r][ch][Views - 1 - v];
                        if (double.IsNaN(t) || t < 50 || t > 350) continue;
                        good.Add(t); img[r * Views + v] = (byte)Math.Clamp((int)Math.Round((t - 100) * 255 / 220), 1, 255);
                    }
                var path = System.IO.Path.Combine(outDir, $"amsu_a2_tb_ch{ch + 1}.png"); System.IO.Directory.CreateDirectory(outDir); PngWriter.Save(path, img, Views, rows.Count, 1); files.Add(path);
                good.Sort(); if (good.Count > 0) log?.Invoke($"AMSU-A canale {ch + 1}: temperatura di brillanza {good[good.Count / 100]:0} K (1%), {good[good.Count / 2]:0} K (mediana), {good[good.Count * 99 / 100]:0} K (99%), non tarata con i dati dell'intestazione del satellite");
            }
            return files;
        }

        // ---- AMSU-A1 (channels 3..15), KLM table 4.1.4.1-1 (positions below are 0-based) and NOAA-19 tables D.6-15 and D.6-17 ----
        public const int A1BlockBytes = 1240, A1Channels = 13;
        private const int A1Scene = 16, A1Stride = 34, A1Cold1 = 1036, A1Cold2 = 1062, A1Prt = 1088, A1Warm1 = 1188, A1Warm2 = 1214;

        /// <summary>Warm load PRTs 36..40 (A1-1 unit: channels 6, 7 and 9..15) of table D.6-15.</summary>
        private static readonly double[][] A11WarmN19 =
        {
            new[] { 254.8741, 1.637893E-03, 5.902597E-09, 2.947544E-14 },
            new[] { 254.4845, 1.634828E-03, 5.860831E-09, 2.909161E-14 },
            new[] { 254.5352, 1.627381E-03, 5.878626E-09, 3.107089E-14 },
            new[] { 254.1389, 1.638958E-03, 5.777645E-09, 2.745335E-14 },
            new[] { 254.6330, 1.636434E-03, 5.860082E-09, 2.914760E-14 },
        };
        /// <summary>Warm load PRTs 41..45 (A1-2 unit: channels 3, 4, 5 and 8) of table D.6-15.</summary>
        private static readonly double[][] A12WarmN19 =
        {
            new[] { 254.6251, 1.637361E-03, 5.846084E-09, 3.029967E-14 },
            new[] { 254.6393, 1.637848E-03, 5.829585E-09, 2.888881E-14 },
            new[] { 254.1602, 1.630533E-03, 5.839149E-09, 3.010925E-14 },
            new[] { 255.0383, 1.634408E-03, 5.912973E-09, 2.908720E-14 },
            new[] { 254.3306, 1.632722E-03, 5.889366E-09, 2.895453E-14 },
        };
        /// <summary>Wavenumbers (cm-1) of channels 3..15, table D.6-17 (channels 9..14 share the 57.29 GHz centre).</summary>
        private static readonly double[] A1WavenumberN19 = { 1.677800, 1.761245, 1.787790, 1.814596, 1.832595, 1.851254, 1.911, 1.911, 1.911, 1.911, 1.911, 1.911, 2.969723 };

        /// <summary>The unit that carries channel <paramref name="channel"/> (3..15): A1-2 has 3, 4, 5 and 8, A1-1 the others (table D.6-17; the MetOp tables D.5-17 and D.7-17 print it unmistakably).</summary>
        private static bool IsA12(int channel) => channel is 3 or 4 or 5 or 8;

        /// <summary>Warm load temperature (K) seen by the A1-1 (<paramref name="a12"/> false) or A1-2 unit in a 1240-byte block; NaN if no PRT is plausible.</summary>
        public static double WarmKelvinA1(byte[] block, bool a12, Set? set = null)
        {
            set ??= Noaa19; var prts = a12 ? set.A12Warm : set.A11Warm; var first = a12 ? 40 : 35;      // PRT numbers 41 and 36, zero-based
            var list = new List<double>();
            for (var k = 0; k < prts.Length; k++)
            {
                if (prts[k] == null) continue;
                var t = PrtKelvin(prts[k]!, Word(block, A1Prt + 2 * (first + k)));
                if (t > 200 && t < 340) list.Add(t);
            }
            return RobustMean(list);
        }

        /// <summary>Brightness temperature of every view of one 1240-byte NOAA-19 AMSU-A1 block: [channel 0..12 for channels 3..15][view 0..29]; null if the block is unusable.</summary>
        public static double[][]? CalibrateNoaa19A1(byte[] block, Set? set = null)
        {
            set ??= Noaa19;
            if (block.Length < A1BlockBytes) return null;
            double tw1 = WarmKelvinA1(block, false, set), tw2 = WarmKelvinA1(block, true, set); if (double.IsNaN(tw1) || double.IsNaN(tw2)) return null;
            var res = new double[A1Channels][]; var any = false;
            for (var c = 0; c < A1Channels; c++)
            {
                var nu = set.A1Nu[c]; var tw = IsA12(c + 3) ? tw2 : tw1;
                double cw = (Word(block, A1Warm1 + 2 * c) + Word(block, A1Warm2 + 2 * c)) / 2.0, cc = (Word(block, A1Cold1 + 2 * c) + Word(block, A1Cold2 + 2 * c)) / 2.0;
                if (Math.Abs(Word(block, A1Warm1 + 2 * c) - Word(block, A1Warm2 + 2 * c)) > 300 || Math.Abs(Word(block, A1Cold1 + 2 * c) - Word(block, A1Cold2 + 2 * c)) > 300) continue;      // the two looks of a calibration target differ: a damaged word
                if (Math.Abs(cw - cc) < 100) continue;
                double rw = Planck(tw, nu), rc = Planck(CosmicK, nu);
                res[c] = new double[Views]; any = true;
                for (var v = 0; v < Views; v++)
                    res[c][v] = BrightnessTemperature(rc + (rw - rc) * (Word(block, A1Scene + A1Stride * v + 2 * c) - cc) / (cw - cc), nu);
            }
            return any ? res : null;
        }

        /// <summary>Pictures amsu_a1_tb_ch3.png .. ch15.png in the same way as <see cref="SaveNoaa19A2"/> (50..350 K accepted, scale 100..320 K), and a log line per channel.</summary>
        public static IReadOnlyList<string> SaveNoaa19A1(ushort[] words, string outDir, Action<string>? log = null, Set? set = null)
        {
            var files = new List<string>(); var blocks = A1Blocks(NoaaHirs.InstrumentFramesTimed(words, 3)); if (blocks.Count < 8) return files;
            var rows = new List<double[][]>(); foreach (var (b, _) in blocks) if (CalibrateNoaa19A1(b, set) is { } bt) rows.Add(bt);
            if (rows.Count < 8) return files;
            for (var c = 0; c < A1Channels; c++)
            {
                var img = new byte[rows.Count * Views]; var good = new List<double>();
                for (var r = 0; r < rows.Count; r++)
                {
                    if (rows[r][c] == null) continue;
                    for (var v = 0; v < Views; v++)
                    {
                        var t = rows[r][c][Views - 1 - v];
                        if (double.IsNaN(t) || t < 50 || t > 350) continue;
                        good.Add(t); img[r * Views + v] = (byte)Math.Clamp((int)Math.Round((t - 100) * 255 / 220), 1, 255);
                    }
                }
                if (good.Count < Views * 4) continue;
                var path = System.IO.Path.Combine(outDir, $"amsu_a1_tb_ch{c + 3}.png"); System.IO.Directory.CreateDirectory(outDir); PngWriter.Save(path, img, Views, rows.Count, 1); files.Add(path);
                good.Sort(); log?.Invoke($"AMSU-A canale {c + 3}: temperatura di brillanza {good[good.Count / 100]:0} K (1%), {good[good.Count / 2]:0} K (mediana), {good[good.Count * 99 / 100]:0} K (99%), non tarata con i dati dell'intestazione del satellite");
            }
            return files;
        }

        /// <summary>The 312-byte blocks of AMSU-A2 of a stream of AIP frames, with the minor frame time of the middle of each.</summary>
        public static List<(byte[] Block, double Ms)> A2Blocks(IEnumerable<(byte[] Aip, int Day, long Ms)> aips) => UnitBlocks(aips, 34, 14, BlockBytes);

        /// <summary>The 1240-byte blocks of AMSU-A1 (channels 3..15), same form as <see cref="A2Blocks"/>.</summary>
        public static List<(byte[] Block, double Ms)> A1Blocks(IEnumerable<(byte[] Aip, int Day, long Ms)> aips) => UnitBlocks(aips, 8, 26, A1BlockBytes);

        private static List<(byte[] Block, double Ms)> UnitBlocks(IEnumerable<(byte[] Aip, int Day, long Ms)> aips, int from, int count, int size)
        {
            var stream = new List<byte>(); var times = new List<double>();
            foreach (var (aip, day, ms) in aips)
            {
                var n = stream.Count; NoaaAmsuA.Pairs(aip, from, count, stream);
                var t = day >= 1 && day <= 366 && ms < 86_400_000 ? (day - 1) * 86_400_000.0 + ms : double.NaN;
                for (var i = n; i < stream.Count; i++) times.Add(t);
            }
            var res = new List<(byte[], double)>();
            for (var p = 0; p + size <= stream.Count;)
            {
                if (stream[p] != 0xFF || stream[p + 1] != 0xFF || stream[p + 2] != 0xFF) { p++; continue; }
                var tm = times.Skip(p).Take(size).Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList();
                res.Add((stream.GetRange(p, size).ToArray(), tm.Count > 0 ? tm[tm.Count / 2] : double.NaN));
                p += size;
            }
            return res;
        }
    }
}
