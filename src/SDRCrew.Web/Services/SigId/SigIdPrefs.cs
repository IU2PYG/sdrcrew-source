using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>
    /// What the user confirmed: «è questo» on a result raises that signal in later searches (a few points per confirmation, never more than a fixed
    /// ceiling), so the signals met often come first. Stored in %AppData%\SDRCrew\sigid-confirmed.json, local only. Also exports the saved examples.
    /// </summary>
    public static class SigIdPrefs
    {
        public const double PointsPerConfirmation = 8, MaxPoints = 40;
        private static readonly object Lock = new();
        private static Dictionary<string, int>? _counts;
        private static string PathName => Path.Combine(Rtl433SettingsStore.AppDataDir, "sigid-confirmed.json");

        private static Dictionary<string, int> Counts()
        {
            if (_counts != null) return _counts;
            try { _counts = File.Exists(PathName) ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(PathName)) ?? new() : new(); }
            catch { _counts = new(); }
            return _counts;
        }

        public static double Bonus(SigIdSignal s)
        {
            lock (Lock) return Counts().TryGetValue(s.Name, out var n) ? Math.Min(n * PointsPerConfirmation, MaxPoints) : 0;
        }

        public static int Confirmations(SigIdSignal s) { lock (Lock) return Counts().TryGetValue(s.Name, out var n) ? n : 0; }

        public static void Confirm(SigIdSignal s)
        {
            lock (Lock)
            {
                var c = Counts(); c[s.Name] = c.TryGetValue(s.Name, out var n) ? n + 1 : 1;
                try { Directory.CreateDirectory(Path.GetDirectoryName(PathName)!); File.WriteAllText(PathName, JsonSerializer.Serialize(c)); } catch { }
            }
        }

        private static string StampPath => Path.Combine(Rtl433SettingsStore.AppDataDir, "sigid-lastcheck.txt");

        /// <summary>True when the database was last checked for a new version more than <paramref name="days"/> ago (and notes the check as done now).</summary>
        public static bool DueForUpdateCheck(int days = 7)
        {
            try
            {
                var due = !File.Exists(StampPath) || (DateTime.UtcNow - File.GetLastWriteTimeUtc(StampPath)).TotalDays >= days;
                if (due) { Directory.CreateDirectory(Path.GetDirectoryName(StampPath)!); File.WriteAllText(StampPath, DateTime.UtcNow.ToString("O")); }
                return due;
            }
            catch { return false; }
        }

        public const string ContributeUrl = "https://mega.nz/filerequest/mjGvsnEFTfo";

        /// <summary>
        /// The file the user can hand in to help improve identification: for each saved example only the label, frequency, the measurements and a coarse
        /// spectrogram (48 x 128 values, see <see cref="SpectrogramSummary"/>). No IQ, no audio, no callsign, no position, no time of day. Returns how many were packed.
        /// </summary>
        public static int ExportContribution(string zipPath, string appVersion)
        {
            var names = SignalSampleStore.Names();
            if (names.Count == 0) throw new InvalidOperationException(Loc.T("Nessun esempio salvato.", "No saved examples."));
            if (File.Exists(zipPath)) File.Delete(zipPath);
            var packed = 0;
            using var z = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            foreach (var n in names)
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(SignalSampleStore.Folder, n + ".json")));
                    var r = doc.RootElement;
                    var label = r.GetProperty("label").GetString() ?? "";
                    var f = r.GetProperty("frequencyHz").GetInt64(); var c = r.GetProperty("centerHz").GetInt64();
                    var iq = File.ReadAllBytes(Path.Combine(SignalSampleStore.Folder, n + ".cu8"));
                    var m = new SignalMeasurer(f - c);
                    for (var p = 0; p + 16384 <= iq.Length; p += 16384) m.Add(iq.AsSpan(p, 16384).ToArray(), 8192);
                    var res = m.Result(); var sum = m.Summary();
                    if (sum == null) continue;
                    var utc = r.TryGetProperty("utc", out var u) && DateTime.TryParse(u.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToString("yyyy-MM-dd") : "";
                    var entry = new
                    {
                        format = "sdrcrew-contribution-1", app = appVersion, date = utc, label, frequencyHz = f,
                        measured = res == null ? null : new
                        {
                            snrDb = res.SnrDb, bandwidth99Hz = res.Bandwidth99Hz, bandwidth20dBHz = res.Bandwidth20dBHz, shape = res.Shape, peaks = res.Peaks, toneSpacingHz = res.ToneSpacingHz,
                            modulation = res.Traits?.ModulationKey, baudHz = res.Traits?.BaudHz, periodSec = res.Traits?.PeriodSec, dutyCycle = res.Traits?.DutyCycle,
                        },
                        spectrogram = new { rows = sum.Rows, cols = sum.Cols, spanHz = sum.SpanHz, rangeDb = sum.RangeDb, belowMedianDb = sum.BelowMedianDb, dataBase64 = Convert.ToBase64String(sum.Data) },
                    };
                    var e = z.CreateEntry("sample-" + (++packed).ToString("000") + ".json", CompressionLevel.Optimal);
                    using var w = new StreamWriter(e.Open(), new System.Text.UTF8Encoding(false));
                    w.Write(JsonSerializer.Serialize(entry, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch { /* an unreadable example is left out */ }
            }
            if (packed == 0) throw new InvalidOperationException(Loc.T("Gli esempi salvati sono troppo corti per essere riassunti.", "The saved examples are too short to summarise."));
            return packed;
        }

        /// <summary>Packs the saved examples (IQ + label + measurements) into one zip the user can send on purpose. Never done automatically.</summary>
        public static string ExportSamples(string zipPath)
        {
            var dir = SignalSampleStore.Folder;
            if (!Directory.Exists(dir) || SignalSampleStore.Names().Count == 0) throw new InvalidOperationException(Loc.T("Nessun esempio salvato.", "No saved examples."));
            if (File.Exists(zipPath)) File.Delete(zipPath);
            using var z = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            foreach (var f in Directory.GetFiles(dir)) z.CreateEntryFromFile(f, Path.GetFileName(f), CompressionLevel.Optimal);
            return zipPath;
        }
    }
}
