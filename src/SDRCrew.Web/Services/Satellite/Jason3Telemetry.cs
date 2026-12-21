using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Jason-3 (S-band, SCID 524) science telemetry from the space packets recovered by <see cref="CcsdsDump"/>; no imagery exists for this mission. Layout (public descriptions of the downlink, checked against the
    /// packet lengths of a real recording): payload bytes 0-5 = time (16-bit weeks + 32-bit seconds since 1980-01-06, no leap seconds); AMR-2 radiometer APID 1408, payload 186 bytes, 16 groups of three 16-bit
    /// little-endian counts from byte 37 (12 measurements, and groups 3, 7, 11, 15 are calibration; checked against the reference pictures of a real recording, 2026-12-17); Poseidon-3B altimeter APID 1031 (C band) / 1032 (Ku band), payload at least 930 bytes, echo waveform = 8 rows of 104 bytes from byte 96;
    /// LPT sensors APID 1316..1319, 16-bit big-endian words after the time (raw, meaning not decoded). Poseidon sample layout and all units are not verified: counts are raw.
    /// </summary>
    public static class Jason3Telemetry
    {
        public sealed record Result(int Amr2, int Poseidon, int Lpt, IReadOnlyList<string> Files);
        private static DateTime Time(byte[] pk) => new DateTime(1980, 1, 6, 0, 0, 0, DateTimeKind.Utc).AddDays(7 * ((pk[6] << 8) | pk[7])).AddSeconds(((long)pk[8] << 24) | ((long)pk[9] << 16) | ((long)pk[10] << 8) | pk[11]);
        private static string T(byte[] pk) => Time(pk).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        /// <param name="packets">All packets (any virtual channel / APID) of the recording.</param>
        public static Result Write(IEnumerable<byte[]> packets, string outDir, Action<string>? log = null)
        {
            Directory.CreateDirectory(outDir); var files = new List<string>(); var amr = new StringBuilder("time_utc;group;ch1;ch2;ch3;calibration\n"); var lpt = new StringBuilder("time_utc;apid;words_hex\n");
            var pos = new StringBuilder("time_utc;band;first_sample_above_10;samples_above_10\n"); var echoes = new Dictionary<int, List<byte[]>>(); int na = 0, np = 0, nl = 0;
            foreach (var pk in packets)
            {
                if (pk.Length < 12) continue; var apid = ((pk[0] & 7) << 8) | pk[1]; var pl = pk.Length - 6;
                try
                {
                    if (apid == 1408 && pl == 186)
                    {
                        var t = T(pk); na++;
                        for (var g = 0; g < 16; g++) { var o = 6 + 37 + 6 * g; if (o + 6 > pk.Length) break; amr.Append(t).Append(';').Append(g).Append(';').Append(pk[o] | (pk[o + 1] << 8)).Append(';').Append(pk[o + 2] | (pk[o + 3] << 8)).Append(';').Append(pk[o + 4] | (pk[o + 5] << 8)).Append(';').Append(g % 4 == 3 ? 1 : 0).Append('\n'); }
                    }
                    else if ((apid == 1031 || apid == 1032) && pl >= 930)
                    {
                        var t = T(pk); np++; if (!echoes.TryGetValue(apid, out var list)) echoes[apid] = list = new();
                        for (var r = 0; r < 8; r++)
                        {
                            var row = new byte[104]; Array.Copy(pk, 6 + 96 + 104 * r, row, 0, 104); list.Add(row);
                            var first = Array.FindIndex(row, v => v > 10); pos.Append(t).Append(';').Append(apid == 1031 ? "C" : "Ku").Append(';').Append(first).Append(';').Append(row.Count(v => v > 10)).Append('\n');
                        }
                    }
                    else if (apid >= 1316 && apid <= 1319 && pk.Length >= 14)
                    {
                        nl++; lpt.Append(T(pk)).Append(';').Append(apid).Append(';'); for (var o = 12; o + 1 < pk.Length; o += 2) lpt.Append(((pk[o] << 8) | pk[o + 1]).ToString("X4")).Append(o + 3 < pk.Length ? " " : ""); lpt.Append('\n');
                    }
                }
                catch (ArgumentOutOfRangeException) { }       // a corrupted time code
            }
            void Save(string name, StringBuilder sb, int n) { if (n == 0) return; var p = Path.Combine(outDir, name); File.WriteAllText(p, sb.ToString(), new UTF8Encoding(false)); files.Add(p); }
            Save("jason3_amr2.csv", amr, na); Save("jason3_poseidon.csv", pos, np); Save("jason3_lpt.csv", lpt, nl);
            foreach (var (apid, rows) in echoes)
            {
                if (rows.Count < 16) continue; var img = new byte[104 * rows.Count]; for (var r = 0; r < rows.Count; r++) Array.Copy(rows[r], 0, img, r * 104, 104);
                var png = Path.Combine(outDir, apid == 1031 ? "jason3_poseidon_C.png" : "jason3_poseidon_Ku.png"); PngWriter.Save(png, img, 104, rows.Count, 1); files.Add(png);
            }
            log?.Invoke($"Jason-3: AMR-2 {na} pacchetti, Poseidon {np}, LPT {nl}");
            return new Result(na, np, nl, files);
        }
    }
}
