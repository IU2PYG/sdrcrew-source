using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MetOp "native" (.nat, EPS format) Level 1B files from the EUMETSAT archive, optionally bzip2-compressed: the record walker, the instrument record layouts and the calibration constants
    /// are those of the native readers of SatDump (AVHRR, AMSU-A, MHS, HIRS and IASI). GOME is not read: the reference reader is disabled in SatDump itself.
    /// </summary>
    public static class MetopNat
    {
        private sealed record Rec(int Cls, int Sub, int Size, double Start, int Pos);

        private static double Cds(byte[] d, int p) => 946684800.0 + ((d[p] << 8) | d[p + 1]) * 86400.0 + (double)(((uint)d[p + 2] << 24) | ((uint)d[p + 3] << 16) | ((uint)d[p + 4] << 8) | d[p + 5]) / 1e3;
        private static int I32(byte[] d, int p) => (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3];
        private static short I16(byte[] d, int p) => (short)((d[p] << 8) | d[p + 1]);

        public static bool Looks(string path)
        {
            try
            {
                var n = Path.GetFileName(path);
                if (!(n.StartsWith("AVHR_", StringComparison.Ordinal) || n.StartsWith("AMSA_", StringComparison.Ordinal) || n.StartsWith("MHSx_", StringComparison.Ordinal) || n.StartsWith("HIRS_", StringComparison.Ordinal) || n.StartsWith("IASI_", StringComparison.Ordinal))) return false;
                return n.EndsWith(".nat", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".nat.bz2", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".bz2", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static List<Rec> Records(byte[] d, out string satId)
        {
            var list = new List<Rec>(); var p = 0; satId = "M00";
            while (p + 20 <= d.Length)
            {
                var size = I32(d, p + 4); if (size < 20 || p + size > d.Length) break;
                var r = new Rec(d[p], d[p + 2], size, Cds(d, p + 8), p); list.Add(r);
                if (r.Cls == 1 && size >= 20 + 676 + 3) satId = Encoding.ASCII.GetString(d, p + 20 + 664 - 20 + 32, 3);
                p += size;
            }
            return list;
        }

        private static string SatName(string id) => id switch { "M02" => "MetOp-A", "M01" => "MetOp-B", "M03" => "MetOp-C", _ => "MetOp" };

        public static List<string> Process(string path, string outDir, Action<string>? log = null)
        {
            var d = File.ReadAllBytes(path);
            if (d.Length > 3 && d[0] == 'B' && d[1] == 'Z' && d[2] == 'h') { log?.Invoke("MetOp NAT: bzip2…"); d = Bzip2Reader.Decompress(d); }
            var recs = Records(d, out var satId); var written = new List<string>();
            var name = Path.GetFileName(path);
            if (recs.Count == 0) { log?.Invoke("MetOp NAT: nessun record leggibile"); return written; }
            Directory.CreateDirectory(outDir);
            var t0 = recs.Where(r => r.Cls == 8).Select(r => r.Start).OrderBy(x => x).ToList();
            var median = t0.Count > 0 ? t0[t0.Count / 2] : 0;
            log?.Invoke($"MetOp NAT {SatName(satId)}: {recs.Count} record, {t0.Count} di dati, " + (median > 0 ? DateTime.UnixEpoch.AddSeconds(median).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC" : ""));
            if (name.StartsWith("AVHR_", StringComparison.Ordinal)) Avhrr(d, recs, outDir, written, log);
            else if (name.StartsWith("AMSA_", StringComparison.Ordinal)) Amsu(d, recs, outDir, written, log);
            else if (name.StartsWith("MHSx_", StringComparison.Ordinal)) Mhs(d, recs, outDir, written, log);
            else if (name.StartsWith("HIRS_", StringComparison.Ordinal)) Hirs(d, recs, outDir, written, log);
            else if (name.StartsWith("IASI_", StringComparison.Ordinal)) Iasi(d, recs, outDir, written, log);
            return written;
        }

        private static void Save(string dir, string name, ushort[] px, int w, int h, List<string> written, double[]? phys = null, double nu = 0, bool thermal = false)
        {
            ProductOutput.RawAndPreview(dir, name, px, w, h, written);
            if (phys == null) return;
            if (thermal && nu > 0)
            {
                var t = phys.Select(v => double.IsNaN(v) ? double.NaN : ProductOutput.BrightnessTemperature(v, nu)).ToArray();
                var s = t.Where(v => !double.IsNaN(v)).OrderBy(v => v).ToArray();
                if (s.Length > 16 && s[s.Length / 2] is > 150 and < 360) { ProductOutput.Temperature(dir, name, t, w, h, written); return; }
            }
            ProductOutput.Stretched(dir, name, phys, w, h, written);
        }

        private static void Avhrr(byte[] d, List<Rec> recs, string dir, List<string> written, Action<string>? log)
        {
            var rows = recs.Where(r => r.Cls == 8).ToList(); if (rows.Count == 0) return;
            var w = (d[rows[0].Pos + 22] << 8) | d[rows[0].Pos + 23]; if (w <= 0 || w > 4096) return;
            var data = new ushort[6][]; for (var c = 0; c < 6; c++) data[c] = new ushort[(long)w * rows.Count];
            var line = 0;
            foreach (var r in rows)
            {
                if (r.Pos + 24 + 5 * w * 2 > d.Length) break;
                var ch3a = (d[r.Pos + 26580 + 1] & 1) != 0;
                for (var c = 0; c < 5; c++)
                {
                    var c2 = c switch { 0 => 0, 1 => 1, 2 => ch3a ? 2 : 3, 3 => 4, _ => 5 };
                    for (var i = 0; i < w; i++) data[c2][line * w + i] = (ushort)(I16(d, r.Pos + 24 + (c * w + i) * 2) + 32768);
                }
                line++;
            }
            string[] names = { "1", "2", "3a", "3b", "4", "5" }; double[] nu = { 15879.9236, 11995.0733, 6221.0447, 2666.9951, 932.6465, 838.857 };
            for (var c = 0; c < 6; c++)
            {
                if (data[c].All(v => v == 0)) continue;
                var phys = data[c].Select(v => v == 0 ? double.NaN : (v - 32768.0) / (c == 2 || c == 3 ? 10000 : 100)).ToArray();
                Save(dir, "avhrr_" + names[c], data[c], w, line, written, phys, nu[c], c >= 3);
            }
            log?.Invoke($"AVHRR/3: {w} x {line}");
        }

        private static void Amsu(byte[] d, List<Rec> recs, string dir, List<string> written, Action<string>? log)
        {
            var rows = recs.Where(r => r.Cls == 8 && r.Sub == 2).ToList(); const int w = 30; if (rows.Count == 0) return;
            double[] nu = { 0.793883, 1.047391, 1.677827, 1.761218, 1.78777, 1.814589, 1.832601, 1.851281, 1.911, 1.911, 1.911, 1.911, 1.911, 1.911, 2.96872 };
            var data = new ushort[15][]; for (var c = 0; c < 15; c++) data[c] = new ushort[w * rows.Count]; var line = 0;
            foreach (var r in rows)
            {
                if (r.Pos + 22 + w * 15 * 4 > d.Length) break;
                for (var c = 0; c < 15; c++) for (var i = 0; i < w; i++) data[c][line * w + (29 - i)] = (ushort)(I32(d, r.Pos + 22 + (i * 15 + c) * 4) >> 2);
                line++;
            }
            for (var c = 0; c < 15; c++)
                Save(dir, $"amsu_{c + 1:00}", data[c], w, line, written, data[c].Select(v => v == 0 ? double.NaN : (double)((uint)v << 2) / 1e7).ToArray(), nu[c], true);
            log?.Invoke($"AMSU-A: {w} x {line}, 15 canali");
        }

        private static void Mhs(byte[] d, List<Rec> recs, string dir, List<string> written, Action<string>? log)
        {
            var rows = recs.Where(r => r.Cls == 8 && r.Sub == 2).ToList(); const int w = 90; if (rows.Count == 0) return;
            double[] nu = { 2.96872, 5.236956, 6.114597, 6.114597, 6.348092 };
            var data = new ushort[5][]; for (var c = 0; c < 5; c++) data[c] = new ushort[w * rows.Count]; var line = 0;
            foreach (var r in rows)
            {
                if (r.Pos + 83 + w * 5 * 4 > d.Length) break;
                for (var c = 0; c < 5; c++) for (var i = 0; i < w; i++) data[c][line * w + (89 - i)] = (ushort)(I32(d, r.Pos + 83 + (i * 5 + c) * 4) >> 4);
                line++;
            }
            for (var c = 0; c < 5; c++)
                Save(dir, $"mhs_{c + 1}", data[c], w, line, written, data[c].Select(v => v == 0 ? double.NaN : (double)((uint)v << 4) / 1e7).ToArray(), nu[c], true);
            log?.Invoke($"MHS: {w} x {line}, 5 canali");
        }

        private static void Hirs(byte[] d, List<Rec> recs, string dir, List<string> written, Action<string>? log)
        {
            var rows = recs.Where(r => r.Cls == 8 && r.Sub == 2).ToList(); const int w = 56; if (rows.Count == 0) return;
            var data = new ushort[20][]; for (var c = 0; c < 20; c++) data[c] = new ushort[w * rows.Count]; var line = 0;
            foreach (var r in rows)
            {
                if (r.Pos + 74 + w * 84 > d.Length) break;
                for (var c = 0; c < 20; c++)
                    for (var i = 0; i < w; i++)
                    {
                        var v = (ushort)((I32(d, r.Pos + 74 + i * 84 + 4 + c * 4) >> 16) + 32768);
                        data[c][line * w + (55 - i)] = c != 11 ? (ushort)(65535 - v) : v;
                    }
                line++;
            }
            int[] order = { 0, 16, 1, 2, 12, 3, 17, 10, 18, 6, 7, 19, 9, 13, 5, 4, 14, 11, 15, 8 };
            for (var c = 0; c < 20; c++) Save(dir, $"hirs_{order[c] + 1:00}", data[c], w, line, written);
            log?.Invoke($"HIRS/4: {w} x {line}, 20 canali");
        }

        private static void Iasi(byte[] d, List<Rec> recs, string dir, List<string> written, Action<string>? log)
        {
            var rows = recs.Where(r => r.Cls == 8 && r.Sub == 2).ToList(); const int w = 60; const int ch = 8700; if (rows.Count == 0) return;
            var lines = rows.Count * 2; var keep = Enumerable.Range(0, 29).Select(i => i * 300).ToArray();
            var data = keep.ToDictionary(c => c, c => new ushort[w * lines]); var line = 0;
            foreach (var r in rows)
            {
                if (r.Pos + 276790 + w * 2 * ch * 2 > d.Length) break;
                foreach (var c in keep)
                    for (var i = 0; i < w / 2; i++)
                    {
                        ushort V(int k) { var p = r.Pos + 276790 + ((i * 4 + k) * ch + c) * 2; return (ushort)((d[p] << 8) | d[p + 1]); }
                        // le quattro righe del campo: il riferimento ne mescola due nell'ultima; qui ognuna viene dal proprio elemento
                        data[c][line * w + 59 - (i * 2 + 0)] = V(3); data[c][line * w + 59 - (i * 2 + 1)] = V(1);
                        data[c][(line + 1) * w + 59 - (i * 2 + 0)] = V(2); data[c][(line + 1) * w + 59 - (i * 2 + 1)] = V(0);
                    }
                line += 2;
            }
            foreach (var c in keep) Save(dir, $"iasi_{c + 1:0000}", data[c], w, line, written);
            log?.Invoke($"IASI: {w} x {line}, 29 canali su {ch} salvati (uno ogni 300)");
        }
    }
}
