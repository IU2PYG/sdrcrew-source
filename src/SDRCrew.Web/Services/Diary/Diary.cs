using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Diary
{
    /// <summary>What kind of thing happened. The names are stored in the files, do not rename.</summary>
    public static class DiaryKind
    {
        public const string Emergency = "emergency";   // squawk 7500/7600/7700 and similar alarms
        public const string Sonde = "sonde";           // radiosonde coming down
        public const string Satellite = "satellite";   // satellite pass
        public const string Voice = "voice";           // transcribed transmission
        public const string Ship = "ship";             // new vessel heard on AIS
        public const string Station = "station";       // new APRS station
        public const string Aircraft = "aircraft";     // new aircraft heard (ADS-B, ACARS)
        public const string Unknown = "unknown";       // a steady signal measured and looked up in the signal database
        public const string Other = "other";
        public static readonly string[] All = { Emergency, Sonde, Satellite, Voice, Aircraft, Ship, Station, Unknown, Other };

        public static string Label(string kind) => kind switch
        {
            Emergency => Loc.T("Emergenze", "Emergencies"),
            Sonde => Loc.T("Radiosonde", "Radiosondes"),
            Satellite => Loc.T("Satelliti", "Satellites"),
            Voice => Loc.T("Voce trascritta", "Transcribed voice"),
            Aircraft => Loc.T("Aerei nuovi", "New aircraft"),
            Ship => Loc.T("Navi nuove", "New vessels"),
            Station => Loc.T("Stazioni APRS nuove", "New APRS stations"),
            Unknown => Loc.T("Segnali sconosciuti", "Unknown signals"),
            _ => Loc.T("Altro", "Other"),
        };

        public static string FromTopic(string topic) =>
            topic.StartsWith("adsb/emergency") || topic.StartsWith("voice/keyword") ? Emergency : topic.StartsWith("sonde") ? Sonde : topic.StartsWith("satellite") ? Satellite : Other;
    }

    public sealed record DiaryEntry(DateTime UtcTime, string Kind, string Title, string Text, long FrequencyHz);

    /// <summary>
    /// A local diary of what the program received: emergencies, radiosondes, satellite passes, transcribed transmissions, new ships and APRS stations.
    /// One line per event, appended to %AppData%\SDRCrew\diary\yyyy-MM.jsonl; everything stays on the computer.
    /// </summary>
    public static class Diary
    {
        private static readonly object Lock = new();
        private static readonly HashSet<string> Seen = new();
        private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

        public static string Folder => Path.Combine(Rtl433SettingsStore.AppDataDir, "diary");
        public static event Action<DiaryEntry>? Added;

        public static void Add(string kind, string title, string text, long frequencyHz = 0) => Write(new DiaryEntry(DateTime.UtcNow, kind, title, text, frequencyHz));

        /// <summary>Adds the event only the first time <paramref name="key"/> is seen in this run (a new ship, a new station).</summary>
        public static void AddOnce(string key, string kind, string title, string text, long frequencyHz = 0)
        {
            lock (Lock) { if (!Seen.Add(key)) return; }
            Add(kind, title, text, frequencyHz);
        }

        private static void Write(DiaryEntry e)
        {
            lock (Lock)
            {
                try
                {
                    Directory.CreateDirectory(Folder);
                    var path = Path.Combine(Folder, e.UtcTime.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".jsonl");
                    File.AppendAllText(path, JsonSerializer.Serialize(new { t = e.UtcTime.ToString("O", CultureInfo.InvariantCulture), k = e.Kind, ti = e.Title, tx = e.Text, f = e.FrequencyHz }, Json) + "\n", new UTF8Encoding(false));
                }
                catch { /* the diary must never disturb reception */ }
            }
            try { Added?.Invoke(e); } catch { }
        }

        /// <summary>Entries from <paramref name="sinceUtc"/> on, oldest first.</summary>
        public static List<DiaryEntry> Read(DateTime sinceUtc)
        {
            var list = new List<DiaryEntry>();
            try
            {
                if (!Directory.Exists(Folder)) return list;
                foreach (var f in Directory.GetFiles(Folder, "*.jsonl").OrderBy(x => x))
                {
                    var month = Path.GetFileNameWithoutExtension(f);
                    if (DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var m) && m.AddMonths(1) <= sinceUtc) continue;
                    string[] lines; lock (Lock) { lines = File.ReadAllLines(f, Encoding.UTF8); }
                    foreach (var line in lines)
                    {
                        try
                        {
                            using var d = JsonDocument.Parse(line); var r = d.RootElement;
                            var t = DateTime.Parse(r.GetProperty("t").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
                            if (t < sinceUtc) continue;
                            list.Add(new DiaryEntry(t, r.GetProperty("k").GetString() ?? "other", r.GetProperty("ti").GetString() ?? "", r.GetProperty("tx").GetString() ?? "", r.GetProperty("f").GetInt64()));
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return list;
        }
    }

    /// <summary>Plain-rules summary of a list of diary entries (no model, no network): counts, what stands out, busiest hours.</summary>
    public static class DiarySummary
    {
        public static string Build(IReadOnlyList<DiaryEntry> entries, string periodLabel)
        {
            var sb = new StringBuilder();
            if (entries.Count == 0) return Loc.T($"{periodLabel}: nessun evento registrato. Il diario si riempie mentre le schede ricevono (emergenze, radiosonde, passaggi satellite, voce trascritta, navi e stazioni APRS nuove).",
                                                  $"{periodLabel}: no events recorded. The diary fills up while the tabs are receiving (emergencies, radiosondes, satellite passes, transcribed voice, new vessels and APRS stations).");
            sb.AppendLine(Loc.T($"{periodLabel}: {entries.Count} eventi.", $"{periodLabel}: {entries.Count} events."));

            var emerg = entries.Where(e => e.Kind == DiaryKind.Emergency).ToList();
            if (emerg.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(Loc.T($"DA GUARDARE: {emerg.Count} emergenze.", $"WORTH A LOOK: {emerg.Count} emergencies."));
                foreach (var e in emerg.Take(5)) sb.AppendLine("  • " + Stamp(e) + "  " + e.Title + (e.Text.Length > 0 ? " - " + e.Text : ""));
                if (emerg.Count > 5) sb.AppendLine(Loc.T($"  … e altre {emerg.Count - 5}.", $"  … and {emerg.Count - 5} more."));
            }

            var sondes = entries.Where(e => e.Kind == DiaryKind.Sonde).ToList();
            if (sondes.Count > 0) sb.AppendLine("\n" + Loc.T($"Radiosonde: {sondes.Count} avvisi di discesa (ultima: {sondes[^1].Title}).", $"Radiosondes: {sondes.Count} descent alerts (latest: {sondes[^1].Title})."));

            var sats = entries.Where(e => e.Kind == DiaryKind.Satellite).ToList();
            if (sats.Count > 0) sb.AppendLine(Loc.T($"Satelliti: {sats.Count} passaggi segnalati.", $"Satellites: {sats.Count} passes announced."));

            var planes = entries.Count(e => e.Kind == DiaryKind.Aircraft);
            if (planes > 0) sb.AppendLine(Loc.T($"Aerei: {planes} nuovi sentiti (ADS-B e ACARS).", $"Aircraft: {planes} new ones heard (ADS-B and ACARS)."));
            var ships = entries.Count(e => e.Kind == DiaryKind.Ship);
            if (ships > 0) sb.AppendLine(Loc.T($"Navi: {ships} nuove sentite via AIS.", $"Vessels: {ships} new ones heard on AIS."));
            var stations = entries.Count(e => e.Kind == DiaryKind.Station);
            if (stations > 0) sb.AppendLine(Loc.T($"APRS: {stations} stazioni nuove.", $"APRS: {stations} new stations."));

            var unknown = entries.Count(e => e.Kind == DiaryKind.Unknown);
            if (unknown > 0) sb.AppendLine(Loc.T($"Segnali sconosciuti: {unknown} misurati e cercati nell'archivio.", $"Unknown signals: {unknown} measured and looked up in the database."));

            var voice = entries.Where(e => e.Kind == DiaryKind.Voice).ToList();
            if (voice.Count > 0)
            {
                var freqs = voice.Where(v => v.FrequencyHz > 0).GroupBy(v => Math.Round(v.FrequencyHz / 1e3) / 1e3).OrderByDescending(g => g.Count()).Take(3)
                    .Select(g => $"{g.Key.ToString("0.000", CultureInfo.InvariantCulture)} MHz ({g.Count()})");
                sb.AppendLine(Loc.T($"Voce: {voice.Count} trasmissioni trascritte", $"Voice: {voice.Count} transcribed transmissions") + (freqs.Any() ? Loc.T("; più attive: ", "; busiest: ") + string.Join(", ", freqs) : "") + ".");
            }

            var hour = entries.GroupBy(e => e.UtcTime.ToLocalTime().Hour).OrderByDescending(g => g.Count()).First();
            sb.AppendLine("\n" + Loc.T($"Ora più movimentata: {hour.Key:00}:00-{hour.Key:00}:59 ({hour.Count()} eventi).", $"Busiest hour: {hour.Key:00}:00-{hour.Key:00}:59 ({hour.Count()} events)."));
            return sb.ToString().TrimEnd();
        }

        private static string Stamp(DiaryEntry e) => e.UtcTime.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
    }
}
