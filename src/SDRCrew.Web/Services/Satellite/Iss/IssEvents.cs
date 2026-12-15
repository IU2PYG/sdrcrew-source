using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Satellite.Iss
{
    public enum IssEventKind { SchoolContact, Sstv, HamTv, Other }
    public enum IssEventStatus { Scheduled, Live, Completed, Cancelled }

    /// <summary>
    /// One ISS amateur-radio event (an ARISS school contact, an SSTV series, a Ham TV session). Times are UTC. Nothing is invented: every field comes from the public ARISS calendar or from
    /// the AMSAT contact schedule, and what a source does not say stays empty. "Completed" only means that the time has passed; the outcome is known only when AMSAT reports it.
    /// </summary>
    public sealed class IssEvent
    {
        public string Id { get; set; } = ""; public DateTime StartUtc { get; set; } public DateTime EndUtc { get; set; } public IssEventKind Kind { get; set; }
        public string Title { get; set; } = ""; public string IssCallsign { get; set; } = ""; public string Crew { get; set; } = ""; public string Place { get; set; } = ""; public string Telebridge { get; set; } = "";
        public string FreqText { get; set; } = ""; public double? Mhz { get; set; } public string Mode { get; set; } = ""; public string Description { get; set; } = ""; public string Language { get; set; } = "";
        public string Webstream { get; set; } = ""; public string Elevation { get; set; } = ""; public string Outcome { get; set; } = ""; public string Mentor { get; set; } = ""; public string Sources { get; set; } = "";
        public bool Cancelled { get; set; }

        public IssEventStatus StatusAt(DateTime nowUtc) => Cancelled ? IssEventStatus.Cancelled : nowUtc < StartUtc ? IssEventStatus.Scheduled : nowUtc <= EndUtc ? IssEventStatus.Live : IssEventStatus.Completed;
        [JsonIgnore] public TimeSpan Duration => EndUtc - StartUtc;
    }

    /// <summary>Reads the two public sources: the ARISS "Scheduled Contacts" Google calendar (ICS) and the AMSAT plain-text contact schedule.</summary>
    public static class IssEventParser
    {
        private static readonly Regex Zero = new(@"\b([A-Z0-9]{1,3})[ØøÓ]([A-Z0-9]{2,})\b", RegexOptions.Compiled);
        private static string Callsigns(string s) => Zero.Replace(s, "${1}0${2}");        // the calendar writes the zero of RS0ISS as a slashed O

        private static string Unescape(string v) => v.Replace("\\n", "\n").Replace("\\N", "\n").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\");

        private static DateTime? Date(string v, string? tzid = null)
        {
            v = v.Trim();
            if (!string.IsNullOrEmpty(tzid) && !v.EndsWith("Z") && v.Length >= 15 && DateTime.TryParseExact(v, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            {
                try { var tz = TimeZoneInfo.FindSystemTimeZoneById(tzid); return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), tz); }
                catch (Exception) { /* unknown zone or a time that does not exist (DST gap): fall back to reading it as UTC */ }
            }
            if (DateTime.TryParseExact(v, new[] { "yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd'T'HHmmss", "yyyyMMdd" }, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)) return d;
            return null;
        }

        public static string HtmlToText(string html)
        {
            var s = Regex.Replace(html, @"<(br|/p|/div|/li|/h\d)[^>]*>", "\n", RegexOptions.IgnoreCase); s = Regex.Replace(s, @"<[^>]+>", "");
            s = WebUtility.HtmlDecode(s).Replace('\u00a0', ' '); s = Regex.Replace(s, @"[ \t]+", " "); s = Regex.Replace(s, @"\s*\n\s*", "\n"); return s.Trim();
        }

        /// <summary>Events of an ICS file that overlap [fromUtc, toUtc].</summary>
        public static List<IssEvent> ParseIcs(string ics, DateTime fromUtc, DateTime toUtc)
        {
            var list = new List<IssEvent>(); var text = ics.Replace("\r\n", "\n").Replace("\n ", "").Replace("\n\t", "");
            Dictionary<string, string>? cur = null;
            foreach (var line in text.Split('\n'))
            {
                if (line == "BEGIN:VEVENT") { cur = new(); continue; }
                if (line == "END:VEVENT") { if (cur != null && ToEvent(cur, fromUtc, toUtc) is { } e) list.Add(e); cur = null; continue; }
                if (cur == null) continue; var colon = line.IndexOf(':'); if (colon <= 0) continue;
                var name = line.Substring(0, colon); var semi = name.IndexOf(';'); if (semi > 0) name = name.Substring(0, semi);
                cur.TryAdd(name.ToUpperInvariant(), line.Substring(colon + 1));
                // a time with its own zone (DTSTART;TZID=Europe/Rome:...) is kept with the zone, to be converted to UTC later
                var tz = semi > 0 ? Regex.Match(line.Substring(semi, colon - semi), @"TZID=(?<z>[^;:]+)") : Match.Empty; if (tz.Success) cur.TryAdd(name.ToUpperInvariant() + "@TZID", tz.Groups["z"].Value.Trim('"'));
            }
            return list.OrderBy(e => e.StartUtc).ToList();
        }

        private static IssEvent? ToEvent(Dictionary<string, string> f, DateTime fromUtc, DateTime toUtc)
        {
            if (!f.TryGetValue("DTSTART", out var ds) || Date(ds, f.GetValueOrDefault("DTSTART@TZID")) is not { } start) return null;
            var end = f.TryGetValue("DTEND", out var de) && Date(de, f.GetValueOrDefault("DTEND@TZID") ?? f.GetValueOrDefault("DTSTART@TZID")) is { } d2 ? d2 : start.AddMinutes(10);
            if (end < fromUtc || start > toUtc) return null;
            var summary = Callsigns(Unescape(f.GetValueOrDefault("SUMMARY", ""))).Trim(); var location = Unescape(f.GetValueOrDefault("LOCATION", "")).Trim();
            var rawDesc = Unescape(f.GetValueOrDefault("DESCRIPTION", "")); var plain = HtmlToText(rawDesc);
            var e = new IssEvent { Id = f.GetValueOrDefault("UID", summary + start.Ticks), StartUtc = start, EndUtc = end, Sources = "ARISS", Cancelled = f.GetValueOrDefault("STATUS", "").Trim().Equals("CANCELLED", StringComparison.OrdinalIgnoreCase) };
            var upper = summary.ToUpperInvariant();
            e.Kind = upper.Contains("SSTV") ? IssEventKind.Sstv : upper.Contains("HAMTV") || upper.Contains("HAM TV") || upper.Contains("HAM VIDEO") ? IssEventKind.HamTv : summary.Contains('(') ? IssEventKind.SchoolContact : IssEventKind.Other;
            var m = Regex.Match(summary, @"^(?<call>[A-Z0-9/]{3,10})\s*(?:\((?<crew>[^)]*)\))?\s*(?:-\s*(?<deg>\d+)\s*deg\s*)?(?:-\s*)?(?:\(TB\)\s*(?<tb>[A-Z0-9/]+)\s*)?(?:\((?<place>[^)]*)\))?");
            if (m.Success) { e.IssCallsign = m.Groups["call"].Value; e.Crew = m.Groups["crew"].Value.Trim(); e.Elevation = m.Groups["deg"].Value; e.Telebridge = m.Groups["tb"].Value; }
            e.Place = location; if (string.IsNullOrEmpty(e.Place) && m.Success) e.Place = m.Groups["place"].Value;
            e.Title = e.Kind == IssEventKind.SchoolContact ? (location.Length > 0 ? location.Split(',')[0].Trim() : summary) : summary;
            // the description is HTML written by hand: the frequency, language and stream are read when they are there
            var rx = Regex.Match(plain, @"RX:\s*(?<t>[^\n]*)"); if (rx.Success) { e.FreqText = Regex.Replace(rx.Groups["t"].Value.Split(" - ")[0], @"\s+", " ").Trim(); }
            var mhz = Regex.Match(e.Kind == IssEventKind.Sstv ? plain : e.FreqText, @"(?<f>\d{2,4}\.\d{1,3})\s*MHz"); if (mhz.Success && double.TryParse(mhz.Groups["f"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var mh)) { e.Mhz = mh; if (e.FreqText.Length == 0) e.FreqText = mh.ToString("0.000", CultureInfo.InvariantCulture) + " MHz"; }
            var mode = Regex.Match(plain, @"Robot\s?36|PD\s?120|PD\s?90|Scottie\s?\w*|Martin\s?\w*", RegexOptions.IgnoreCase); e.Mode = mode.Success ? mode.Value : e.Kind == IssEventKind.SchoolContact ? "FM" : e.Kind == IssEventKind.Sstv ? "SSTV" : "";
            var lang = Regex.Match(plain, @"[Ll]anguage:\s*(?<l>[A-Za-zÀ-ÿ]+)"); if (lang.Success) e.Language = lang.Groups["l"].Value;
            var link = Regex.Match(rawDesc, "href=\"(?<u>https?://[^\"]+)\""); if (link.Success) e.Webstream = link.Groups["u"].Value;
            var si = plain.IndexOf("School Information:", StringComparison.OrdinalIgnoreCase);
            var body = si >= 0 ? plain.Substring(si + "School Information:".Length) : string.Join("\n", plain.Split('\n').Where(l => !Regex.IsMatch(l.TrimStart(), @"^(AOS|RX|webstream|language)\b", RegexOptions.IgnoreCase)));
            body = Regex.Replace(body, @"\s*\n\s*", " ").Trim();
            if (e.Kind == IssEventKind.Sstv) { var ser = Regex.Match(plain, @"Series\s+(?<n>\d+)"); if (ser.Success) e.Title = "SSTV - Series " + ser.Groups["n"].Value; }
            e.Description = body.Length > 420 ? body.Substring(0, 420).TrimEnd() + "…" : body;
            return e;
        }

        /// <summary>One contact as listed in the AMSAT text.</summary>
        public sealed record AmsatBlock(string School, string Telebridge, string IssCallsign, string FreqText, string Crew, string Mentor, DateTime? Utc, string Outcome, string Elevation, string Livestream, bool Cancelled);

        public static (DateTime? AsOfUtc, List<AmsatBlock> Blocks) ParseAmsat(string txt)
        {
            txt = txt.TrimStart('\uFEFF').Replace("\r\n", "\n"); DateTime? asOf = null;
            var first = Regex.Match(txt, @"as of (\d{4}-\d{2}-\d{2}) (\d{2}:\d{2}) UTC"); if (first.Success) asOf = DateTime.SpecifyKind(DateTime.ParseExact(first.Groups[1].Value + " " + first.Groups[2].Value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), DateTimeKind.Utc);
            var blocks = new List<AmsatBlock>(); var start = txt.IndexOf("Quick list", StringComparison.OrdinalIgnoreCase); if (start < 0) start = 0;
            var stop = txt.IndexOf("#####", start, StringComparison.Ordinal); var region = stop > 0 ? txt.Substring(start, stop - start) : txt.Substring(start);
            foreach (var raw in Regex.Split(region, @"\n\s*\n"))
            {
                var b = Callsigns(raw.Trim()); if (!b.Contains("callsign is presently scheduled", StringComparison.OrdinalIgnoreCase)) continue;
                var lines = b.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList(); var head = lines[0];
                var tb = Regex.Match(head, @"(?:multi-point )?telebridge via (?<t>\S+)"); var school = Regex.Replace(head, @",?\s*(multi-point )?(telebridge|direct) via \S+\s*$", "").Trim();
                string Grab(string pat) { var mm = Regex.Match(b, pat, RegexOptions.IgnoreCase); return mm.Success ? mm.Groups[1].Value.Trim() : ""; }
                var call = Grab(@"callsign is presently scheduled to be\s+(\S+)"); var freq = Grab(@"downlink frequency is presently scheduled to be\s+(?:to be\s+)?(?:on the\s+)?([^\n(]+?)\s*(?:\(|\n|$)");
                var crew = Grab(@"scheduled crewmember is\s+([^\n]+)"); var mentor = Grab(@"ARISS mentor is\s+(\S+)");
                var when = Regex.Match(b, @"Contact (?<k>is go for|was successful|was not successful|was cancelled|is cancelled)[:\s]+\w{3} (?<d>\d{4}-\d{2}-\d{2}) (?<t>\d{2}:\d{2}(?::\d{2})?) UTC(?: (?<deg>\d+) deg)?", RegexOptions.IgnoreCase);
                DateTime? utc = null; var outcome = ""; var deg = ""; var cancelled = b.Contains("cancel", StringComparison.OrdinalIgnoreCase) && !b.Contains("was successful", StringComparison.OrdinalIgnoreCase);
                if (when.Success)
                {
                    var t = when.Groups["t"].Value; if (t.Length == 5) t += ":00";
                    if (DateTime.TryParseExact(when.Groups["d"].Value + " " + t, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)) utc = d;
                    deg = when.Groups["deg"].Value; var k = when.Groups["k"].Value.ToLowerInvariant(); outcome = k.Contains("was successful") ? "successful" : k.Contains("not successful") ? "unsuccessful" : "";
                }
                var live = Regex.Match(b, @"https?://\S+"); blocks.Add(new AmsatBlock(school, tb.Success ? tb.Groups["t"].Value : "", call, freq, crew, mentor, utc, outcome, deg, live.Success ? live.Value.TrimEnd('.', ',') : "", cancelled));
            }
            return (asOf, blocks);
        }

        /// <summary>Adds what the AMSAT text knows (mentor, outcome, elevation, stream) to the calendar events it matches by time (within 10 minutes), and the contacts the calendar lacks.</summary>
        public static List<IssEvent> Merge(List<IssEvent> ics, IReadOnlyList<AmsatBlock> amsat)
        {
            foreach (var a in amsat)
            {
                if (a.Utc == null) continue;
                var hit = ics.FirstOrDefault(e => e.Kind == IssEventKind.SchoolContact && Math.Abs((e.StartUtc - a.Utc.Value).TotalMinutes) <= 10);
                if (hit != null)
                {
                    hit.Sources = "ARISS + AMSAT"; if (hit.Mentor.Length == 0) hit.Mentor = a.Mentor; if (a.Outcome.Length > 0) hit.Outcome = a.Outcome; if (hit.Elevation.Length == 0) hit.Elevation = a.Elevation;
                    if (hit.Webstream.Length == 0) hit.Webstream = a.Livestream; if (hit.Telebridge.Length == 0) hit.Telebridge = a.Telebridge; if (a.Cancelled) hit.Cancelled = true;
                    if ((hit.IssCallsign.Length == 0 || hit.IssCallsign == "TBD") && a.IssCallsign.Length > 0 && a.IssCallsign != "TBD") hit.IssCallsign = a.IssCallsign;
                }
                else
                {
                    var e = new IssEvent
                    {
                        Id = "amsat-" + a.Utc.Value.Ticks, StartUtc = a.Utc.Value, EndUtc = a.Utc.Value.AddMinutes(10), Kind = IssEventKind.SchoolContact, Title = a.School.Split(',')[0].Trim(), Place = a.School, IssCallsign = a.IssCallsign,
                        Crew = a.Crew, Telebridge = a.Telebridge, FreqText = a.FreqText, Mode = "FM", Mentor = a.Mentor, Outcome = a.Outcome, Elevation = a.Elevation, Webstream = a.Livestream, Sources = "AMSAT", Cancelled = a.Cancelled,
                    };
                    var mh = Regex.Match(a.FreqText, @"(\d{2,4}\.\d{1,3})"); if (mh.Success && double.TryParse(mh.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) e.Mhz = f;
                    ics.Add(e);
                }
            }
            return ics.OrderBy(e => e.StartUtc).ToList();
        }
    }

    public sealed record IssCalendarResult(IReadOnlyList<IssEvent> Events, DateTime? FetchedUtc, IssStatus Status, string Message);

    /// <summary>
    /// The ISS event calendar: downloads the public ARISS calendar (ICS) and the AMSAT schedule like a calendar program would (at most every 6 hours, 15 minutes after a failure, a manual refresh
    /// at most every 5 minutes, an honest user agent), keeps a copy on disk and serves it when the network fails. Without a copy and without network it says so; it never makes events up.
    /// </summary>
    public static class IssCalendarService
    {
        public const string IcsUrl = "https://calendar.google.com/calendar/ical/39fpkdtnqhma60vk5nd0ndur4o%40group.calendar.google.com/public/basic.ics";
        public const string AmsatUrl = "https://www.amsat.org/amsat/ariss/news/arissnews.txt";
        private static readonly TimeSpan Fresh = TimeSpan.FromHours(6), RetryAfterFailure = TimeSpan.FromMinutes(15), ManualMin = TimeSpan.FromMinutes(5);
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private sealed class Cache { public DateTime FetchedUtc { get; set; } public DateTime LastAttemptUtc { get; set; } public bool IcsOk { get; set; } public bool AmsatOk { get; set; } public List<IssEvent> Events { get; set; } = new(); }
        private static string CachePath => Path.Combine(Rtl433SettingsStore.AppDataDir, "iss_events_cache.json");

        private static Cache? ReadCache() { try { return File.Exists(CachePath) ? JsonSerializer.Deserialize<Cache>(File.ReadAllText(CachePath)) : null; } catch (Exception) { return null; } }
        private static void WriteCache(Cache c) { try { Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!); File.WriteAllText(CachePath, JsonSerializer.Serialize(c)); } catch (Exception) { } }

        /// <summary>Events from the copy on disk only (no network): for alerts and for the first drawing of the tab.</summary>
        public static IssCalendarResult FromCache()
        {
            var c = ReadCache(); if (c == null) return new(Array.Empty<IssEvent>(), null, IssStatus.Unavailable, Loc.T("Calendario non ancora scaricato.", "Calendar not downloaded yet."));
            return new(c.Events, c.FetchedUtc, IssStatus.Cached, Loc.T("Copia salvata.", "Saved copy."));
        }

        public static async Task<IssCalendarResult> LoadAsync(bool manual = false)
        {
            await Gate.WaitAsync();
            try
            {
                var cache = ReadCache(); var now = DateTime.UtcNow;
                var wait = manual ? ManualMin : cache != null && cache.IcsOk ? Fresh : RetryAfterFailure;
                if (cache != null && now - (cache.IcsOk || cache.AmsatOk ? cache.FetchedUtc : cache.LastAttemptUtc) < wait && (cache.IcsOk || cache.AmsatOk))
                    return new(cache.Events, cache.FetchedUtc, IssStatus.Updated, Loc.T("Aggiornato di recente: non riscarico per non appesantire le fonti.", "Recently updated: not downloading again, to spare the sources."));
                if (cache != null && now - cache.LastAttemptUtc < (manual ? ManualMin : RetryAfterFailure) && !(cache.IcsOk || cache.AmsatOk))
                    return new(cache.Events, cache.FetchedUtc == default ? null : cache.FetchedUtc, cache.Events.Count > 0 ? IssStatus.Cached : IssStatus.Unavailable, Loc.T("Ultimo tentativo fallito da poco: riprovo più tardi.", "The last attempt failed a moment ago: will retry later."));

                using var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(8) }) { Timeout = TimeSpan.FromSeconds(25) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew-ISS-calendar/1.0 (read-only calendar reader; a few requests per day)");
                async Task<string?> Get(string url) { try { using var r = await http.GetAsync(url); if (!r.IsSuccessStatusCode) return null; return Encoding.UTF8.GetString(await r.Content.ReadAsByteArrayAsync()); } catch (Exception) { return null; } }
                var icsTask = Get(IcsUrl); var txtTask = Get(AmsatUrl); var icsText = await icsTask; var amsatText = await txtTask;
                var from = now.AddDays(-60); var to = now.AddDays(200);
                List<IssEvent>? ics = icsText != null && icsText.Contains("BEGIN:VCALENDAR") ? IssEventParser.ParseIcs(icsText, from, to) : null;
                var amsat = amsatText != null ? IssEventParser.ParseAmsat(amsatText).Blocks : null;
                if (ics == null && amsat == null)
                {
                    var c0 = cache ?? new Cache(); c0.LastAttemptUtc = now; c0.IcsOk = false; c0.AmsatOk = false; if (cache != null) WriteCache(c0);
                    return new(c0.Events, cache?.FetchedUtc, c0.Events.Count > 0 ? IssStatus.Cached : IssStatus.Unavailable,
                        c0.Events.Count > 0 ? Loc.T("Fonti non raggiungibili: mostro l'ultima copia salvata.", "Sources not reachable: showing the last saved copy.") : Loc.T("Calendario non disponibile: fonti non raggiungibili e nessuna copia salvata.", "Calendar not available: sources not reachable and no saved copy."));
                }
                var events = IssEventParser.Merge(ics ?? new List<IssEvent>(), amsat ?? new());
                var c1 = new Cache { FetchedUtc = now, LastAttemptUtc = now, IcsOk = ics != null, AmsatOk = amsat != null, Events = events }; WriteCache(c1);
                var msg = ics != null && amsat != null ? Loc.T("Calendario ARISS e programma AMSAT scaricati.", "ARISS calendar and AMSAT schedule downloaded.")
                    : ics != null ? Loc.T("Calendario ARISS scaricato; il programma AMSAT non era raggiungibile (mancano esiti e dettagli).", "ARISS calendar downloaded; the AMSAT schedule was not reachable (outcomes and details missing).")
                    : Loc.T("Solo il programma AMSAT era raggiungibile: il calendario ARISS (serie SSTV, eventi lontani) può mancare.", "Only the AMSAT schedule was reachable: the ARISS calendar (SSTV series, distant events) may be missing.");
                return new(events, now, IssStatus.Updated, msg);
            }
            finally { Gate.Release(); }
        }
    }

    /// <summary>Settings of the ISS tab: only the wish to be warned before an event.</summary>
    public sealed class IssSettings
    {
        public bool AlertEvents { get; set; } public int AlertLeadMinutes { get; set; } = 15;
        /// <summary>Miles / mph instead of km / km/h in the tab.</summary>
        public bool Imperial { get; set; }
        public bool OnlyFavourites { get; set; }
        public List<string> Favourites { get; set; } = new();
        /// <summary>The listening sessions started from the tab (newest first, at most 100).</summary>
        public List<IssListenEntry> ListenLog { get; set; } = new();
        private static IssSettings? _shared;
        private static string FilePath => Path.Combine(Rtl433SettingsStore.AppDataDir, "iss_settings.json");
        /// <summary>One shared instance, so every part of the tab saves the same object and none overwrites the settings of another.</summary>
        public static IssSettings Load()
        {
            if (_shared != null) return _shared;
            try { if (File.Exists(FilePath)) _shared = JsonSerializer.Deserialize<IssSettings>(File.ReadAllText(FilePath)); } catch (Exception) { }
            _shared ??= new(); _shared.Favourites ??= new(); _shared.ListenLog ??= new(); return _shared;
        }
        public void AddListen(string label, double mhz)
        {
            ListenLog.Insert(0, new IssListenEntry { WhenUtc = DateTime.UtcNow, Mhz = mhz, Label = label }); if (ListenLog.Count > 100) ListenLog.RemoveRange(100, ListenLog.Count - 100); Save();
        }
        public void Save() { try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); File.WriteAllText(FilePath, JsonSerializer.Serialize(this)); } catch (Exception) { } }
    }

    public sealed class IssListenEntry { public DateTime WhenUtc { get; set; } public double Mhz { get; set; } public string Label { get; set; } = ""; }

    /// <summary>Warns shortly before an ISS event starts (a school contact or the start of an SSTV series), only if the user turned it on. Called by the engine's watcher once a minute or so.</summary>
    public static class IssEventAlerts
    {
        private static readonly HashSet<string> Done = new();

        public static async Task TickAsync(Action<string, string> alert)
        {
            var s = IssSettings.Load(); if (!s.AlertEvents) return;
            var res = await IssCalendarService.LoadAsync(false); var now = DateTime.UtcNow; var lead = TimeSpan.FromMinutes(Math.Clamp(s.AlertLeadMinutes, 1, 120));
            foreach (var e in res.Events)
            {
                if (e.Cancelled || e.Kind == IssEventKind.Other || e.StartUtc <= now || e.StartUtc - now > lead || !Done.Add(e.Id)) continue;
                var mins = (int)Math.Ceiling((e.StartUtc - now).TotalMinutes);
                var what = e.Kind == IssEventKind.Sstv ? Loc.T($"Serie SSTV dell'ISS tra {mins} min", $"ISS SSTV series in {mins} min") : Loc.T($"Collegamento ARISS tra {mins} min", $"ARISS contact in {mins} min");
                var freq = e.FreqText.Length > 0 ? " · " + e.FreqText : ""; alert("ISS", $"{what}: {e.Title}{(e.IssCallsign.Length > 0 ? " · " + e.IssCallsign : "")}{freq}");
            }
        }
    }

    /// <summary>Writes events as an ICS file (UTC), so they can be added to any calendar program.</summary>
    public static class IssCalendarExport
    {
        private static string Esc(string s) => s.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r", "").Replace("\n", "\\n");
        public static string ToIcs(IEnumerable<IssEvent> events)
        {
            var sb = new StringBuilder(); sb.Append("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//SDRCrew//ISS radio events//IT\r\nCALSCALE:GREGORIAN\r\n");
            foreach (var e in events)
            {
                var kind = e.Kind switch { IssEventKind.Sstv => "SSTV", IssEventKind.HamTv => "Ham TV", IssEventKind.SchoolContact => "ARISS", _ => "ISS" };
                sb.Append("BEGIN:VEVENT\r\nUID:").Append(Esc(e.Id)).Append("@sdrcrew\r\nDTSTAMP:").Append(DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("DTSTART:").Append(e.StartUtc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)).Append("\r\nDTEND:").Append(e.EndUtc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("SUMMARY:").Append(Esc($"{kind}: {e.Title}")).Append("\r\n");
                if (e.Place.Length > 0) sb.Append("LOCATION:").Append(Esc(e.Place)).Append("\r\n");
                var d = new List<string>(); if (e.IssCallsign.Length > 0) d.Add("ISS: " + e.IssCallsign); if (e.Crew.Length > 0) d.Add("Crew: " + e.Crew); if (e.FreqText.Length > 0) d.Add("RX: " + e.FreqText + (e.Mode.Length > 0 ? " " + e.Mode : ""));
                if (e.Webstream.Length > 0) d.Add(e.Webstream); d.Add("Source: " + e.Sources + " (public ARISS/AMSAT data), exported by SDRCrew");
                sb.Append("DESCRIPTION:").Append(Esc(string.Join("\n", d))).Append("\r\nSTATUS:").Append(e.Cancelled ? "CANCELLED" : "CONFIRMED").Append("\r\nEND:VEVENT\r\n");
            }
            return sb.Append("END:VCALENDAR\r\n").ToString();
        }
    }
}
