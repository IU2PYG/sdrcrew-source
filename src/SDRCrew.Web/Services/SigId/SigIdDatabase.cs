using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>A frequency, a bandwidth or another value of a signal, with the note the wiki attaches to it (often empty).</summary>
    public sealed record SigIdValue<T>(T Value, string Note);

    /// <summary>One signal of the Signal Identification Wiki (through the Artemis-Database database).</summary>
    public sealed class SigIdSignal
    {
        public int Id { get; init; }
        public string Name { get; init; } = "";
        public string Url { get; init; } = "";
        public string Description { get; init; } = "";
        public int SinceVersion { get; init; }
        public List<SigIdValue<long>> Frequencies { get; } = new();
        public List<SigIdValue<long>> Bandwidths { get; } = new();
        public List<string> Modulations { get; } = new();
        public List<string> Modes { get; } = new();
        public List<string> Locations { get; } = new();
        public List<string> Categories { get; } = new();
        /// <summary>Id of the spectrum picture (file media/&lt;id&gt;.png), 0 if there is none.</summary>
        public int ImageDocId { get; set; }
        /// <summary>Id of the audio sample (file media/&lt;id&gt;.ogg), 0 if there is none.</summary>
        public int AudioDocId { get; set; }

        /// <summary>The first lines of the description (the wiki's SUMMARY part), as plain text.</summary>
        public string Summary => SigIdText.Summary(LocalDescription);

        /// <summary>The description in the interface language (Italian when a matching translation ships with the program, else the original English).</summary>
        public string LocalDescription => SigIdTranslation.For(Name, Description);
    }

    /// <summary>
    /// The signal list read from Artemis-Database's data.sqlite. The database is not part of SDRCrew: the user downloads it on request
    /// (<see cref="SigIdDownloader"/>) from the public release of github.com/AresValley/Artemis-Database, and the program only reads it.
    /// Data: Signal Identification Wiki (sigidwiki.com), collected by Artemis-Database (AresValley).
    /// </summary>
    public sealed class SigIdDatabase
    {
        public static string Folder => Path.Combine(Rtl433SettingsStore.AppDataDir, "sigid");
        public static string SqlitePath(string folder) => Path.Combine(folder, "data.sqlite");

        public int Version { get; private set; }
        public string Date { get; private set; } = "";
        public IReadOnlyList<SigIdSignal> Signals { get; private set; } = Array.Empty<SigIdSignal>();
        public IReadOnlyList<string> Categories { get; private set; } = Array.Empty<string>();
        public IReadOnlyList<string> ModulationNames { get; private set; } = Array.Empty<string>();
        public IReadOnlyList<string> ModeNames { get; private set; } = Array.Empty<string>();
        public IReadOnlyList<string> LocationNames { get; private set; } = Array.Empty<string>();
        public string MediaFolder { get; private set; } = "";

        /// <summary>The folder of the installed database (the highest version), or null if none was downloaded.</summary>
        public static string? InstalledFolder()
        {
            try
            {
                if (!Directory.Exists(Folder)) return null;
                return Directory.GetDirectories(Folder, "v*")
                    .Select(d => (d, v: int.TryParse(Path.GetFileName(d).AsSpan(1), out var n) ? n : -1))
                    .Where(x => x.v >= 0 && File.Exists(SqlitePath(x.d)))
                    .OrderByDescending(x => x.v).Select(x => x.d).FirstOrDefault();
            }
            catch { return null; }
        }

        /// <summary>A database built from signals in memory (self-test).</summary>
        public static SigIdDatabase FromSignals(IEnumerable<SigIdSignal> signals) => new() { Signals = signals.ToList() };

        public static SigIdDatabase Load(string folder)
        {
            var db = new SigIdDatabase { MediaFolder = Path.Combine(folder, "media") };
            using var sql = new SqliteReader(SqlitePath(folder));
            var info = sql.Query("select VERSION, DATE from info").FirstOrDefault();
            if (info != null) { db.Version = (int)(long)(info[0] ?? 0L); db.Date = (string?)info[1] ?? ""; }

            var byId = new Dictionary<int, SigIdSignal>();
            foreach (var r in sql.Query("select SIG_ID, NAME, URL, DESCRIPTION, SINCE_VERSION from signals order by NAME collate nocase"))
            {
                var s = new SigIdSignal { Id = (int)(long)r[0]!, Name = (string?)r[1] ?? "", Url = (string?)r[2] ?? "", Description = (string?)r[3] ?? "", SinceVersion = (int)(long)(r[4] ?? 0L) };
                byId[s.Id] = s;
            }
            foreach (var r in sql.Query("select SIG_ID, VALUE, DESCRIPTION from frequency order by VALUE"))
                if (byId.TryGetValue((int)(long)r[0]!, out var s) && r[1] is long v) s.Frequencies.Add(new(v, (string?)r[2] ?? ""));
            foreach (var r in sql.Query("select SIG_ID, VALUE, DESCRIPTION from bandwidth order by VALUE"))
                if (byId.TryGetValue((int)(long)r[0]!, out var s) && r[1] is long v) s.Bandwidths.Add(new(v, (string?)r[2] ?? ""));
            foreach (var r in sql.Query("select SIG_ID, VALUE from modulation"))
                if (byId.TryGetValue((int)(long)r[0]!, out var s) && r[1] is string v && v.Length > 0 && !s.Modulations.Contains(v)) s.Modulations.Add(v);
            foreach (var r in sql.Query("select SIG_ID, VALUE from mode"))
                if (byId.TryGetValue((int)(long)r[0]!, out var s) && r[1] is string v && v.Length > 0 && !s.Modes.Contains(v)) s.Modes.Add(v);
            foreach (var r in sql.Query("select SIG_ID, VALUE from location"))
                if (byId.TryGetValue((int)(long)r[0]!, out var s) && r[1] is string v && v.Length > 0 && !s.Locations.Contains(v)) s.Locations.Add(v);
            foreach (var r in sql.Query("select c.SIG_ID, l.VALUE from category c join categorylabel l on l.CLB_ID = c.CLB_ID"))
                if (byId.TryGetValue((int)(long)r[0]!, out var s) && r[1] is string v && !s.Categories.Contains(v)) s.Categories.Add(v);
            // media: the file is media/<DOC_ID>.png or .ogg; the first picture / audio of a signal is the one the wiki shows ("Main")
            foreach (var r in sql.Query("select DOC_ID, SIG_ID, TYPE from documents order by DOC_ID"))
            {
                if (!byId.TryGetValue((int)(long)r[1]!, out var s)) continue;
                var id = (int)(long)r[0]!; var type = (string?)r[2];
                if (type == "Image" && s.ImageDocId == 0) s.ImageDocId = id;
                else if (type == "Audio" && s.AudioDocId == 0) s.AudioDocId = id;
            }

            db.Signals = byId.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
            db.Categories = db.Signals.SelectMany(s => s.Categories).Distinct().OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            db.ModulationNames = db.Signals.SelectMany(s => s.Modulations).Distinct().OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            db.ModeNames = db.Signals.SelectMany(s => s.Modes).Distinct().OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            db.LocationNames = db.Signals.SelectMany(s => s.Locations).Distinct().OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            return db;
        }

        public string? ImagePath(SigIdSignal s) => s.ImageDocId > 0 ? ExistingMedia(s.ImageDocId + ".png") : null;
        public string? AudioPath(SigIdSignal s) => s.AudioDocId > 0 ? ExistingMedia(s.AudioDocId + ".ogg") : null;
        private string? ExistingMedia(string file) { var p = Path.Combine(MediaFolder, file); return File.Exists(p) ? p : null; }
    }

    /// <summary>What the user is looking for. Empty fields do not filter.</summary>
    public sealed class SigIdQuery
    {
        /// <summary>Frequency in Hz (0 = any).</summary>
        public double FrequencyHz { get; set; }
        /// <summary>Tolerance around the frequency, as a fraction of it plus a floor (see <see cref="SigIdSearch"/>).</summary>
        public double FrequencyToleranceHz { get; set; }
        /// <summary>Bandwidth in Hz (0 = any).</summary>
        public double BandwidthHz { get; set; }
        /// <summary>Relative tolerance of the bandwidth: 0.5 = from half to one and a half times.</summary>
        public double BandwidthTolerance { get; set; } = 0.5;
        public string Text { get; set; } = "";
        public string? Category { get; set; }
        public string? Modulation { get; set; }
        public string? Mode { get; set; }
        public string? Location { get; set; }
        /// <summary>What the signal measurement found (symbol rate, kind of modulation, keying): only changes the order of the hits, never excludes one.</summary>
        public SignalTraits? Traits { get; set; }
        /// <summary>The classifier's guesses (family and probability): a signal whose modulation fits a likely family rises in the list.</summary>
        public ClassGuess[]? Guesses { get; set; }
        /// <summary>The measurement itself, to compare with the waterfall picture of each candidate (number of lines, steady or keyed).</summary>
        public SignalMeasurement? Measurement { get; set; }
    }

    public sealed record SigIdHit(SigIdSignal Signal, double Score, string Why);

    public static class SigIdSearch
    {
        /// <summary>
        /// Signals that could match the query, best first. Frequency: a signal matches if one of its frequencies is within the tolerance (the closest wins);
        /// a signal with no frequency listed never matches a frequency search. Bandwidth: any of its bandwidths within the relative tolerance.
        /// The score favours the closest frequency and bandwidth, then name matches.
        /// </summary>
        public static List<SigIdHit> Run(SigIdDatabase db, SigIdQuery q)
        {
            var hits = new List<SigIdHit>();
            var words = q.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var s in db.Signals)
            {
                if (q.Category != null && !s.Categories.Contains(q.Category)) continue;
                if (q.Modulation != null && !s.Modulations.Contains(q.Modulation)) continue;
                if (q.Mode != null && !s.Modes.Contains(q.Mode)) continue;
                if (q.Location != null && !s.Locations.Contains(q.Location)) continue;
                var score = 0.0; var why = new List<string>();

                if (q.FrequencyHz > 0)
                {
                    long best = -1; var bestDiff = double.MaxValue;
                    foreach (var f in s.Frequencies)
                    {
                        var d = Math.Abs(f.Value - q.FrequencyHz);
                        if (d < bestDiff) { bestDiff = d; best = f.Value; }
                    }
                    if (best < 0 || bestDiff > q.FrequencyToleranceHz) continue;
                    score += 100 - 50 * (q.FrequencyToleranceHz > 0 ? bestDiff / q.FrequencyToleranceHz : 0);
                    why.Add(FormatHz(best));
                }
                if (q.BandwidthHz > 0)
                {
                    var lo = q.BandwidthHz * (1 - q.BandwidthTolerance); var hi = q.BandwidthHz * (1 + q.BandwidthTolerance);
                    var near = s.Bandwidths.Where(b => b.Value >= lo && b.Value <= hi).Select(b => b.Value).DefaultIfEmpty(-1).MinBy(v => v < 0 ? double.MaxValue : Math.Abs(v - q.BandwidthHz));
                    if (near < 0) continue;
                    score += 60 - 40 * Math.Abs(near - q.BandwidthHz) / Math.Max(1, q.BandwidthHz * q.BandwidthTolerance);
                    why.Add(FormatHz(near));
                }
                if (words.Length > 0)
                {
                    var name = s.Name; var all = true; var inName = 0;
                    foreach (var w in words)
                    {
                        if (name.Contains(w, StringComparison.OrdinalIgnoreCase)) inName++;
                        else if (!s.Description.Contains(w, StringComparison.OrdinalIgnoreCase)) { all = false; break; }
                    }
                    if (!all) continue;
                    score += 20 + 10 * inName;
                }
                if (q.Traits != null)
                {
                    if (ModulationMatches(s, q.Traits.ModulationKey)) { score += 25; why.Add(q.Traits.Modulation.Split(' ', '(')[0].Trim()); }
                    if (q.Traits.BaudHz > 0)
                    {
                        var match = BaudRates(s).FirstOrDefault(b => Math.Abs(b - q.Traits.BaudHz) / b < 0.06);
                        if (match > 0) { score += 40; why.Add(match.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " baud"); }
                    }
                }
                if (q.Guesses != null)
                    foreach (var g in q.Guesses.Where(g => g.Probability >= 0.15))
                        if (SignalClasses.DatabaseWords(g.Key).Any(w => s.Modulations.Any(m => m.Contains(w, StringComparison.OrdinalIgnoreCase))))
                        { score += 35 * g.Probability; why.Add(SignalClasses.Name(g.Key).Split(' ', '(')[0]); break; }
                if (q.Measurement is { Traits: { } mt } mm && db.ImagePath(s) is { } img && SpectrumImage.Profile(img) is { } sp)
                {
                    var lineGap = Math.Abs(sp.Lines - Math.Min(mm.Peaks, 8));
                    if (lineGap <= 1) { score += 8; why.Add(Loc.T("righe come nello spettro", "lines like the picture")); }
                    var measuredKeyed = mt.ModulationKey == "ook" || mt.EnvelopeCv > 0.7; var pictureKeyed = sp.TimeVariation > 0.7;
                    if (measuredKeyed == pictureKeyed) score += 8; else score -= 4;
                }
                var conf = SigIdPrefs.Bonus(s); if (conf > 0) { score += conf; why.Add("✓"); }
                hits.Add(new SigIdHit(s, score, string.Join(" · ", why)));
            }
            return hits.OrderByDescending(h => h.Score).ThenBy(h => h.Signal.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static readonly Dictionary<string, string[]> ModulationWords = new()
        {
            ["fsk"] = new[] { "FSK", "RTTY", "MFSK" },
            ["fm"] = new[] { "FM", "GMSK", "GFSK", "FSK" },
            ["ook"] = new[] { "OOK", "ASK", "CW", "PULSE" },
            ["carrier"] = new[] { "CW", "CARRIER", "UNMODULATED" },
            ["am"] = new[] { "AM", "SSB", "USB", "LSB", "DSB", "PSK", "QAM" },
            ["ofdm"] = new[] { "OFDM", "COFDM", "QAM", "QPSK" },
        };

        private static bool ModulationMatches(SigIdSignal s, string key)
        {
            if (!ModulationWords.TryGetValue(key, out var words)) return false;
            foreach (var m in s.Modulations)
                foreach (var w in words)
                    if (m.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static readonly System.Text.RegularExpressions.Regex BaudRx = new(@"(\d+(?:[.,]\d+)?)\s*(?:baud|bd|bps|symbols?/s)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
        private static readonly Dictionary<int, double[]> BaudCache = new();

        /// <summary>Symbol rates the wiki text of a signal mentions ("1200 baud", "45.45 Bd").</summary>
        public static double[] BaudRates(SigIdSignal s)
        {
            lock (BaudCache)
            {
                if (BaudCache.TryGetValue(s.Id, out var c)) return c;
                var list = new List<double>();
                foreach (System.Text.RegularExpressions.Match m in BaudRx.Matches(s.Name + " " + s.Description))
                    if (double.TryParse(m.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= 10 && v <= 20000) list.Add(v);
                return BaudCache[s.Id] = list.Distinct().ToArray();
            }
        }

        public static string FormatHz(double hz) =>
            hz >= 1e9 ? (hz / 1e9).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) + " GHz"
            : hz >= 1e6 ? (hz / 1e6).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) + " MHz"
            : hz >= 1e3 ? (hz / 1e3).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " kHz"
            : hz.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " Hz";
    }

    /// <summary>The wiki descriptions are small Markdown texts ("### SUMMARY ... ### DETAILS ..."): plain-text helpers.</summary>
    public static class SigIdText
    {
        public static string Summary(string md)
        {
            var i = md.IndexOf("### SUMMARY", StringComparison.OrdinalIgnoreCase);
            var rest = i >= 0 ? md[(i + 11)..] : md;
            var j = rest.IndexOf("###", StringComparison.Ordinal);
            if (j >= 0) rest = rest[..j];
            return Plain(rest).Trim();
        }

        /// <summary>Markdown to readable plain text: headings in capitals, links reduced to their text, emphasis marks removed.</summary>
        public static string Plain(string md)
        {
            var lines = new List<string>();
            foreach (var raw in md.Replace("\r", "").Split('\n'))
            {
                var l = raw;
                if (l.StartsWith("###"))
                {
                    l = l.TrimStart('#').Trim().ToUpperInvariant();
                    if (Loc.Italian) l = l switch { "SUMMARY" => "RIEPILOGO", "DETAILS" => "DETTAGLI", _ => l };
                    else if (Loc.Code != "en") l = Loc.Translate(Loc.Code, l);   // "SUMMARY" / "DETAILS" through the translation table
                }
                else if (l.StartsWith("#REDIRECT", StringComparison.OrdinalIgnoreCase)) l = "→ " + l[9..].Trim();
                l = System.Text.RegularExpressions.Regex.Replace(l, @"!\[[^\]]*\]\([^)]*\)", "");
                l = System.Text.RegularExpressions.Regex.Replace(l, @"\[([^\]]*)\]\([^)]*\)", "$1");
                l = l.Replace("**", "").Replace("__", "").Replace("`", "");
                if (l.StartsWith("* ")) l = "• " + l[2..];
                lines.Add(l.TrimEnd());
            }
            var text = string.Join("\n", lines);
            return System.Text.RegularExpressions.Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
        }
    }
}
