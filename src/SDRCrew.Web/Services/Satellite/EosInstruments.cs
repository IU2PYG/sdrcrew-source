using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The other instruments of NASA's Aqua and Aura direct broadcast (X band, 8 Mbit/s CADU files): AIRS (2666 spectral channels and four high-resolution ones),
    /// AMSU-A1 and A2, CERES (longwave, shortwave, total) and OMI. Ported from SatDump's <c>eos_support</c> plugin (<c>airs_reader</c>, <c>amsu_a1_reader</c>,
    /// <c>amsu_a2_reader</c>, <c>ceres_reader</c>, <c>omi_reader</c>; GPL-3, credited in the program). Counts are raw, as in SatDump: no calibration.
    /// Virtual channels: AIRS 35 (APID 404), AMSU-A1 20 (261, 262), AMSU-A2 25 (290), CERES FM3 10 (141), OMI 26 (1838, 1840).
    /// </summary>
    public static class EosInstruments
    {
        private const int PayloadAt = 6;       // SatDump's packet.payload starts after the 6-byte primary header

        /// <summary>The spectral channels kept as pictures (all 2666 would be as many PNGs): spread over the three readout groups.</summary>
        public static readonly int[] AirsPick = { 0, 150, 300, 450, 600, 800, 1000, 1200, 1400, 1611, 1800, 2000, 2200, 2400, 2600 };

        public static int ScidOf(string path)
        {
            if (!File.Exists(path)) return 0;
            using var f = File.OpenRead(path); var b = new byte[1024]; var counts = new Dictionary<int, int>();
            for (var n = 0; n < 4000 && f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length; n++)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D) continue;
                var vc = b[5] & 0x3F; if (vc != 35 && vc != 20 && vc != 25 && vc != 10 && vc != 26) continue;
                var scid = ((b[4] & 0x3F) << 2) | (b[5] >> 6); if (scid != 154 && scid != 204) continue;      // Aqua and Aura
                counts[scid] = counts.GetValueOrDefault(scid) + 1;
            }
            var best = counts.OrderByDescending(kv => kv.Value).FirstOrDefault();
            return best.Value >= 10 ? best.Key : 0;
        }

        private static IEnumerable<byte[]> Vcdus(string path, int scid)
        {
            using var f = new BufferedStream(File.OpenRead(path), 1 << 20); var b = new byte[1024];
            while (f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D || (((b[4] & 0x3F) << 2) | (b[5] >> 6)) != scid) continue;
                yield return b.AsSpan(4, 892).ToArray();
            }
        }

        private static IEnumerable<byte[]> Packets(string path, int scid, int vc) => SpacePackets.Read(Vcdus(path, scid), vc, headerAt: 6, zoneStart: 8);
        private static int Apid(byte[] p) => ((p[0] & 7) << 8) | p[1];

        /// <summary><paramref name="count"/> words of <paramref name="bits"/> bits, most significant bit first, from the bit <paramref name="bitStart"/> of <paramref name="p"/>.</summary>
        internal static ushort[] Words(byte[] p, long bitStart, int count, int bits)
        {
            var w = new ushort[count];
            for (var i = 0; i < count; i++)
            {
                var v = 0;
                for (var k = 0; k < bits; k++) { var q = bitStart + (long)i * bits + k; var by = q >> 3; v = (v << 1) | (by < p.Length ? (p[by] >> (7 - (int)(q & 7))) & 1 : 0); }
                w[i] = (ushort)v;
            }
            return w;
        }

        // ---- AIRS ---------------------------------------------------------------------------------------

        public sealed class AirsResult
        {
            public int Lines;
            public readonly Dictionary<int, List<ushort[]>> Channels = new();     // picked channel -> rows of 90
            public readonly List<ushort[]>[] Hd = { new(), new(), new(), new() }; // four channels, rows of 720, 9 per scan
        }

        public static AirsResult Airs(IEnumerable<byte[]> packets)
        {
            var r = new AirsResult(); foreach (var c in AirsPick) r.Channels[c] = new List<ushort[]>();
            var cur = new Dictionary<int, ushort[]>(); var hd = new ushort[4][]; var have = false;
            void Open() { foreach (var c in AirsPick) cur[c] = new ushort[90]; for (var c = 0; c < 4; c++) hd[c] = new ushort[9 * 720]; have = true; }
            void Close() { foreach (var c in AirsPick) r.Channels[c].Add(cur[c]); for (var c = 0; c < 4; c++) for (var y = 0; y < 9; y++) r.Hd[c].Add(hd[c].AsSpan(y * 720, 720).ToArray()); have = false; }
            foreach (var p in packets)
            {
                if (Apid(p) != 404 || p.Length < PayloadAt + 4280) continue;
                int counter = (p[PayloadAt + 10] << 8) | p[PayloadAt + 11], pix = counter;
                if (counter < 278) pix -= 22; else if (counter < 534) pix -= 278; else pix -= 534;
                if (pix < 0 || pix > 89) continue;
                if (!have) Open();
                var w14 = Words(p, (PayloadAt + 12) * 8L, 514, 14);
                var w13 = Words(p, (PayloadAt + 911) * 8L + 4, 1097, 13);
                var w12 = Words(p, (PayloadAt + 2693) * 8L + 7, 1055, 12);
                foreach (var c in AirsPick)
                {
                    ushort v = c < 514 ? (ushort)(w14[c] << 2) : c < 1611 ? (ushort)(w13[c - 514] << 3) : (ushort)(w12[c - 1611] << 4);
                    cur[c][89 - pix] = v;
                }
                // the high-resolution part: the last 288 of the 12-bit words, nine rows of eight pixels per footprint
                for (var c = 0; c < 4; c++)
                    for (var i = 0; i < 8; i++)
                        for (var y = 0; y < 9; y++)
                            hd[c][(8 - y) * 720 + 719 - (pix * 8 + i)] = (ushort)(w12[1055 - 288 + (i * 9 + y) * 4 + c] << 4);
                // a new line starts at the first footprint of each of the three groups: the line in progress is finished
                if (counter == 22 || counter == 278 || counter == 534) { Close(); r.Lines++; }
            }
            return r;
        }

        // ---- AMSU-A -------------------------------------------------------------------------------------

        /// <summary>AMSU-A1: 13 channels of 30 pixels. Both parts of a scan are written the way SatDump does it (the second part lands in the row that the next first part also fills).</summary>
        public static List<ushort[]>[] AmsuA1(IEnumerable<byte[]> packets)
        {
            var img = Enumerable.Range(0, 13).Select(_ => new List<ushort[]> { new ushort[30] }).ToArray(); var line = 0;
            foreach (var p in packets)
            {
                var apid = Apid(p);
                if (apid == 261)
                {
                    if (p.Length < PayloadAt + 704) continue;
                    var buf = new int[340]; for (var i = 0; i < 340; i++) buf[i] = (p[PayloadAt + 22 + 2 * i] << 8) | p[PayloadAt + 23 + 2 * i];
                    for (var c = 0; c < 13; c++) for (var i = 0; i < 20; i++) img[c][line][29 - i] = (ushort)buf[i * 17 + c];
                    line++; foreach (var ch in img) ch.Add(new ushort[30]);
                }
                else if (apid == 262)
                {
                    if (p.Length < PayloadAt + 612) continue;
                    var buf = new int[527]; for (var i = 340; i < 527; i++) { var o = PayloadAt + 16 + 2 * (i - 340); buf[i] = (p[o] << 8) | p[o + 1]; }
                    for (var c = 0; c < 13; c++) for (var i = 20; i < 30; i++) img[c][line][29 - i] = (ushort)buf[i * 17 + c];
                }
            }
            foreach (var ch in img) if (ch.Count > 1) ch.RemoveAt(ch.Count - 1);
            return img;
        }

        /// <summary>AMSU-A2: channels 1 and 2 (23.8 and 31.4 GHz), 30 pixels a line. SatDump writes pixel i at index line*30 + 30 - i, so the first pixel of a line is
        /// the first sample of the next one; the same flat layout is kept.</summary>
        public static List<ushort[]>[] AmsuA2(IEnumerable<byte[]> packets)
        {
            var flat = new[] { new List<ushort>(), new List<ushort>() }; var lines = 0;
            foreach (var p in packets)
            {
                if (Apid(p) != 290 || p.Length < PayloadAt + 350) continue;
                var buf = new int[120]; for (var i = 0; i < 120; i++) buf[i] = (p[PayloadAt + 18 + 2 * i] << 8) | p[PayloadAt + 19 + 2 * i];
                for (var c = 0; c < 2; c++)
                {
                    while (flat[c].Count < (lines + 2) * 30) flat[c].Add(0);
                    for (var i = 0; i < 30; i++) flat[c][lines * 30 + 30 - i] = (ushort)buf[i * 4 + c];
                }
                lines++;
            }
            var img = new[] { new List<ushort[]>(), new List<ushort[]>() };
            for (var c = 0; c < 2; c++) for (var l = 0; l < lines; l++) img[c].Add(flat[c].GetRange(l * 30, 30).ToArray());
            return img;
        }

        // ---- CERES --------------------------------------------------------------------------------------

        /// <summary>CERES FM3: three channels (longwave, shortwave, total) of 206 columns, two picture lines per scan.</summary>
        public static List<ushort[]>[] Ceres(IEnumerable<byte[]> packets)
        {
            var scans = new List<ushort[][]>();
            foreach (var p in packets)
            {
                if (Apid(p) != 141 || p.Length != PayloadAt + 6988) continue;
                var ch = new[] { new ushort[660], new ushort[660], new ushort[660] };
                for (var i = 0; i < 660; i++)
                {
                    var o = PayloadAt + 18 + 10 * i;
                    var longwave = (p[o + 2] << 4) | (p[o + 1] & 0xF); var shortwave = (p[o + 3] << 4) | (p[o + 4] >> 4);
                    var total = ((p[o + 4] & 0xF) << 8) | ((p[o + 5] >> 4) << 4);
                    ch[0][i] = (ushort)(longwave << 4); ch[1][i] = (ushort)(shortwave << 4); ch[2][i] = (ushort)(total << 4);
                }
                scans.Add(ch);
            }
            var img = new[] { new List<ushort[]>(), new List<ushort[]>(), new List<ushort[]>() };
            for (var c = 0; c < 3; c++)
                foreach (var s in scans)
                {
                    var a = new ushort[330]; var b = new ushort[330];
                    for (var x = 0; x < 330; x++)
                    {
                        a[x] = s[c][x]; var off = x + 330 + 5;
                        if (off < 660) b[329 - x] = s[c][off];
                    }
                    img[c].Add(a[64..270]); img[c].Add(b[64..270]);
                }
            return img;
        }

        // ---- OMI ----------------------------------------------------------------------------------------

        public sealed class OmiResult
        {
            public int Lines;
            public readonly Dictionary<int, List<ushort[]>> Channels = new();      // picked channel -> rows of 65
            public readonly List<ushort[]> Visible = new();                         // rows of 120
        }

        public static readonly int[] OmiPick = { 0, 100, 200, 300, 400, 500, 600, 700, 791 };

        public static OmiResult Omi(IEnumerable<byte[]> packets, int apid)
        {
            var r = new OmiResult(); foreach (var c in OmiPick) r.Channels[c] = new List<ushort[]>();
            var frame = new ushort[2047 * 28]; var vis = new List<ushort[]>();
            foreach (var p in packets)
            {
                if (Apid(p) != apid || p.Length < PayloadAt + 4116) continue;
                var counter = p[PayloadAt + 9] & 0x1F; if (counter > 27) continue;
                if (counter == 0)
                {
                    for (var half = 0; half < 2; half++)
                    {
                        var row = new ushort[120]; var a = half == 0 ? 51482 : 51612; var b = half == 0 ? 51547 : 51677;
                        for (var i = 0; i < 60; i++) { row[i * 2] = frame[a + i]; row[i * 2 + 1] = frame[b + i]; }
                        vis.Add(row);
                    }
                    foreach (var c in OmiPick) { var row = new ushort[65]; for (var i = 0; i < 65; i++) row[i] = frame[i * 792 + c]; r.Channels[c].Add(row); }
                    r.Lines++;
                }
                for (var i = 0; i < 2047; i++) frame[counter * 2047 + i] = (ushort)((p[PayloadAt + 18 + 2 * i] << 8) | p[PayloadAt + 19 + 2 * i]);
            }
            // SatDump shows the visible picture with one row per scan, taken from the interleaved rows
            r.Visible.AddRange(vis.Take(r.Lines));
            return r;
        }

        // ---- the whole file -----------------------------------------------------------------------------

        // ---- GBAD (Aqua: attitude and orbit, the ephemeris that geolocation needs) -------------------------

        /// <summary>One orbit state from Aqua's GBAD packets, in km and km/s, time in UNIX seconds.</summary>
        public readonly record struct Ephemeris(double Timestamp, double X, double Y, double Z, double Vx, double Vy, double Vz);

        /// <summary>MIL-STD-1750A extended-precision float (6 bytes: 24-bit mantissa and 8-bit exponent in the first four, 16 more mantissa bits), as SatDump's <c>MiL1750_EPFP</c>.</summary>
        internal static double Mil1750Epfp(byte[] p, int at)
        {
            var m1 = ((p[at] << 24) | (p[at + 1] << 16) | (p[at + 2] << 8) | p[at + 3]) >> 8;          // 24-bit signed mantissa (SatDump divides by 256, which rounds negatives towards zero: about 1 m off)
            var exp = (sbyte)p[at + 3];
            var m2 = (ushort)((p[at + 4] << 8) | p[at + 5]);
            var minus = m1 < 0;
            if (minus)
            {
                m1 = ~m1;
                m2 = unchecked((ushort)(~m2 + 1));
                if (m2 == 0) m1 += 1;
                if (m1 < 0) m1 = 1;
            }
            var v = (m1 * Math.Pow(2, -23) + m2 * Math.Pow(2, -39)) * Math.Pow(2, exp);
            return minus ? -v : v;
        }

        /// <summary>APID 957 packets of virtual channel 3: 120 bytes of payload, time at 2 (seconds) and 6 (15.2 microsecond ticks), then six floats from byte 8. Implausible values are dropped, as in SatDump.</summary>
        public static List<Ephemeris> Gbad(IEnumerable<byte[]> packets)
        {
            var list = new List<Ephemeris>();
            foreach (var p in packets)
            {
                if (Apid(p) != 957 || p.Length != PayloadAt + 120) continue;
                var q = PayloadAt;
                var coarse = (uint)((p[q + 2] << 24) | (p[q + 3] << 16) | (p[q + 4] << 8) | p[q + 5]);
                var fine = (ushort)((p[q + 6] << 8) | p[q + 7]);
                var ts = -378694800.0 + coarse + 3600 + fine * 15.2e-6;
                var v = new double[6];
                for (var i = 0; i < 6; i++) v[i] = Mil1750Epfp(p, q + 8 + 6 * i);
                if (Math.Abs(v[3] / 1e3) > 10 || Math.Abs(v[4] / 1e3) > 10 || Math.Abs(v[5] / 1e3) > 10) continue;
                if (Math.Abs(v[0] / 1e3) > 1e4 || Math.Abs(v[1] / 1e3) > 1e4 || Math.Abs(v[2] / 1e3) > 1e4) continue;
                list.Add(new Ephemeris(ts, v[0] / 1e3, v[1] / 1e3, v[2] / 1e3, v[3] / 1e3, v[4] / 1e3, v[5] / 1e3));
            }
            return list;
        }

        internal static string EphemerisJson(IReadOnlyList<Ephemeris> e)
        {
            var c = System.Globalization.CultureInfo.InvariantCulture; var sb = new System.Text.StringBuilder("[");
            for (var i = 0; i < e.Count; i++)
            {
                var x = e[i]; if (i > 0) sb.Append(',');
                sb.Append(string.Format(c, "{{\"timestamp\":{0:R},\"x\":{1:R},\"y\":{2:R},\"z\":{3:R},\"vx\":{4:R},\"vy\":{5:R},\"vz\":{6:R}}}", x.Timestamp, x.X, x.Y, x.Z, x.Vx, x.Vy, x.Vz));
            }
            return sb.Append(']').ToString();
        }

        public static bool Looks(string path) => ScidOf(path) != 0;

        /// <summary>The pictures of every instrument found in a file of CADUs; the files written.</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null)
        {
            var files = new List<string>(); var scid = ScidOf(path);
            if (scid == 0) return files;
            Directory.CreateDirectory(outDir);
            string Save(string name, IReadOnlyList<ushort[]> rows) => MetopMhs.SaveChannel(Path.Combine(outDir, name), rows, zeroIsMissing: true);
            try
            {
                var a = Airs(Packets(path, scid, 35));
                if (a.Lines > 2)
                {
                    foreach (var kv in a.Channels) files.Add(Save($"airs_{kv.Key + 1}.png", kv.Value));
                    for (var c = 0; c < 4; c++) files.Add(Save($"airs_hd_{c + 1}.png", a.Hd[c]));
                    log?.Invoke($"AIRS: {a.Lines} scansioni, {a.Channels.Count} canali spettrali e 4 ad alta risoluzione (conteggi grezzi)");
                }
            }
            catch (Exception ex) { log?.Invoke("AIRS non riuscito: " + ex.Message); }
            try
            {
                var m = AmsuA1(Packets(path, scid, 20));
                if (m[0].Count > 2) { for (var c = 0; c < 13; c++) files.Add(Save($"amsu_a1_{c + 1}.png", m[c])); log?.Invoke($"AMSU-A1: {m[0].Count} righe, 13 canali"); }
                var m2 = AmsuA2(Packets(path, scid, 25));
                if (m2[0].Count > 2) { for (var c = 0; c < 2; c++) files.Add(Save($"amsu_a2_{c + 1}.png", m2[c])); log?.Invoke($"AMSU-A2: {m2[0].Count} righe, 2 canali"); }
            }
            catch (Exception ex) { log?.Invoke("AMSU-A non riuscito: " + ex.Message); }
            try
            {
                var ce = Ceres(Packets(path, scid, 10));
                if (ce[0].Count > 2) { var n = new[] { "longwave", "shortwave", "total" }; for (var c = 0; c < 3; c++) files.Add(Save($"ceres_{n[c]}.png", ce[c])); log?.Invoke($"CERES: {ce[0].Count} righe"); }
            }
            catch (Exception ex) { log?.Invoke("CERES non riuscito: " + ex.Message); }
            try
            {
                foreach (var (apid, tag) in new[] { (1838, "1"), (1840, "2") })
                {
                    var o = Omi(Packets(path, scid, 26), apid);
                    if (o.Lines < 3) continue;
                    foreach (var kv in o.Channels) files.Add(Save($"omi{tag}_{kv.Key + 1}.png", kv.Value));
                    if (o.Visible.Count > 2) files.Add(Save($"omi{tag}_visibile.png", o.Visible));
                    log?.Invoke($"OMI {tag}: {o.Lines} scansioni");
                }
            }
            catch (Exception ex) { log?.Invoke("OMI non riuscito: " + ex.Message); }
            if (scid == 154)
                try
                {
                    var eph = Gbad(Packets(path, scid, 3));
                    if (eph.Count > 0)
                    {
                        var f = Path.Combine(outDir, "gbad_efemeridi.json"); File.WriteAllText(f, EphemerisJson(eph)); files.Add(f);
                        log?.Invoke($"GBAD: {eph.Count} stati orbitali (posizione e velocità)");
                    }
                }
                catch (Exception ex) { log?.Invoke("GBAD non riuscito: " + ex.Message); }
            return files;
        }
    }
}
