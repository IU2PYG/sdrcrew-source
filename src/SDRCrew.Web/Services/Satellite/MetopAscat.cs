using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// ASCAT, the wind scatterometer of the MetOp satellites: virtual channel 15, APID 208..213 (one per antenna beam), 660-byte space packets. From byte 146
    /// there are 256 echo power samples, each a 16-bit floating point number (the upper half of an IEEE single: sign, 8-bit exponent, 7-bit mantissa).
    /// Found by matching a public MetOp-B recording with its reference product (Sat Archive): all the lines are identical, except that the reference shows
    /// as infinite the few samples smaller than 1, which here keep their value. Echo power only: no calibration, no wind; <see cref="Maps"/> places it on the Earth (middle beams clearly aligned with the coast on a MetOp-B pass, 2024-11-30; the outer beams are a little displaced along the track).
    /// </summary>
    public static class MetopAscat
    {
        public const int Vc = 15, FirstApid = 208, Beams = 6, Samples = 256, PacketBytes = 660;
        private const int FirstSample = 146;

        /// <summary>One line of one beam (0..5); null if it is not an ASCAT science packet.</summary>
        public static (int Beam, float[] Power)? Row(ReadOnlySpan<byte> packet)
        {
            if (packet.Length != PacketBytes) return null;
            var beam = (((packet[0] & 7) << 8) | packet[1]) - FirstApid;
            if (beam < 0 || beam >= Beams) return null;
            var power = new float[Samples];
            for (var i = 0; i < Samples; i++)
                power[i] = BitConverter.Int32BitsToSingle(((packet[FirstSample + 2 * i] << 8) | packet[FirstSample + 2 * i + 1]) << 16);
            return (beam, power);
        }

        /// <summary>One PNG per beam (ascat_1.png ... ascat_6.png), grey proportional to the logarithm of the power.</summary>
        public static IReadOnlyList<string> Save(IReadOnlyList<(int Beam, float[] Power)> rows, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            foreach (var beam in rows.GroupBy(r => r.Beam).OrderBy(g => g.Key))
            {
                var lines = beam.Select(r => r.Power.Select(Level).ToArray()).ToList();
                if (lines.Count < 8) continue;
                files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"ascat_{beam.Key + 1}.png"), lines));
                log?.Invoke($"ASCAT fascio {beam.Key + 1}: {lines.Count} righe (potenza dell'eco, scala logaritmica)");
            }
            return files;
        }

        // 1000 steps per decade; values of 1 or less, negative or not numbers are black
        private static ushort Level(float v) => v > 1 && float.IsFinite(v) ? (ushort)Math.Min(65535, 1000 * MathF.Log10(v)) : (ushort)0;

        private const double Re = 6371.0, Height = 817.0;

        /// <summary>Slant range (km) to the ground for an incidence angle (degrees) at satellite height <see cref="Height"/>.</summary>
        private static double SlantRange(double incidenceDeg)
        {
            var t = incidenceDeg * Math.PI / 180;
            return -Re * Math.Cos(t) + Math.Sqrt((Re + Height) * (Re + Height) - Re * Re * Math.Sin(t) * Math.Sin(t));
        }

        /// <summary>Angle from nadir (degrees) of the ray to a ground point at slant range r.</summary>
        private static double NadirAngle(double r)
        {
            var cosA = ((Re + Height) * (Re + Height) + r * r - Re * Re) / (2 * (Re + Height) * r);
            return Math.Acos(Math.Clamp(cosA, -1, 1)) * 180 / Math.PI;
        }

        /// <summary>First and last sample of the swath (incidence 25 and 65 degrees) as found on the coast of the verification pass.</summary>
        public static int SwathStart = 24, SwathEnd = 236;

        /// <summary>
        /// Echo power on the map, one picture per beam (mappa_ascat_N.png). A beam looks sideways at an azimuth of 45, 90 or 135 degrees from the flight direction; the 256 samples
        /// of a line are equal steps of slant range from incidence 25 to 65 degrees (samples <see cref="SwathStart"/>..<see cref="SwathEnd"/>), so each is placed from the satellite
        /// position at the time of the packet. Beams 0-2 and 3-5 are the two sides; the side and the order of the three azimuths are taken from the coast like the scan direction
        /// of the other sounders (the middle beams, always at 90 degrees, decide the side).
        /// </summary>
        public static IReadOnlyList<string> Maps(IReadOnlyList<(int Beam, float[] Power)> rows, IReadOnlyList<DateTime?> times, string tle1, string tle2, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            var perBeam = Enumerable.Range(0, Beams).Select(b => Enumerable.Range(0, rows.Count).Where(i => rows[i].Beam == b && i < times.Count && times[i] != null).OrderBy(i => times[i]).ToList()).ToArray();
            if (perBeam.Any(l => l.Count < 20)) return files;
            var coast = SwathGeo.Coastlines(); if (coast.Count == 0) return files;
            var mid = perBeam[1][perBeam[1].Count / 2]; if (SwathGeo.TleEpoch(tle1) is { } ep && Math.Abs((times[mid]!.Value - ep).TotalDays) > SwathGeo.MaxTleAgeDays)
            { log?.Invoke("ASCAT: orbita troppo lontana dal passaggio, mappa non fatta"); return files; }

            double[] Nadir(int a, int b) { var rA = SlantRange(25); var rB = SlantRange(65); return Enumerable.Range(0, Samples).Select(i => NadirAngle(rA + (i - a) * (rB - rA) / (b - a))).ToArray(); }
            (double[][] Lat, double[][] Lon, byte[] Image) Place(int beam, double[] nadir, double azimuth)
            {
                var idx = perBeam[beam]; var utc = idx.Select(i => times[i]!.Value).ToList();
                var az = Enumerable.Repeat(azimuth, Samples).ToArray();
                var (lat, lon) = SwathGeo.Locate(utc, tle1, tle2, nadir, 0, false, null, az);
                var img = SwathGeo.Stretch(idx.Select(i => rows[i].Power.Select(Level).ToArray()).ToList());
                return (lat, lon, img);
            }
            double Score(int beam, double[] nadir, double azimuth)
            {
                var (lat, lon, img) = Place(beam, nadir, azimuth);
                var g = SwathGeo.MakeGrid(lat, lon, 1200); if (g == null) return double.NaN;
                var (map, set) = SwathGeo.Rasterize(g, lat, lon, img, Samples);
                return SwathGeo.CoastScore(g, map, set, coast);
            }

            // swath edges and side from the middle beams
            (double Score, int A, int B, int Side)? best = null;
            foreach (var a in new[] { 12, 18, 24, 30, 36 })
                foreach (var b in new[] { 216, 226, 236, 246 })
                    foreach (var side in new[] { 1, -1 })
                    {
                        var nad = Nadir(a, b);
                        var s1 = Score(1, nad, 90 * side); var s2 = Score(4, nad, -90 * side);
                        if (double.IsNaN(s1) || double.IsNaN(s2)) continue;
                        var sc = (s1 + s2) / 2; if (best == null || sc > best.Value.Score) best = (sc, a, b, side);
                    }
            if (best == null) { log?.Invoke("ASCAT: poca costa nel passaggio, mappa non fatta"); return files; }
            var (bs, ba, bb, bside) = best.Value; log?.Invoke($"ASCAT: fasci centrali, lato {(bside > 0 ? "destro" : "sinistro")}, campioni {ba}..{bb}, punteggio {bs:0.00}");
            var nadir = Nadir(ba, bb);
            // fore/aft order from the outer beams
            double SideScore(bool foreFirst) => new[] { 0, 2, 3, 5 }.Select(b => { var az = (b % 3 == 0) == foreFirst ? 45 : 135; var sgn = b < 3 ? bside : -bside; return Score(b, nadir, az * sgn); }).Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Average();
            var (f1, f2) = (SideScore(true), SideScore(false)); var foreFirst = f1 >= f2;
            log?.Invoke($"ASCAT: ordine dei fasci esterni, punteggi {f1:0.00} / {f2:0.00}");
            for (var b = 0; b < Beams; b++)
            {
                var az = b % 3 == 1 ? 90 : (b % 3 == 0) == foreFirst ? 45 : 135; var sgn = b < 3 ? bside : -bside;
                var (lat, lon, img) = Place(b, nadir, az * sgn);
                var m = SwathGeo.ProjectLocated(lat, lon, img, Samples, Path.Combine(outDir, $"mappa_ascat_{b + 1}.png"));
                if (m != null) { files.Add(m.Png); log?.Invoke($"Mappa ASCAT fascio {b + 1}: lat {m.LatMin:0.0}..{m.LatMax:0.0}, lon {m.LonMin:0.0}..{m.LonMax:0.0}"); }
            }
            return files;
        }
    }
}
