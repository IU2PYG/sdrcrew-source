using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// ATMS brightness temperatures (Suomi NPP, NOAA-20, NOAA-21), ported from SatDump's calibrator, which follows the algorithm of the NOAA ADL software: the cold
    /// space and warm target views of every scan, the platinum thermometers of the warm target and of the shelf, a gain from the two targets, the quadratic
    /// term and the reflector emissivity. Coefficients come from SatDump's calibration table (an embedded resource). It needs the calibration packets
    /// (APID 515), the warm-target packets (530) and the housekeeping packets (531) of the same virtual channel as the science packets (528).
    /// </summary>
    public static class JpssAtmsCalibration
    {
        private const int Channels = 22, Views = 96, NPrtKav = 8, NPrtWg = 7, Words = 215;
        private const double C1 = 1.1910427e-05, C2 = 1.4387752, BeamCountsToDeg = 360.0 / 65536.0, DegToRad = Math.PI / 180.0;

        public sealed class Coefficients
        {
            public double[][] ScanBias = null!, BeamEfficiency = null!, RadianceBandCorrection = null!;
            public double[] CentralFrequency = null!, ReflectorEmissivity = null!;
            public double[][][] QuadraticRc = null!;
            public double[][] ShelfTemp = null!;
            public int[] MapRc = null!;
            public double PrtConvergence, ReflectorTempOffset; public int ResolverOffset, PrtLoops; public bool UseQuadratic;
        }

        internal sealed class CalibPkt
        {
            public double PamKav, PamWg; public double[][] PrtKav = new double[NPrtKav][], PrtWg = new double[NPrtWg][], PrtShelf = new double[4][];
            public double[] WarmBias = new double[5], ColdBias = new double[5];
        }

        internal sealed class HotPkt { public ushort[] Kav = new ushort[NPrtKav], Wq = new ushort[NPrtWg]; public ushort KavPam, WgPam; }

        public sealed class Scan
        {
            public DateTime Utc;
            public ushort[][] Counts = Enumerable.Range(0, Channels).Select(_ => new ushort[Views]).ToArray();
            public ushort[][] Cold = Enumerable.Range(0, Channels).Select(_ => new ushort[4]).ToArray(), Warm = Enumerable.Range(0, Channels).Select(_ => new ushort[4]).ToArray();
            public double[] AngleScene = new double[Views], AngleCold = new double[4], AngleWarm = new double[4];
            internal CalibPkt? Cal; internal HotPkt? Hot; internal ushort[]? Eng;
        }

        private static readonly Lazy<Dictionary<string, Coefficients>> Table = new(LoadTable);

        public static string TableName(int spacecraftId) => spacecraftId switch { 157 => "Suomi NPP", 159 => "NOAA 20 (JPSS-1)", 177 => "NOAA 21 (JPSS-2)", _ => "" };

        public static Coefficients? For(string name) => Table.Value.TryGetValue(name, out var c) ? c : null;

        private static Dictionary<string, Coefficients> LoadTable()
        {
            var o = new Dictionary<string, Coefficients>();
            using var s = typeof(JpssAtmsCalibration).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Satellite.atms_calibration.json");
            if (s == null) return o;
            using var doc = JsonDocument.Parse(s);
            double[] D1(JsonElement e) => e.EnumerateArray().Select(x => x.GetDouble()).ToArray();
            double[][] D2(JsonElement e) => e.EnumerateArray().Select(D1).ToArray();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var e = p.Value;
                o[p.Name] = new Coefficients
                {
                    ScanBias = D2(e.GetProperty("scanBias")), BeamEfficiency = D2(e.GetProperty("beamEfficiencyCorrection")), RadianceBandCorrection = D2(e.GetProperty("radianceBandCorrection")),
                    CentralFrequency = D1(e.GetProperty("centralFrequency")), ReflectorEmissivity = D1(e.GetProperty("reflectorEmissivity")),
                    QuadraticRc = e.GetProperty("quadraticRc").EnumerateArray().Select(D2).ToArray(), ShelfTemp = D2(e.GetProperty("shelfTemp")),
                    MapRc = e.GetProperty("mapRc").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                    PrtConvergence = e.GetProperty("prtConvergence").GetDouble(), ReflectorTempOffset = e.GetProperty("reflectorTempOffset").GetDouble(),
                    ResolverOffset = e.GetProperty("resolverOffset").GetInt32(), PrtLoops = e.GetProperty("prtLoops").GetInt32(), UseQuadratic = e.GetProperty("useQuadraticTerm").GetInt32() != 0
                };
            }
            return o;
        }

        private static int W(byte[] p, int payloadWord) => (p[6 + 8 + payloadWord * 2] << 8) | p[6 + 8 + payloadWord * 2 + 1];

        /// <summary>The scans in order, with the last calibration, warm-target and housekeeping packets seen before each, like SatDump's reader.</summary>
        public static List<Scan> Read(IEnumerable<byte[]> packets)
        {
            var scans = new List<Scan>(); Scan? cur = null; var pos = -1;
            CalibPkt? lastCal = null; HotPkt? lastHot = null; ushort[]? lastEng = null;
            var day = packets.Where(p => p.Length >= 62 && (((p[0] & 7) << 8) | p[1]) == JpssAtms.Apid).GroupBy(p => (p[6] << 8) | p[7]).OrderByDescending(g => g.Count()).Select(g => (int?)g.Key).FirstOrDefault();
            foreach (var p in packets)
            {
                var apid = ((p[0] & 7) << 8) | p[1]; var payload = p.Length - 6;
                if (apid == JpssAtms.Apid && payload >= 56)
                {
                    var ms = ((long)p[8] << 24) | ((long)p[9] << 16) | ((long)p[10] << 8) | p[11];
                    if (((p[6] << 8) | p[7]) != day || ms >= 86_400_000) continue;
                    if ((p[6 + 10] >> 7) == 1)
                    {
                        cur = new Scan { Cal = lastCal, Hot = lastHot, Eng = lastEng, Utc = new DateTime(1958, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day.Value).AddMilliseconds(ms) };
                        scans.Add(cur); pos = 0;
                    }
                    if (cur == null) continue;
                    double angle = (short)((p[6 + 8] << 8) | p[6 + 9]);
                    if (pos >= 0 && pos < Views)
                    {
                        for (var c = 0; c < Channels; c++) cur.Counts[c][Views - 1 - pos] = (ushort)((p[6 + 12 + c * 2] << 8) | p[6 + 13 + c * 2]);
                        cur.AngleScene[Views - 1 - pos] = angle;
                    }
                    else if (pos - Views is >= 0 and < 4)
                    {
                        for (var c = 0; c < Channels; c++) cur.Cold[c][pos - Views] = (ushort)((p[6 + 12 + c * 2] << 8) | p[6 + 13 + c * 2]);
                        cur.AngleCold[pos - Views] = angle;
                    }
                    else if (pos - Views - 4 is >= 0 and < 4)
                    {
                        for (var c = 0; c < Channels; c++) cur.Warm[c][pos - Views - 4] = (ushort)((p[6 + 12 + c * 2] << 8) | p[6 + 13 + c * 2]);
                        cur.AngleWarm[pos - Views - 4] = angle;
                    }
                    pos++;
                }
                else if (apid == 515 && payload >= 438) lastCal = ParseCal(p);
                else if (apid == 530 && payload >= 42)
                {
                    var h = new HotPkt();
                    for (var i = 0; i < NPrtKav; i++) h.Kav[i] = (ushort)W(p, i);
                    h.KavPam = (ushort)W(p, 8);
                    for (var i = 0; i < NPrtWg; i++) h.Wq[i] = (ushort)W(p, 9 + i);
                    h.WgPam = (ushort)W(p, 16); lastHot = h;
                }
                else if (apid == 531 && payload >= 156) { var e = new ushort[74]; for (var i = 0; i < 74; i++) e[i] = (ushort)W(p, i); lastEng = e; }
            }
            return scans;
        }

        private static CalibPkt ParseCal(byte[] p)
        {
            var w = new int[Words]; for (var i = 0; i < Words; i++) w[i] = W(p, i);
            static double R0(int x) => 1900.0 + 0.003 * x;
            static double Alpha(int x) => 0.002 + 5e-8 * x;
            static double Delta(int x) => 5e-5 * x;
            static double Beta(int x) => 6e-5 * x - 2.0;
            static double Rc(int x) => 0.0003 * x;
            var c = new CalibPkt { PamKav = 2300.0 + 0.006 * w[0], PamWg = 2300.0 + 0.006 * w[1] };
            for (var i = 0; i < NPrtKav; i++) c.PrtKav[i] = new[] { R0(w[2 + 4 * i]), Alpha(w[3 + 4 * i]), Delta(w[4 + 4 * i]), Beta(w[5 + 4 * i]) };
            for (var i = 0; i < NPrtWg; i++) c.PrtWg[i] = new[] { R0(w[34 + 4 * i]), Alpha(w[35 + 4 * i]), Delta(w[36 + 4 * i]), Beta(w[37 + 4 * i]) };
            for (var i = 0; i < 5; i++) { c.WarmBias[i] = -7.5e-6 * w[62 + i]; c.ColdBias[i] = 1.5e-5 * w[67 + i]; }
            for (var i = 0; i < 4; i++) c.PrtShelf[i] = new[] { R0(w[139 + 4 * i]), Alpha(w[140 + 4 * i]), Delta(w[141 + 4 * i]), Rc(w[142 + 4 * i]) };
            return c;
        }

        // ───────────────── physics ─────────────────
        public static double WavenumberOfHz(double hz) => hz / 299792458.0 / 100.0;
        public static double TemperatureToRadiance(double t, double v) => C1 * v * v * v / (Math.Exp(C2 * v / t) - 1);
        public static double RadianceToTemperature(double l, double v) => C2 * v / Math.Log(C1 * v * v * v / l + 1);

        /// <summary>Solves a platinum thermometer by Newton's method, as the original does; false when it does not converge.</summary>
        private static bool Prt(double r0, double alpha, double delta, double beta, double ri, Coefficients k, out double degC)
        {
            var r0a = r0 * alpha; var tguess = ((ri - r0) / r0a) - 1; degC = tguess + k.PrtConvergence + 1; var loops = 0;
            while (Math.Abs(degC - tguess) > k.PrtConvergence)
            {
                tguess = degC; var tg100 = tguess / 100.0;
                var ft = r0 - ri + (r0a * (tguess - (delta * (tg100 - 1.0) * tg100) - (beta * (tg100 - 1.0) * Math.Pow(tg100, 3))));
                var fp = r0a * (1.0 - (delta * ((tguess / 5000.0) - 0.01)) - (beta * ((Math.Pow(tguess, 3) / 2.5e7) - (3.0 * Math.Pow(tguess, 2) / 1.0e6))));
                degC = tguess - (ft / fp);
                if (++loops > k.PrtLoops) return false;
            }
            return true;
        }

        private static (double warm, double shelf) PrtTemps(int ich, CalibPkt cal, HotPkt hot, ushort[] eng, Coefficients k)
        {
            var kav = ich < 15; var rref = kav ? cal.PamKav : cal.PamWg; var cref = kav ? hot.KavPam : hot.WgPam; double coff = eng[45];
            var n = kav ? NPrtKav : NPrtWg; double sum = 0; var valid = 0;
            for (var i = 0; i < n; i++)
            {
                var co = kav ? cal.PrtKav[i] : cal.PrtWg[i]; if (co[0] == 0) continue;
                var ri = rref * ((double)(kav ? hot.Kav[i] : hot.Wq[i]) - coff) / (cref - coff);
                if (Prt(co[0], co[1], co[2], co[3], ri, k, out var t)) { sum += t + 273.15; valid++; }
            }
            var warm = valid > 0 ? sum / valid : 0;
            // the second shelf thermometer is the base plate temperature (clamped to the table's range)
            double shelf = -1; var ioff = kav ? 0 : 2; var i2 = 1;
            var s = cal.PrtShelf[i2 + ioff]; double bp = kav ? eng[28] : eng[27];
            if (s[0] != 0)
            {
                var ri = rref * (bp - coff) / (cref - coff);
                if (Prt(s[0], s[1], s[2], s[3], ri, k, out var d))
                    shelf = d < k.ShelfTemp[0][i2 + ioff] ? k.ShelfTemp[0][i2 + ioff] + 273.15 : d > k.ShelfTemp[2][i2 + ioff] ? k.ShelfTemp[2][i2 + ioff] + 273.15 : d + 273.15;
            }
            return (warm, shelf);
        }

        private static double Mean(ushort[] v)
        {
            // the original starts its sum at -1; kept so the values agree with SatDump's
            double sum = -1; var n = 0; foreach (var x in v) if (x != 0) { sum += x; n++; }
            return n > 0 ? sum / n : -1;
        }

        private static double SaTarget(Coefficients k, int ich, double ang, double target, double refl)
        {
            var eps = k.ReflectorEmissivity[ich]; var d = refl - target;
            var f = ich is 1 or 2 or 16 ? Math.Pow(Math.Sin(ang), 2) : Math.Pow(Math.Cos(ang), 2);
            return eps * d + (1 - eps) * eps * d * f;
        }

        /// <summary>Brightness temperature (K) of every view of a scan: [channel][view]; NaN where the scan lacks the packets or counts it needs. The quadratic term and the scene reflector correction of the original are not applied: in SatDump's code they act on a shadowed variable and have no effect, and the table's units for them cannot be checked.</summary>
        public static double[][] Calibrate(Scan s, Coefficients k)
        {
            var o = Enumerable.Range(0, Channels).Select(_ => Enumerable.Repeat(double.NaN, Views).ToArray()).ToArray();
            if (s.Cal == null || s.Hot == null || s.Eng == null) return o;
            double Angle(double counts) => (counts - k.ResolverOffset) * BeamCountsToDeg;
            var angC = s.AngleCold.Select(Angle).Where(a => a is >= -180 and <= 180).Select(a => a * DegToRad).ToList();
            var angW = s.AngleWarm.Select(Angle).Where(a => a is >= -180 and <= 180).Select(a => a * DegToRad).ToList();
            if (angC.Count == 0 || angW.Count == 0) return o;
            double angc = angC.Average(), angw = angW.Average();
            for (var ich = 0; ich < Channels; ich++)
            {
                var (warmPrt, baseplate) = PrtTemps(ich, s.Cal, s.Hot, s.Eng, k);
                if (warmPrt == 0 || baseplate < 0) continue;
                var nu = WavenumberOfHz(k.CentralFrequency[ich]);
                var shelfCorr = k.RadianceBandCorrection[0][ich] + k.RadianceBandCorrection[1][ich] * (baseplate + k.ReflectorTempOffset);
                var shelfRad = TemperatureToRadiance(shelfCorr, nu);
                double cw = Mean(s.Warm[ich]), cc = Mean(s.Cold[ich]);
                var bi = Math.Min(4, ich < 2 ? ich : ich < 15 ? 2 : ich == 15 ? 3 : 4);
                var tw = warmPrt + s.Cal.WarmBias[bi]; var tc = 2.73 + s.Cal.ColdBias[bi];
                var twRad = TemperatureToRadiance(k.RadianceBandCorrection[0][ich] + k.RadianceBandCorrection[1][ich] * tw, nu); twRad += SaTarget(k, ich, angw, twRad, shelfRad);
                var tcRad = TemperatureToRadiance(k.RadianceBandCorrection[0][ich] + k.RadianceBandCorrection[1][ich] * tc, nu); tcRad += SaTarget(k, ich, angc, tcRad, shelfRad);
                var gain = (cw - cc) / (twRad - tcRad);
                if (!(gain > 0)) continue;
                for (var x = 0; x < Views; x++)
                {
                    int scnt = s.Counts[ich][x]; if (scnt == 0) continue;
                    var tk = twRad + ((scnt - cw) / gain);
                    var tkb = k.BeamEfficiency[ich][95 - x] * tk + k.ScanBias[ich][95 - x] * tcRad;
                    var tb = tkb > 0 ? RadianceToTemperature(tkb, nu) : double.NaN; o[ich][x] = tb is >= 50 and <= 350 ? tb : double.NaN;      // outside the physical range: counts damaged by lost packets
                }
            }
            return o;
        }

        /// <summary>The temperature pictures of all channels (atms_NN_temperatura.png) and a summary (atms_temperature.json) from a file of frames; empty when the coefficients or packets are missing.</summary>
        public static List<string> SaveFromFrames(IEnumerable<byte[]> vcdus, string outDir, Action<string>? log = null)
        {
            var written = new List<string>();
            var all = vcdus as IList<byte[]> ?? vcdus.ToList();
            var ids = all.Take(4000).Where(v => v.Length >= 892).Select(JpssAtms.SpacecraftId).Where(i => i is 157 or 159 or 177).GroupBy(i => i).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
            if (ids.Count == 0) return written;
            var k = For(TableName(ids[0]));
            if (k == null) { log?.Invoke("ATMS: coefficienti di calibrazione non disponibili per questo satellite"); return written; }
            var packets = SpacePackets.Read(all.Where(v => v.Length >= 892 && JpssAtms.SpacecraftId(v) == ids[0]), JpssAtms.VirtualChannel, headerAt: 6, zoneStart: 8).ToList();
            var scans = Read(packets);
            if (scans.Count < 8) return written;
            var cal = scans.Select(s => Calibrate(s, k)).ToList();
            var valid = cal.Count(c => c.Any(ch => ch.Any(v => !double.IsNaN(v))));
            if (valid == 0) { log?.Invoke("ATMS: mancano i pacchetti di calibrazione (APID 515, 530, 531) per ricavare le temperature"); return written; }
            Directory.CreateDirectory(outDir);
            var summary = new List<object>();
            for (var c = 0; c < Channels; c++)
            {
                var flat = new double[cal.Count * Views];
                for (var y = 0; y < cal.Count; y++) Array.Copy(cal[y][c], 0, flat, y * Views, Views);
                ProductOutput.Stretched(outDir, $"atms_{c + 1:00}", flat, Views, cal.Count, written, "_temperatura");
                // the same on a fixed scale (100..320 K), for the colour composites
                var grey = new byte[flat.Length];
                for (var i = 0; i < grey.Length; i++) grey[i] = double.IsNaN(flat[i]) ? (byte)0 : (byte)Math.Clamp((int)Math.Round((flat[i] - 100) * 255 / 220), 1, 255);
                var fixedScale = System.IO.Path.Combine(outDir, $"atms_{c + 1:00}_tb.png");
                if (System.IO.Directory.Exists(outDir)) { PngWriter.Save(fixedScale, grey, Views, cal.Count, 1); written.Add(fixedScale); }
                var ok = flat.Where(v => !double.IsNaN(v)).OrderBy(v => v).ToArray();
                if (ok.Length > 0) summary.Add(new { canale = c + 1, frequenza_ghz = Math.Round(k.CentralFrequency[c] / 1e9, 3), minima_k = Math.Round(ok[0], 1), mediana_k = Math.Round(ok[ok.Length / 2], 1), massima_k = Math.Round(ok[^1], 1), pixel_validi = ok.Length });
            }
            File.WriteAllText(Path.Combine(outDir, "atms_temperature.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
            log?.Invoke($"ATMS: temperature di brillanza di {summary.Count} canali su {valid} scansioni calibrabili ({scans.Count} in tutto)");
            return written;
        }
    }
}
