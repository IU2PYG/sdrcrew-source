using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SDRCrew.Web.Services
{
    // One entry from EiBi's shortwave broadcast schedule (data/eibi_schedule.csv). EiBi (Eike Bierwirth,
    // eibispace.de) publishes this explicitly "free ... to download, use, copy, or distribute ... or to use
    // ... within third-party software" (data/... - see README "Onde corte" for the full note and why this
    // project uses EiBi rather than short-wave.info, whose robots.txt disallows automated querying of its
    // search pages). Vendored, not live-fetched: refreshed by hand each broadcast season (~2x/year) from
    // https://www.eibispace.de/dx/sked-a26.csv - there is no bulk API, only that periodic CSV.
    public record ShortwaveBroadcast(
        double FrequencyKhz,
        int StartMinutesUtc,   // minutes since 00:00 UTC; End can be < Start (wraps past midnight) or ==1440 (2400 = runs to midnight)
        int EndMinutesUtc,
        bool[] Days,           // index 0=Monday .. 6=Sunday; all true if the source gave no day restriction ("daily")
        string DaysRaw,        // as EiBi wrote it - shown verbatim for the schedule's many special cases (irr, tent, Ram, 1.Sa, ...) Days[] can't capture
        string CountryCode,    // ITU code of the station's home country
        string Station,
        string LanguageCode,
        string TargetCode,     // target-area code, or an ITU country code for a domestic target
        string Remarks)        // transmitter-site code and/or free-text notes, shown as-is
    {
        public long FrequencyHz => (long)Math.Round(FrequencyKhz * 1000);

        // True if "now" (UTC instant) falls inside this broadcast's daily time window and day-of-week.
        public bool IsOnAirAt(DateTime utcNow)
        {
            var day = (int)utcNow.DayOfWeek == 0 ? 6 : (int)utcNow.DayOfWeek - 1; // Mon=0..Sun=6
            var minute = utcNow.Hour * 60 + utcNow.Minute;
            var start = StartMinutesUtc;
            var end = EndMinutesUtc == 0 ? 1440 : EndMinutesUtc; // a couple of EiBi rows use 0000-0000 to mean "runs to midnight"
            if (start <= end) // does not cross midnight: the whole window is on `day`
                return Days[day] && minute >= start && minute < end;
            // crosses midnight: on-air either from `start` to end-of-day (on `day`), or start-of-day to `end` (on the day after)
            var prevDay = day == 0 ? 6 : day - 1;
            return (Days[day] && minute >= start) || (Days[prevDay] && minute < end);
        }
    }

    public class ShortwaveScheduleTable
    {
        public IReadOnlyList<ShortwaveBroadcast> All { get; private set; }
        /// <summary>The season of the file in use ("a26", "b26"...), if known.</summary>
        public string? Season { get; private set; }
        /// <summary>Raised after <see cref="Reload"/>: the tabs that show the schedule read it again.</summary>
        public event Action? Changed;
        public IReadOnlyDictionary<string, string> LanguageNames { get; }
        public IReadOnlyDictionary<string, string> CountryNames { get; }
        public IReadOnlyDictionary<string, string> TargetNames { get; }
        // "1 Sep 26" style date the vendored file itself was current as of - shown in the UI so users know how stale it might be.
        public string? SourceDate { get; private set; }

        public ShortwaveScheduleTable()
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "data");
            var (file, season) = EibiUpdater.BestFile();      // the bundled schedule, or a later season downloaded by the user
            All = LoadCsv(file, out var sourceDate);
            SourceDate = sourceDate; Season = season;
            LanguageNames = LoadJson(Path.Combine(dir, "eibi_language_codes.json"));
            CountryNames = LoadJson(Path.Combine(dir, "eibi_country_codes.json"));
            TargetNames = LoadJson(Path.Combine(dir, "eibi_target_codes.json"));
        }

        /// <summary>Reads the schedule again (after a download) and tells the tabs.</summary>
        public void Reload()
        {
            var (file, season) = EibiUpdater.BestFile();
            All = LoadCsv(file, out var sourceDate);
            SourceDate = sourceDate; Season = season;
            Changed?.Invoke();
        }

        public string LanguageName(string code) => LanguageNames.TryGetValue(code, out var n) ? n : code;
        public string CountryName(string code) => CountryNames.TryGetValue(code, out var n) ? n : code;

        // Target codes add a direction prefix (C/E/N/S/W = Central/East/North/South/West) to a continent
        // suffix ("CAf" = Central + Africa), or are a plain ITU country code for a domestic target - see
        // README "Onde corte". Falls back to the raw code when nothing matches.
        public string TargetName(string code)
        {
            if (TargetNames.TryGetValue(code, out var direct)) return direct;
            if (code.Length > 1 && "CENSW".IndexOf(code[0]) >= 0 && TargetNames.TryGetValue(code[1..], out var suffix))
            {
                var prefix = code[0] switch { 'C' => "Central", 'E' => "East", 'N' => "North", 'S' => "South", 'W' => "West", _ => "" };
                return $"{prefix} {suffix}";
            }
            if (CountryNames.TryGetValue(code, out var country)) return country;
            return code;
        }

        private static IReadOnlyDictionary<string, string> LoadJson(string path)
        {
            if (!File.Exists(path)) return new Dictionary<string, string>();
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? new Dictionary<string, string>();
        }

        // EiBi's own encoding (ISO-8859-1 / Windows-1252, not UTF-8 - the readme's German author notes carry
        // accented characters). Format: data/README excerpt kept alongside for the exact column spec; briefly,
        // one header row then "kHz;Time(UTC);Days;ITU;Station;Lng;Target;Remarks;P;Start;Stop;" per broadcast.
        private static List<ShortwaveBroadcast> LoadCsv(string path, out string? sourceDate)
        {
            sourceDate = null;
            var list = new List<ShortwaveBroadcast>();
            if (!File.Exists(path)) return list;

            var today = DateTime.UtcNow;
            // ISO-8859-1: .NET's own GetEncoding(1252)/"Windows-1252" needs the System.Text.Encoding.CodePages
            // package (not referenced here) to register legacy code pages; Encoding.Latin1 is built in and
            // differs only in the rarely-used 0x80-0x9F range (curly quotes, em-dash, ...) - an acceptable
            // trade for not adding a dependency just for this one vendored file.
            using var reader = new StreamReader(path, Encoding.Latin1);
            var header = reader.ReadLine(); // "kHz:75;Time(UTC):93;..." - column widths, not needed, just skip the row
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                var f = line.Split(';');
                if (f.Length < 9) continue;
                if (!double.TryParse(f[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var khz) || khz <= 0) continue;
                // Shortwave broadcasting only (this tab's whole point - see README "Onde corte"): EiBi's file also
                // carries longwave/VLF time signals, navy Morse, aeronautical data, etc. down at a few hundred kHz
                // or less. 1.6-30 MHz covers every meter band short-wave.info itself lists (120m..11m) with margin.
                if (khz < 1_600 || khz > 30_000) continue;

                var (startMin, endMin) = ParseTimeRange(f[1]);
                if (startMin < 0) continue;

                // Persistence code (entry #9): 8 = inactive (withdrawn, kept in the raw db for reference only),
                // 9x = a utility/non-broadcast station repurposing the broadcast-schedule format - neither belongs
                // in a "cerca una stazione da ascoltare" list. Code 6 = only valid for the date range in #10/#11.
                var persistence = f.Length > 8 && int.TryParse(f[8], out var p) ? p : 1;
                if (persistence == 8 || persistence >= 90) continue;
                if (persistence == 6 && f.Length > 10 && !InDateRange(f[9], f[10], today)) continue;

                // Language codes starting with "-" aren't languages at all: EiBi uses them to mark non-broadcast
                // content (-CW Morse, -TS time signal, -EC empty carrier, -HF aircraft data, -TY teletype, -MX
                // unattended music relay) that happens to reuse the same schedule format. Not "radio broadcasting".
                var languageCode = f.Length > 5 ? f[5] : "";
                if (languageCode.StartsWith('-')) continue;

                list.Add(new ShortwaveBroadcast(
                    FrequencyKhz: khz,
                    StartMinutesUtc: startMin,
                    EndMinutesUtc: endMin,
                    Days: ParseDays(f[2]),
                    DaysRaw: f[2],
                    CountryCode: f[3],
                    Station: f[4],
                    LanguageCode: f[5],
                    TargetCode: f[6],
                    Remarks: f.Length > 7 ? f[7] : ""));
            }
            list.Sort((a, b) => a.FrequencyKhz.CompareTo(b.FrequencyKhz));

            // "Valid March 29, 2026 - October 25, 2026 ... Last update: Aug 31, 2026" lives in the frequency-sorted
            // text file's header, not this CSV - so this just reports the file's own last-write time as a rough
            // "as of" indicator instead of parsing a date this file doesn't carry.
            try { sourceDate = File.GetLastWriteTime(path).ToString("d MMM yy", CultureInfo.GetCultureInfo("it-IT")); } catch { }
            return list;
        }

        // "HHMM-HHMM" -> minutes since midnight. "2400" (end-of-range) becomes 1440 so callers can compare
        // without a special case; a genuinely empty/malformed field returns (-1, -1) to signal "skip this row".
        private static (int Start, int End) ParseTimeRange(string s)
        {
            var parts = s.Split('-');
            if (parts.Length != 2) return (-1, -1);
            if (!TryParseHhmm(parts[0], out var start) || !TryParseHhmm(parts[1], out var end)) return (-1, -1);
            return (start, end == 0 && parts[1] == "2400" ? 1440 : end);
        }

        private static bool TryParseHhmm(string s, out int minutes)
        {
            minutes = 0;
            if (s.Length != 4 || !int.TryParse(s, out var hhmm)) return false;
            var h = hhmm / 100; var m = hhmm % 100;
            if (h > 24 || m > 59) return false;
            minutes = (h % 24) * 60 + m;
            return true;
        }

        private static readonly string[] DayAbbrev = { "Mo", "Tu", "We", "Th", "Fr", "Sa", "Su" };

        // Handles the two common forms ("1245" = Mon,Tue,Thu,Fri; "Mo,We,Fr"). Empty = daily. Anything else
        // (1.Sa, Last7, alt, irr, tent, Ram, ...) is a schedule nuance the raw DaysRaw string preserves for
        // the UI to show, but this method just falls back to "every day" for it rather than mis-modelling it.
        private static bool[] ParseDays(string raw)
        {
            var days = new bool[7];
            raw = raw.Trim();
            if (raw.Length == 0) { Array.Fill(days, true); return days; }
            if (raw.All(c => c is >= '1' and <= '7'))
            {
                foreach (var c in raw) days[c - '1'] = true;
                return days;
            }
            var any = false;
            for (var i = 0; i < 7; i++)
                if (raw.Contains(DayAbbrev[i], StringComparison.OrdinalIgnoreCase)) { days[i] = true; any = true; }
            if (any) return days;
            Array.Fill(days, true); // unrecognised special case: don't hide the entry, just don't day-filter it
            return days;
        }

        // Entries #10/#11: "MMDD" (day-of-year without a year), e.g. "0401" = 1 April. A trailing "[yymm]" log
        // annotation on #11 is stripped - it's a "last heard" note, not part of the date.
        private static bool InDateRange(string startMmdd, string endField, DateTime today)
        {
            var endMmdd = endField.Split('[')[0].Trim();
            if (!TryMmdd(startMmdd, out var start) || !TryMmdd(endMmdd, out var end)) return true; // can't parse: don't exclude it
            var now = (today.Month, today.Day);
            return start.CompareTo(end) <= 0 ? now.CompareTo(start) >= 0 && now.CompareTo(end) <= 0
                                              : now.CompareTo(start) >= 0 || now.CompareTo(end) <= 0; // wraps year-end
        }

        private static bool TryMmdd(string s, out (int, int) md)
        {
            md = default;
            s = s.Trim();
            if (s.Length != 4 || !int.TryParse(s, out var v)) return false;
            md = (v / 100, v % 100);
            return true;
        }
    }
}
