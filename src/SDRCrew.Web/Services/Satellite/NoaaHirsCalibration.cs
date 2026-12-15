using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Brightness temperatures of the thermal channels (1..19) of the HIRS/4 of NOAA-19 from the TIP frames of HRPT.
    /// Frame layout of the instrument data (KLM tables 4.3.4.1.1-1 and 4.3.4.1.2-1): an element is 36 bytes (see <see cref="NoaaHirs"/>), a scan line is 64 elements, 56 earth views then
    /// retrace elements: 58 holds the four internal warm target thermometers (5 samples each). Every 40 lines the instrument looks at space and at the warm target for a line each
    /// (calibration cycle, 256 s); the status bits of element 63 do not flag them on a real NOAA-19 pass, so the two lines are found from the counts (almost constant along the line in the window channel).
    /// Method (KLM section 7.2 without the terms that need data of the level 1b header): thermometer counts to kelvin with the polynomial of table D.6-11, mean of the working ones,
    /// apparent temperature b + c T with the band coefficients of table D.6-10, Planck radiance of the target (c1 = 1.1910439e-5, c2 = 1.4387686), straight line through the mean counts of
    /// the space (radiance 0) and warm target views of the cycle, interpolated in time between cycles, inverse Planck with the band correction undone.
    /// NOT applied: the quadratic term a2 of the detector non-linearity (it is in the level 1b header), the baffle temperature correction of the intercept.
    /// Verified by plausibility only.
    /// </summary>
    public static class NoaaHirsCalibration
    {
        private const double C1 = 1.1910439e-5, C2 = 1.4387686;
        /// <summary>Central wavenumber, band coefficients b and c of channels 1..19 (table D.6-10).</summary>
        private static readonly (double Nu, double B, double C)[] BandN19 =
        {
            (669.33, 0.001311, 0.99999), (680.31, 0.007803, 0.99996), (688.85, 0.018599, 0.99991), (702.65, 0.018578, 0.99992), (715.80, 0.018657, 0.99992),
            (733.39, 0.019877, 0.99991), (749.12, 0.020736, 0.99991), (899.46, 0.065019, 0.99977), (1028.14, 0.038021, 0.99988), (802.32, 0.016169, 0.99994),
            (1362.20, 0.075651, 0.99981), (1531.04, 0.104860, 0.99997), (2185.02, 0.016756, 0.99997), (2213.95, 0.017841, 0.99997), (2232.65, 0.016756, 0.99997),
            (2246.86, 0.017311, 0.99997), (2420.81, 0.032879, 0.99995), (2518.41, 0.045757, 0.99993), (2661.92, 0.276520, 0.99962),
        };
        /// <summary>Warm target thermometers 1..5 (table D.6-11): A + B c + C c2 + D c3 + E c4 + F c5.</summary>
        private static readonly double[][] PrtN19 =
        {
            new[] { 301.3430, 6.559203E-03, 8.890766E-08, 3.698309E-11, 1.035249E-15, 5.511736E-19 },
            new[] { 301.3513, 6.57007E-03, 8.810926E-08, 3.661233E-11, 1.102671E-15, 5.730959E-19 },
            new[] { 301.3393, 6.568216E-03, 8.870932E-08, 3.686241E-11, 1.072081E-15, 5.644733E-19 },
            new[] { 301.4060, 6.565761E-03, 8.805033E-08, 3.693582E-11, 1.126270E-15, 5.590464E-19 },
            new[] { 301.3661, 6.555488E-03, 8.867036E-08, 3.673157E-11, 1.104859E-15, 5.673649E-19 },
        };


        private static readonly (double Nu, double B, double C)[] BandN18 =
        {
            (668.18, 0.001128, 0.99999), (680.94, 0.008162, 0.99996), (689.68, 0.019228, 0.99991), (703.81, 0.017887, 0.99992), (714.34, 0.019409, 0.99991),
            (731.54, 0.019968, 0.99991), (750.56, 0.109210, 0.99973), (900.46, 0.065734, 0.99977), (1029.10, 0.043472, 0.99986), (800.73, 0.016207, 0.99994),
            (1364.70, 0.071179, 0.99982), (1532.20, 0.110780, 0.99975), (2189.20, 0.017224, 0.99997), (2208.40, 0.018594, 0.99997), (2238.40, 0.019559, 0.99997),
            (2246.70, 0.017640, 0.99997), (2419.20, 0.029872, 0.99995), (2515.40, 0.048696, 0.99993), (2666.10, 0.280120, 0.99962),
        };
        /// <summary>NOAA-18 warm target thermometers (table D.4-11: the A coefficients are garbled in the text, 2.8e+01; with 3.0e+02 as in NOAA-19 the target of a real pass comes out at room temperature, with 2.8e+02 it is 20 K too cold).</summary>
        private static readonly double[][] PrtN18 =
        {
            new[] { 301.8913, 6.571395E-03, 8.918025E-08, 3.469261E-11, 8.789154E-16, 6.667266E-19 },
            new[] { 302.3452, 6.556452E-03, 8.791554E-08, 3.575126E-11, 1.010300E-15, 5.881786E-19 },
            new[] { 302.1351, 6.574104E-03, 9.044518E-08, 3.422432E-11, 8.675638E-16, 6.772438E-19 },
            new[] { 301.8215, 6.571375E-03, 8.890512E-08, 3.598827E-11, 1.001696E-15, 5.830618E-19 },
            new[] { 302.3273, 6.569930E-03, 8.772601E-08, 3.383069E-11, 1.044107E-15, 6.888075E-19 },
        };

        /// <summary>Band table and thermometers of one instrument.</summary>
        public sealed record Instrument((double Nu, double B, double C)[] Band, double[][] Prt);
        public static readonly Instrument Noaa19 = new(BandN19, PrtN19), Noaa18 = new(BandN18, PrtN18);

        public const int ThermalChannels = 19;

        public static double Planck(double kelvin, double nu) => C1 * nu * nu * nu / (Math.Exp(C2 * nu / kelvin) - 1);
        public static double Kelvin(double radiance, double nu) => radiance <= 0 ? double.NaN : C2 * nu / Math.Log(1 + C1 * nu * nu * nu / radiance);

        public static double PrtKelvin(int prt, double count, Instrument? inst = null)
        {
            var f = (inst ?? Noaa19).Prt[prt]; var t = 0.0; for (var i = f.Length - 1; i >= 0; i--) t = t * count + f[i]; return t;
        }

        /// <summary>The 13-bit words (sign and magnitude, positive when the first bit is 1) of a 36-byte element, 20 of them from bit 26.</summary>
        public static int[] Words(ReadOnlySpan<byte> e)
        {
            var w = new int[20];
            for (var k = 0; k < 20; k++)
            {
                var value = 0; for (var bit = 26 + 13 * k; bit < 39 + 13 * k; bit++) value = (value << 1) | ((e[bit >> 3] >> (7 - (bit & 7))) & 1);
                w[k] = (value >> 12) == 1 ? value & 0x0FFF : -(value & 0x0FFF);
            }
            return w;
        }

        /// <summary>One line of the instrument: 56 earth views (or the calibration views), PRT counts, the kind of target it looked at.</summary>
        public sealed class Line
        {
            public int Index;
            public readonly int[][] Views = new int[64][];      // [element] signed words of the 20 channels; null if not received
            public readonly bool[] Valid = new bool[64];
            public double[] Prt = new double[0];                // counts of the thermometers seen in element 58 (mean of the 5 samples), 4 values; empty if not seen
            public readonly List<DateTime> Offsets = new();     // frame time minus the view's offset from the scan middle, one per received element (empty without time codes)
            public int Status = -1;                             // bits 45..52 of element 63 (bit 52 is the least significant), -1 if not seen; it does not show the calibration lines of NOAA-19 (checked on a real pass)
        }

        /// <summary>The lines of a series of TIP frames, in order.</summary>
        public static List<Line> Lines(IEnumerable<byte[]> tips) => Lines(tips.Select(t => (t, (DateTime?)null)));

        /// <summary>The lines with the times of the frames that carried them.</summary>
        public static List<Line> Lines(IEnumerable<(byte[] Frame, int Day, long Ms)> frames, int year)
        {
            var start = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return Lines(frames.Select(f => (f.Frame, (DateTime?)(f.Day >= 1 && f.Day <= 366 && f.Ms < 86400000 ? start.AddDays(f.Day - 1).AddMilliseconds(f.Ms) : null))));
        }

        /// <summary>Time of a line: the median of the frame times corrected for the position of each element in the scan (0.1 s per view).</summary>
        public static DateTime? LineTime(Line l) => l.Offsets.Count == 0 ? null : l.Offsets.OrderBy(t => t).ElementAt(l.Offsets.Count / 2);

        public static List<Line> Lines(IEnumerable<(byte[] Frame, DateTime? Time)> timed)
        {
            var lines = new List<Line>(); Line? cur = null; var last = -1;
            Span<byte> e = stackalloc byte[36];
            foreach (var (tip, time) in timed)
            {
                for (var i = 0; i < 36; i++) e[i] = tip[Positions[i]];
                var number = ((e[2] & 31) << 1) | (e[3] >> 7);
                var minorFrame = ((tip[4] & 1) << 8) | tip[5];
                if (number != (minorFrame % 64 + 63) % 64) continue;           // the TIP minor frame counter and the element number agree (the earth views are one behind)
                if (cur == null || number <= last && number < 8) { cur = new Line { Index = lines.Count }; lines.Add(cur); }
                last = number;
                cur.Views[number] = Words(e); cur.Valid[number] = (e[35] & 2) != 0;
                if (time != null && number < Views) cur.Offsets.Add(time.Value.AddSeconds(-(number - 27.5) * 0.1));
                if (number == 58)
                {
                    var w = cur.Views[58]; cur.Prt = new double[4];
                    for (var k = 0; k < 4; k++) { double s = 0; for (var j = 0; j < 5; j++) s += w[5 * k + j]; cur.Prt[k] = s / 5; }
                }
                if (number == 63) { var b = 0; for (var bit = 44; bit < 52; bit++) b = (b << 1) | ((e[bit >> 3] >> (7 - (bit & 7))) & 1); cur.Status = b; }
            }
            return lines;
        }

        // channel (0 = channel 1) -> position of its word in the element
        private static readonly int[] WordOfChannel = BuildWordOfChannel();
        private static int[] BuildWordOfChannel()
        {
            int[] channelOfWord = { 0, 16, 1, 2, 12, 3, 17, 10, 18, 6, 7, 19, 9, 13, 5, 4, 14, 11, 15, 8 };
            var r = new int[20]; for (var w = 0; w < 20; w++) r[channelOfWord[w]] = w; return r;
        }
        public const int Views = 56;

        /// <summary>A calibration cycle: the line that looked at space and the one that looked at the warm target, mean counts per thermal channel and the warm target temperature.</summary>
        public sealed class Cycle
        {
            public int SpaceLine, WarmLine; public double Position => (SpaceLine + WarmLine) / 2.0;
            public double[] Space = new double[ThermalChannels], Warm = new double[ThermalChannels]; public double WarmKelvin;
        }

        private static double[]? Stats(Line l, int channel, int minViews = 40)
        {
            var v = new List<double>(); var w = WordOfChannel[channel];
            for (var k = 8; k < Views; k++) if (l.Views[k] != null && l.Valid[k]) v.Add(l.Views[k][w]);
            if (v.Count < minViews) return null;
            var m = v.Average(); return new[] { m, Math.Sqrt(v.Select(x => (x - m) * (x - m)).Average()) };
        }

        /// <summary>Warm target temperature of a line: mean of the plausible thermometers, NaN if none.</summary>
        public static double WarmTarget(Line l, Instrument? inst = null)
        {
            var t = l.Prt.Select((c, k) => PrtKelvin(k, c, inst)).Where(x => x > 250 && x < 330).ToList();
            return t.Count == 0 ? double.NaN : t.Average();
        }

        /// <summary>The calibration cycles of a pass.</summary>
        public static List<Cycle> Cycles(IReadOnlyList<Line> lines, Instrument? inst = null)
        {
            var window = 7; var stat = lines.Select(l => Stats(l, window, 20)).ToArray();     // channel 8, the 11 micron window: an earth line is never constant along the 48 views
            var candidate = stat.Select(x => x != null && x[1] < 30).ToArray();
            var res = new List<Cycle>();
            for (var i = 0; i + 1 < lines.Count; i++)
            {
                if (!candidate[i] || !candidate[i + 1]) continue;
                var (sp, wm) = stat[i]![0] > stat[i + 1]![0] ? (i, i + 1) : (i + 1, i);       // counts fall as the radiance rises
                var tw = WarmTarget(lines[wm], inst); if (double.IsNaN(tw)) tw = WarmTarget(lines[sp], inst); if (double.IsNaN(tw)) { i++; continue; }
                var c = new Cycle { SpaceLine = sp, WarmLine = wm, WarmKelvin = tw }; var ok = true;
                for (var ch = 0; ch < ThermalChannels && ok; ch++)
                {
                    var a = Stats(lines[sp], ch, 20); var b = Stats(lines[wm], ch, 20);
                    if (a == null || b == null || Math.Abs(a[0] - b[0]) < 50) ok = false; else { c.Space[ch] = a[0]; c.Warm[ch] = b[0]; }
                }
                if (ok) res.Add(c);
                i++;
            }
            return res;
        }

        /// <summary>Brightness temperatures [line][channel 0..18][view 0..55] in kelvin, NaN where there is no valid view; null for the calibration lines and for lines before any cycle is known.</summary>
        public static double[][][]? Calibrate(IReadOnlyList<Line> lines, IReadOnlyList<Cycle> cycles, Instrument? inst = null)
        {
            var band = (inst ?? Noaa19).Band;
            if (cycles.Count == 0) return null;
            var res = new double[lines.Count][][]; var isCal = new HashSet<int>(cycles.SelectMany(c => new[] { c.SpaceLine, c.WarmLine }));
            for (var i = 0; i < lines.Count; i++)
            {
                if (isCal.Contains(i)) continue;
                var a = cycles.LastOrDefault(c => c.Position <= i) ?? cycles[0]; var b = cycles.FirstOrDefault(c => c.Position > i) ?? cycles[^1];
                var f = ReferenceEquals(a, b) ? 0 : Math.Clamp((i - a.Position) / (b.Position - a.Position), 0, 1);
                var tw = a.WarmKelvin + f * (b.WarmKelvin - a.WarmKelvin);
                var line = lines[i]; var t = new double[ThermalChannels][];
                for (var c = 0; c < ThermalChannels; c++)
                {
                    t[c] = new double[Views]; var (nu, bb, cc) = band[c];
                    var cs = a.Space[c] + f * (b.Space[c] - a.Space[c]); var cw = a.Warm[c] + f * (b.Warm[c] - a.Warm[c]);
                    var rw = Planck(bb + cc * tw, nu); var rs = Planck(bb + cc * 2.73, nu);
                    for (var k = 0; k < Views; k++)
                    {
                        t[c][k] = double.NaN; if (line.Views[k] == null || !line.Valid[k]) continue;
                        var r = rs + (rw - rs) * (cs - line.Views[k][WordOfChannel[c]]) / (cs - cw);
                        var tb = Kelvin(r, nu); if (!double.IsNaN(tb)) t[c][k] = (tb - bb) / cc;
                    }
                }
                res[i] = t;
            }
            return res;
        }

        /// <summary>Pictures hirs_tb_ch01..19.png (150..330 K, 100..350 K accepted) and a log line per channel.</summary>
        public static IReadOnlyList<string> Save(IEnumerable<byte[]> tips, string outDir, Action<string>? log = null, Instrument? inst = null)
            => Save(Lines(tips), outDir, log, inst, null);

        /// <summary>As above; with the TLE and the time codes it also draws maps of the channels 8 and 4 on the globe (brightness temperature, 150..330 K in 16 bits as K x 100).</summary>
        public static IReadOnlyList<string> Save(List<Line> lines, string outDir, Action<string>? log, Instrument? inst, (string L1, string L2)? tle)
        {
            var files = new List<string>(); var cycles = Cycles(lines, inst);
            log?.Invoke($"HIRS: {lines.Count} linee, {cycles.Count} cicli di calibrazione" + (cycles.Count > 0 ? $", target caldo {cycles.Average(c => c.WarmKelvin):0.0} K" : ""));
            var cal = Calibrate(lines, cycles, inst); if (cal == null) return files;
            var rows = Enumerable.Range(0, lines.Count).Where(i => cal[i] != null).ToList(); if (rows.Count < 8) return files;
            for (var c = 0; c < ThermalChannels; c++)
            {
                var img = new byte[rows.Count * Views]; var good = new List<double>();
                for (var r = 0; r < rows.Count; r++)
                    for (var v = 0; v < Views; v++)
                    {
                        var t = cal[rows[r]]![c][Views - 1 - v];
                        if (double.IsNaN(t) || t < 100 || t > 350) continue;
                        good.Add(t); img[r * Views + v] = (byte)Math.Clamp((int)Math.Round((t - 150) * 255 / 180), 1, 255);
                    }
                if (good.Count < Views * 4) continue;
                var path = System.IO.Path.Combine(outDir, $"hirs_tb_ch{c + 1:00}.png"); System.IO.Directory.CreateDirectory(outDir); PngWriter.Save(path, img, Views, rows.Count, 1); files.Add(path);
                good.Sort(); log?.Invoke($"HIRS canale {c + 1}: temperatura di brillanza {good[good.Count / 100]:0} K (1%), {good[good.Count / 2]:0} K (mediana), {good[good.Count * 99 / 100]:0} K (99%), senza correzione di non linearita'");
            }
            if (tle is { } tl) try { files.AddRange(Maps(lines, cal, tl.L1, tl.L2, outDir, log)); } catch (Exception ex) { log?.Invoke("HIRS mappa calibrata non riuscita: " + ex.Message); }
            return files;
        }

        /// <summary>Maps of the window channel 8 (11.1 micron) and of channel 4 (14.2 micron, cold upper troposphere), in kelvin.</summary>
        public static IReadOnlyList<string> Maps(List<Line> lines, double[][][] cal, string tle1, string tle2, string outDir, Action<string>? log = null, int[]? channels = null)
        {
            var times = new List<DateTime>(); var sel = new List<int>();
            for (var i = 0; i < lines.Count; i++) if (cal[i] != null && LineTime(lines[i]) is { } t) { times.Add(t); sel.Add(i); }
            if (sel.Count < 20) return Array.Empty<string>();
            var clean = JpssViirs.CleanTimes(times, 6.4);
            channels ??= new[] { 7, 3 };
            var chans = new List<IReadOnlyList<ushort[]>>();
            for (var c = 0; c < ThermalChannels; c++)
            {
                var rows = new List<ushort[]>();
                foreach (var i in sel)
                {
                    var r = new ushort[Views];
                    for (var v = 0; v < Views; v++) { var k = cal[i]![c][Views - 1 - v]; r[v] = double.IsNaN(k) || k < 100 || k > 350 ? (ushort)0 : (ushort)Math.Round(k * 100); }
                    rows.Add(r);
                }
                chans.Add(rows);
            }
            var dt = Enumerable.Range(0, Views).Select(k => (27.5 - k) * 0.1).ToArray();
            return SwathGeo.MapChannels("hirs_tb", clean, chans, channels, 1.8, tle1, tle2, outDir, log, 1, 1, 0, null, dt);
        }
        private static readonly int[] Positions = { 16, 17, 22, 23, 26, 27, 30, 31, 34, 35, 38, 39, 42, 43, 54, 55, 58, 59, 62, 63, 66, 67, 70, 71, 74, 75, 78, 79, 82, 83, 84, 85, 88, 89, 92, 93 };
    }
}
