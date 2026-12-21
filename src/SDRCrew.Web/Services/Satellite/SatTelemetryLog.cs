using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The numeric telemetry values of every packet received, kept per satellite with the time of reception, so a value (a battery voltage, a temperature)
    /// can be drawn over time. Fed from the lines shown under each packet ("name = number unit"), so every source of telemetry is covered the same way.
    /// One line of JSON per packet, append only; a satellite's file stops growing at 4 MB.
    /// </summary>
    public static class SatTelemetryLog
    {
        public static string Folder { get; set; } = Path.Combine(SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir, "satellite", "telemetry");
        private const long MaxBytes = 4_000_000;
        private static readonly Regex NumberLine = new(@"^\s*(?<name>[^=\[\]]+?)\s=\s(?<v>[-+]?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)(?:\s+\S+)?\s*$", RegexOptions.Compiled);
        private static readonly object Gate = new();

        private static string PathOf(int norad) => System.IO.Path.Combine(Folder, norad.ToString(CultureInfo.InvariantCulture) + ".jsonl");

        /// <summary>The numbers in the telemetry lines of one packet, by field name (the last one wins when a name repeats).</summary>
        public static Dictionary<string, double> Parse(IEnumerable<string> lines)
        {
            var d = new Dictionary<string, double>();
            foreach (var l in lines)
            {
                var m = NumberLine.Match(l); if (!m.Success) continue;
                if (double.TryParse(m.Groups["v"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && !double.IsNaN(v) && !double.IsInfinity(v)) d[m.Groups["name"].Value.Trim()] = v;
            }
            return d;
        }

        public static void Record(int norad, IEnumerable<string> lines, DateTime? whenUtc = null)
        {
            if (norad <= 0) return;
            var values = Parse(lines); if (values.Count == 0) return;
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Folder);
                    var p = PathOf(norad);
                    if (File.Exists(p) && new FileInfo(p).Length > MaxBytes) return;
                    File.AppendAllText(p, JsonSerializer.Serialize(new Entry { T = (whenUtc ?? DateTime.UtcNow).ToString("o", CultureInfo.InvariantCulture), V = values }) + "\n");
                }
            }
            catch { }
        }

        private sealed class Entry { public string T { get; set; } = ""; public Dictionary<string, double> V { get; set; } = new(); }

        private static List<(DateTime T, Dictionary<string, double> V)> Load(int norad)
        {
            var list = new List<(DateTime, Dictionary<string, double>)>();
            try
            {
                lock (Gate)
                {
                    var p = PathOf(norad); if (!File.Exists(p)) return list;
                    foreach (var line in File.ReadLines(p))
                    {
                        if (line.Length == 0) continue;
                        try
                        {
                            var e = JsonSerializer.Deserialize<Entry>(line);
                            if (e != null && DateTime.TryParse(e.T, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)) list.Add((t, e.V));
                        }
                        catch (JsonException) { }
                    }
                }
            }
            catch { }
            return list;
        }

        /// <summary>The fields seen for a satellite, the ones with most readings first.</summary>
        public static IReadOnlyList<string> Fields(int norad) =>
            Load(norad).SelectMany(e => e.V.Keys).GroupBy(k => k).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).ToList();

        /// <summary>The readings of one field over time, oldest first.</summary>
        public static IReadOnlyList<(DateTime T, double V)> Series(int norad, string field) =>
            Load(norad).Where(e => e.V.ContainsKey(field)).OrderBy(e => e.T).Select(e => (e.T, e.V[field])).ToList();

        /// <summary>Points for a line chart: time on x from 0 to <paramref name="width"/>, value on y from <paramref name="height"/> (lowest) to 0 (highest). A flat series is drawn in the middle.</summary>
        public static IReadOnlyList<(double X, double Y)> Scale(IReadOnlyList<(DateTime T, double V)> series, double width, double height)
        {
            if (series.Count == 0) return Array.Empty<(double, double)>();
            var t0 = series[0].T; var t1 = series[^1].T; var span = (t1 - t0).TotalSeconds;
            var lo = series.Min(s => s.V); var hi = series.Max(s => s.V);
            var pts = new List<(double, double)>(series.Count);
            for (var i = 0; i < series.Count; i++)
            {
                var x = span > 0 ? (series[i].T - t0).TotalSeconds / span * width : series.Count == 1 ? width / 2 : i * width / (series.Count - 1);
                var y = hi > lo ? height - (series[i].V - lo) / (hi - lo) * height : height / 2;
                pts.Add((x, y));
            }
            return pts;
        }
    }
}
