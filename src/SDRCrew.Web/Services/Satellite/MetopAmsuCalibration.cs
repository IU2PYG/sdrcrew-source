using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Brightness temperatures of the AMSU-A of MetOp-B (spacecraft id 11) from the data words of the AMSU-A packets of AHRPT (see <see cref="MetopAmsuA.Words"/>).
    /// The words of a packet, with the filler removed, follow the order of the NOAA KLM tables 4.1.4.1-1 and 4.1.4.2-1 that <see cref="AmsuCalibration"/> uses for NOAA-19,
    /// seen on a real pass (the PRT list has the "not used" sensor 16 as 0xFFFE where the table has it):
    ///   A2 (153 words): 2 head, 30 views of 4 words (channel 1, channel 2, two more), 2 cold views of 2, 19 PRTs, 3 words, 2 warm views of 2, a check word.
    ///   A1 (617 words): 4 head, 30 views of 17 words (13 channels, 4 more), 2 cold views of 13, 45 PRTs, 5 words (reference voltage and reflector), 2 warm views of 13, a check word.
    /// Same method as NOAA-19: warm target = mean of its PRTs through the cubic of tables D.7-15 and D.7-16, space 2.73 K, straight line between the Planck radiances, wavenumbers of
    /// table D.7-17. Channels 3, 4, 5 and 8 belong to unit A1-2 (PRTs 41..45), the others of A1 to A1-1 (PRTs 36..40) as in that table. Not applied: warm load, cold space,
    /// non-linearity and antenna pattern corrections. The coefficients of the A1 warm loads are read from a table whose text lost its row labels at a page break, in row order:
    /// the five PRTs of each load agree to a fraction of a kelvin on the real pass, which is what supports that order. Verified by plausibility only.
    /// </summary>
    public static class MetopAmsuCalibration
    {
        /// <summary>Spacecraft id in the VCDU header: 11 is MetOp-B (as in <see cref="AvhrrVisible"/>; the recording of the Sat Archive labelled MetOp-B carries it).</summary>
        public const int MetopB = 11;
        private static readonly double[][] A2Warm =
        {
            new[] { 254.5488, 1.652287E-03, 5.853095E-09, 3.339400E-14 },
            new[] { 254.8630, 1.659508E-03, 6.012053E-09, 3.185466E-14 },
            new[] { 254.4708, 1.651211E-03, 5.842483E-09, 3.249341E-14 },
            new[] { 254.6503, 1.647149E-03, 6.171147E-09, 2.653088E-14 },
            new[] { 254.5548, 1.652328E-03, 5.916694E-09, 3.096232E-14 },
            new[] { 254.4847, 1.649702E-03, 6.029762E-09, 2.927145E-14 },
            new[] { 254.7206, 1.651919E-03, 6.051796E-09, 2.758804E-14 },
        };
        private static readonly double[][] A1Warm =      // PRTs 36..45
        {
            new[] { 254.8997, 1.648687E-03, 5.991585E-09, 3.065891E-14 },
            new[] { 254.7430, 1.652318E-03, 6.019787E-09, 2.985889E-14 },
            new[] { 254.6643, 1.653924E-03, 5.984108E-09, 2.977630E-14 },
            new[] { 254.8877, 1.657419E-03, 5.934120E-09, 3.170922E-14 },
            new[] { 254.1918, 1.646504E-03, 6.076072E-09, 2.822418E-14 },
            new[] { 255.6000, 1.616267E-03, 6.159216E-09, 3.710113E-14 },
            new[] { 254.7424, 1.648622E-03, 5.930811E-09, 3.039077E-14 },
            new[] { 255.5381, 1.618047E-03, 6.105881E-09, 3.642724E-14 },
            new[] { 255.4768, 1.629635E-03, 6.206130E-09, 3.855268E-14 },
            new[] { 254.4784, 1.647034E-03, 5.951871E-09, 2.956863E-14 },
        };
        private static readonly double[] A2Nu = { 0.793897, 1.047421 };
        private static readonly double[] A1Nu = { 1.677830, 1.761235, 1.787785, 1.814590, 1.832608, 1.851295, 1.911001, 1.911001, 1.911001, 1.911001, 1.911001, 1.911001, 2.968887 };
        private static bool IsA12(int channel) => channel is 3 or 4 or 5 or 8;
        private static double Count(ushort w) => w >> 1;

        /// <summary>Mean temperature (K) of PRTs <paramref name="first"/>.. of the list that starts at word <paramref name="at"/> using <paramref name="coef"/>; NaN if none is plausible.</summary>
        public static double WarmKelvin(ushort[] w, int at, double[][] coef, int from, int n)
        {
            var sum = 0.0; var k = 0;
            for (var i = 0; i < n; i++)
            {
                var t = AmsuCalibration.PrtKelvin(coef[from + i], Count(w[at + i]));
                if (t > 200 && t < 340) { sum += t; k++; }
            }
            return k == 0 ? double.NaN : sum / k;
        }

        /// <summary>[channel 0..1][view 0..29] of an A2 packet, view 0 first of the scan; null if unusable.</summary>
        public static double[][]? CalibrateA2(ushort[] w)
        {
            if (w.Length != MetopAmsuA.A2Words) return null;
            var tw = WarmKelvin(w, 126 + 12, A2Warm, 0, 7); if (double.IsNaN(tw)) return null;
            var res = new double[2][];
            for (var ch = 0; ch < 2; ch++)
            {
                double cc = (Count(w[122 + ch]) + Count(w[124 + ch])) / 2, cw = (Count(w[148 + ch]) + Count(w[150 + ch])) / 2;
                if (Math.Abs(cw - cc) < 100) return null;
                double rw = AmsuCalibration.Planck(tw, A2Nu[ch]), rc = AmsuCalibration.Planck(AmsuCalibration.CosmicK, A2Nu[ch]);
                res[ch] = new double[AmsuCalibration.Views];
                for (var v = 0; v < res[ch].Length; v++) res[ch][v] = AmsuCalibration.BrightnessTemperature(rc + (rw - rc) * (Count(w[2 + 4 * v + ch]) - cc) / (cw - cc), A2Nu[ch]);
            }
            return res;
        }

        /// <summary>[channel 0..12 for channels 3..15][view 0..29] of an A1 packet; null if unusable. A channel is null when its own calibration counts are.</summary>
        public static double[][]? CalibrateA1(ushort[] w)
        {
            if (w.Length != MetopAmsuA.A1Words) return null;
            double tw1 = WarmKelvin(w, 540 + 35, A1Warm, 0, 5), tw2 = WarmKelvin(w, 540 + 40, A1Warm, 5, 5); if (double.IsNaN(tw1) || double.IsNaN(tw2)) return null;
            var res = new double[13][]; var any = false;
            for (var c = 0; c < 13; c++)
            {
                double cc = (Count(w[514 + c]) + Count(w[527 + c])) / 2, cw = (Count(w[590 + c]) + Count(w[603 + c])) / 2;
                if (Math.Abs(cw - cc) < 100) continue;
                var tw = IsA12(c + 3) ? tw2 : tw1; var nu = A1Nu[c];
                double rw = AmsuCalibration.Planck(tw, nu), rc = AmsuCalibration.Planck(AmsuCalibration.CosmicK, nu);
                res[c] = new double[AmsuCalibration.Views]; any = true;
                for (var v = 0; v < res[c].Length; v++) res[c][v] = AmsuCalibration.BrightnessTemperature(rc + (rw - rc) * (Count(w[4 + 17 * v + c]) - cc) / (cw - cc), nu);
            }
            return any ? res : null;
        }

        /// <summary>The temperatures (K) of the individual warm load PRTs of an A1 (<paramref name="a1"/>) or A2 packet: a check that their coefficients are right (they should agree to a fraction of a kelvin).</summary>
        public static double[] WarmPrts(ushort[] w, bool a1)
        {
            if (a1) return Enumerable.Range(0, 10).Select(i => AmsuCalibration.PrtKelvin(A1Warm[i], Count(w[540 + 35 + i]))).ToArray();
            return Enumerable.Range(0, 7).Select(i => AmsuCalibration.PrtKelvin(A2Warm[i], Count(w[126 + 12 + i]))).ToArray();
        }

        /// <summary>Pictures amsu_a2_tb_ch1..2.png and amsu_a1_tb_ch3..15.png (100..320 K) and a log line per channel.</summary>
        public static IReadOnlyList<string> Save(IReadOnlyList<ushort[]> packets, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            foreach (var (unitRows, first, name) in new[] { (packets.Where(p => p.Length == MetopAmsuA.A2Words).Select(CalibrateA2).Where(r => r != null).Select(r => r!).ToList(), 1, "a2"),
                                                          (packets.Where(p => p.Length == MetopAmsuA.A1Words).Select(CalibrateA1).Where(r => r != null).Select(r => r!).ToList(), 3, "a1") })
            {
                if (unitRows.Count < 8) continue;
                { var sample = packets.First(p => p.Length == (first == 3 ? MetopAmsuA.A1Words : MetopAmsuA.A2Words)); log?.Invoke($"AMSU-{name.ToUpperInvariant()}: sensori del carico caldo " + string.Join(" ", WarmPrts(sample, first == 3).Select(t => t.ToString("0.0")))); }
                for (var c = 0; c < unitRows[0].Length; c++)
                {
                    var img = new byte[unitRows.Count * AmsuCalibration.Views]; var good = new List<double>();
                    for (var r = 0; r < unitRows.Count; r++)
                    {
                        if (unitRows[r][c] == null) continue;
                        for (var v = 0; v < AmsuCalibration.Views; v++)
                        {
                            var t = unitRows[r][c][AmsuCalibration.Views - 1 - v];
                            if (double.IsNaN(t) || t < 50 || t > 350) continue;
                            good.Add(t); img[r * AmsuCalibration.Views + v] = (byte)Math.Clamp((int)Math.Round((t - 100) * 255 / 220), 1, 255);
                        }
                    }
                    if (good.Count < AmsuCalibration.Views * 4) continue;
                    var path = System.IO.Path.Combine(outDir, $"amsu_{name}_tb_ch{first + c}.png"); System.IO.Directory.CreateDirectory(outDir);
                    PngWriter.Save(path, img, AmsuCalibration.Views, unitRows.Count, 1); files.Add(path);
                    good.Sort(); log?.Invoke($"AMSU-A canale {first + c}: temperatura di brillanza {good[good.Count / 100]:0} K (1%), {good[good.Count / 2]:0} K (mediana), {good[good.Count * 99 / 100]:0} K (99%), non tarata con i dati dell'intestazione del satellite");
                }
            }
            return files;
        }
    }
}
