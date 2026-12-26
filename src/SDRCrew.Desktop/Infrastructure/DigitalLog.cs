using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>One decoded message as it is written to the log.</summary>
    public record DigitalLogEntry(DateTime UtcTime, string Mode, double Mhz, string? Band, int SnrDb, double DtSeconds, int AudioHz,
        string Message, string? Callsign, string? Country, string? Grid, double? DistanceKm);

    /// <summary>
    /// The digital modes' log: every message decoded by FT8, FT4, FT2, LQ, WSPR, JT65, MSK144, Q65 and JS8 is appended to a monthly CSV file
    /// (Documents\SDRCrew\Log digitale\digitale_AAAA-MM.csv, times in UTC) the moment it is decoded, with no button to press. The statistics and the
    /// map are built from these files, so nothing is lost when the program is closed - and the files open in Excel as they are.
    /// </summary>
    public static class DigitalLog
    {
        // SDRCREW_DIGITAL_LOG_DIR redirects the folder (tests must not touch the real log)
        public static string Folder => Environment.GetEnvironmentVariable("SDRCREW_DIGITAL_LOG_DIR") is { Length: > 0 } d ? d : SDRCrew.Web.Services.PlatformPaths.Under(SDRCrew.Web.Services.PlatformPaths.Documents, "Log digitale");

        private const string Header = "UTC,Modo,MHz,Banda,SNR,DT,Hz,Messaggio,Nominativo,Paese,Locatore,Km";
        private static readonly object Lock = new();

        private static string PathFor(DateTime utc) => Path.Combine(Folder, $"digitale_{utc:yyyy-MM}.csv");

        public static void Append(DigitalLogEntry e)
        {
            lock (Lock)
            {
                try
                {
                    Directory.CreateDirectory(Folder);
                    var path = PathFor(e.UtcTime);
                    var fresh = !File.Exists(path);
                    using var w = new StreamWriter(path, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: fresh));
                    if (fresh) w.WriteLine(Header);
                    var c = CultureInfo.InvariantCulture;
                    w.WriteLine(string.Join(",",
                        e.UtcTime.ToString("yyyy-MM-dd HH:mm:ss", c), Q(e.Mode), e.Mhz.ToString("0.000000", c), Q(e.Band), e.SnrDb.ToString(c),
                        e.DtSeconds.ToString("0.0", c), e.AudioHz.ToString(c), Q(e.Message), Q(e.Callsign), Q(e.Country), Q(e.Grid),
                        e.DistanceKm is double km ? km.ToString("0", c) : ""));
                }
                catch { /* disk full / file open in Excel: this decode is not logged, the next one tries again */ }
            }
        }

        private static string Q(string? s) => s == null ? "" : s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

        /// <summary>All logged messages at or after <paramref name="sinceUtc"/>, oldest first.</summary>
        public static List<DigitalLogEntry> Read(DateTime sinceUtc)
        {
            var list = new List<DigitalLogEntry>();
            try
            {
                if (!Directory.Exists(Folder)) return list;
                foreach (var file in Directory.GetFiles(Folder, "digitale_*.csv").OrderBy(f => f, StringComparer.Ordinal))
                {
                    // a monthly file whose month ended before the cut-off cannot hold anything newer
                    if (TryMonthOf(file) is { } month && month.AddMonths(1) <= sinceUtc) continue;
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);   // still being appended to, or open in Excel
                    using var r = new StreamReader(stream, Encoding.UTF8);
                    var first = true;
                    string? line;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (first) { first = false; if (line.StartsWith("UTC,", StringComparison.Ordinal)) continue; }
                        if (Parse(line) is { } e && e.UtcTime >= sinceUtc) list.Add(e);
                    }
                }
            }
            catch { /* a damaged file ends the read; what was read so far is still good */ }
            return list;
        }

        private static DateTime? TryMonthOf(string file) =>
            DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file).Replace("digitale_", ""), "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;

        private static DigitalLogEntry? Parse(string line)
        {
            var f = Split(line);
            if (f.Count < 12) return null;
            var c = CultureInfo.InvariantCulture;
            if (!DateTime.TryParseExact(f[0], "yyyy-MM-dd HH:mm:ss", c, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)) return null;
            double.TryParse(f[2], NumberStyles.Float, c, out var mhz);
            int.TryParse(f[4], NumberStyles.Integer, c, out var snr);
            double.TryParse(f[5], NumberStyles.Float, c, out var dt);
            int.TryParse(f[6], NumberStyles.Integer, c, out var hz);
            double? km = double.TryParse(f[11], NumberStyles.Float, c, out var k) ? k : null;
            static string? N(string s) => s.Length == 0 ? null : s;
            return new DigitalLogEntry(t, f[1], mhz, N(f[3]), snr, dt, hz, f[7], N(f[8]), N(f[9]), N(f[10]), km);
        }

        // minimal CSV splitter: commas, with "..." quoting and "" for a quote inside
        private static List<string> Split(string line)
        {
            var res = new List<string>(); var sb = new StringBuilder(); var quoted = false;
            for (var i = 0; i < line.Length; i++)
            {
                var ch = line[i];
                if (quoted)
                {
                    if (ch == '"') { if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else quoted = false; }
                    else sb.Append(ch);
                }
                else if (ch == '"') quoted = true;
                else if (ch == ',') { res.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(ch);
            }
            res.Add(sb.ToString());
            return res;
        }
    }
}
