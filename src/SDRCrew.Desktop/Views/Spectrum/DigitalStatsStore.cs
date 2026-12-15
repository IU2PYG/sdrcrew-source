using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SDRCrew.Desktop.Views.Spectrum
{
    // Read-only rows for the Statistiche tab's DataGrids - one TopN list per question, per band.
    public record DigitalCountryCount(string Country, int Count);
    public record DigitalCountryDistance(string Country, double Km, string? SourceMessage)
    {
        public double Mi => Km * 0.621371;
    }

    public class DigitalBandStatsRow
    {
        public string Band { get; init; } = "";
        public List<DigitalCountryCount> TopReceived { get; init; } = new();
        public List<DigitalCountryDistance> TopFarthest { get; init; } = new();
        public List<DigitalCountryDistance> TopClosest { get; init; } = new();
    }


    // One country's tally within one band, for the Digitale "Statistiche" tab. The Farthest/Closest
    // *Message fields exist purely so an odd-looking distance can be traced back to the exact decoded
    // message that produced it - the "Più lontani/vicini" lists only ever show the top-N aggregate,
    // with no other way to find which QSO set a given record (a real gap found live: Juri spotted an
    // implausible 8000km Gibraltar entry with no way to see what caused it).
    public class DigitalCountryStat
    {
        public int Count { get; set; }
        public double? MinDistanceKm { get; set; }
        public double? MaxDistanceKm { get; set; }
        public string? FarthestMessage { get; set; }
        public string? ClosestMessage { get; set; }
    }

    public class DigitalBandStats
    {
        public Dictionary<string, DigitalCountryStat> Countries { get; set; } = new();
    }

    public class DigitalStats
    {
        // Key = band label from HamBand.Classify (e.g. "20m").
        public Dictionary<string, DigitalBandStats> Bands { get; set; } = new();
    }

    // Band-by-band "who did I decode" tallies. Since 2.0 they are rebuilt from the digital log (Infrastructure.DigitalLog: one CSV per month, written
    // at every decode), so they survive anything - closing the program, a damaged settings file - and can be recomputed at will. The old
    // digital_stats.json (the running aggregate of the versions before the log existed) is read once as the starting point and never written again.
    // "Azzera" does not delete any log: it records the moment of the reset, and only what is decoded after it counts.
    public class DigitalStatsStore
    {
        private static readonly string Path_ = System.IO.Path.Combine(
            SDRCrew.Web.Services.PlatformPaths.UserDataDir, "digital_stats.json");
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        private static readonly string ResetPath = System.IO.Path.Combine(
            SDRCrew.Web.Services.PlatformPaths.UserDataDir, "digital_stats_reset.txt");

        private readonly object _lock = new();
        private DigitalStats _stats;

        public DigitalStatsStore()
        {
            _stats = new DigitalStats();
            Rebuild();
        }

        private static DateTime? ResetMoment()
        {
            try
            {
                if (File.Exists(ResetPath) && DateTime.TryParse(File.ReadAllText(ResetPath).Trim(), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var t)) return t.ToUniversalTime();
            }
            catch { /* unreadable marker: count everything */ }
            return null;
        }

        // legacy aggregate (only when the user never pressed "Azzera") + every logged decode since the reset
        public void Rebuild()
        {
            lock (_lock)
            {
                var reset = ResetMoment();
                _stats = reset == null ? Load() : new DigitalStats();
                foreach (var e in SDRCrew.Desktop.Infrastructure.DigitalLog.Read(reset ?? DateTime.MinValue))
                    if (e.Country != null && e.Band != null) RecordInMemory(e.Band, e.Country, e.DistanceKm, e.Message);
            }
        }

        private static DigitalStats Load()
        {
            try
            {
                if (File.Exists(Path_)) return JsonSerializer.Deserialize<DigitalStats>(File.ReadAllText(Path_), Options) ?? new DigitalStats();
            }
            catch { /* corrupt file - start fresh rather than block the feature */ }
            return new DigitalStats();
        }

        // Records one decode with a resolved country in the given band. distanceKm is optional - a
        // decode's message might not have carried a grid locator, but the country/count still counts.
        // message is kept only when it sets a new farthest/closest record, purely for traceability.
        public void Record(string band, string country, double? distanceKm, string? message = null)
        {
            lock (_lock) RecordInMemory(band, country, distanceKm, message);
        }

        private void RecordInMemory(string band, string country, double? distanceKm, string? message)
        {
            {
                if (!_stats.Bands.TryGetValue(band, out var bandStats))
                    _stats.Bands[band] = bandStats = new DigitalBandStats();
                if (!bandStats.Countries.TryGetValue(country, out var stat))
                    bandStats.Countries[country] = stat = new DigitalCountryStat();

                stat.Count++;
                if (distanceKm is double km)
                {
                    if (stat.MinDistanceKm is not double min || km < min) { stat.MinDistanceKm = km; stat.ClosestMessage = message; }
                    if (stat.MaxDistanceKm is not double max || km > max) { stat.MaxDistanceKm = km; stat.FarthestMessage = message; }
                }
            }
        }

        public DigitalStats Snapshot()
        {
            lock (_lock)
            {
                // Deep-enough copy for a read-only UI snapshot - the dictionaries themselves are
                // replaced, so a concurrent Record() call can't mutate what the caller is iterating.
                var copy = new DigitalStats();
                foreach (var (band, bandStats) in _stats.Bands)
                    copy.Bands[band] = new DigitalBandStats { Countries = new Dictionary<string, DigitalCountryStat>(bandStats.Countries) };
                return copy;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _stats = new DigitalStats();
                try { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ResetPath)!); File.WriteAllText(ResetPath, DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture)); }
                catch { /* best effort */ }
            }
        }

        // Builds the Statistiche tab's rows straight from a Snapshot(): one row per band that has at
        // least one country recorded, in the usual 160m->23cm order, each with its own top-N (default
        // 5) most-received/farthest/closest countries.
        public static List<DigitalBandStatsRow> BuildRows(DigitalStats stats, int topN = 5)
        {
            var rows = new List<DigitalBandStatsRow>();
            foreach (var band in SDRCrew.Web.Models.HamBand.OrderedLabels)
            {
                if (!stats.Bands.TryGetValue(band, out var bandStats) || bandStats.Countries.Count == 0) continue;
                rows.Add(new DigitalBandStatsRow
                {
                    Band = band,
                    TopReceived = bandStats.Countries
                        .OrderByDescending(kv => kv.Value.Count)
                        .Take(topN)
                        .Select(kv => new DigitalCountryCount(kv.Key, kv.Value.Count))
                        .ToList(),
                    TopFarthest = bandStats.Countries
                        .Where(kv => kv.Value.MaxDistanceKm.HasValue)
                        .OrderByDescending(kv => kv.Value.MaxDistanceKm)
                        .Take(topN)
                        .Select(kv => new DigitalCountryDistance(kv.Key, kv.Value.MaxDistanceKm!.Value, kv.Value.FarthestMessage))
                        .ToList(),
                    TopClosest = bandStats.Countries
                        .Where(kv => kv.Value.MinDistanceKm.HasValue)
                        .OrderBy(kv => kv.Value.MinDistanceKm)
                        .Take(topN)
                        .Select(kv => new DigitalCountryDistance(kv.Key, kv.Value.MinDistanceKm!.Value, kv.Value.ClosestMessage))
                        .ToList(),
                });
            }
            return rows;
        }
    }
}
