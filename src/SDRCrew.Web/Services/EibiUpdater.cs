using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// The EiBi shortwave schedule changes with the broadcasting seasons: A (summer) from the last Sunday of March, B (winter) from the last Sunday of
    /// October, each in its own file (sked-a26.csv, sked-b26.csv...). The installer carries the file of the season it was made in; from the date, this
    /// works out which season is in force and whether the copy the program has is that one, and downloads the new file (with the user's yes) into the
    /// user's own data folder, where it takes precedence over the bundled one. EiBi explicitly allows free use of the file in third-party software.
    /// </summary>
    public static class EibiUpdater
    {
        private static string Dir => Rtl433SettingsStore.AppDataDir;
        public static string UserFile => Path.Combine(Dir, "eibi_schedule.csv");
        private static string UserSeasonFile => Path.Combine(Dir, "eibi_season.txt");
        private static string StateFile => Path.Combine(Dir, "eibi_check.txt");
        private static string UserDateFile => Path.Combine(Dir, "eibi_date.txt");
        private static string BundledDir => Path.Combine(AppContext.BaseDirectory, "data");

        private static DateTime LastSunday(int year, int month)
        {
            var d = new DateTime(year, month, DateTime.DaysInMonth(year, month));
            while (d.DayOfWeek != DayOfWeek.Sunday) d = d.AddDays(-1);
            return d;
        }

        /// <summary>The season in force on a date (UTC): "a26", "b26"... A runs from the last Sunday of March, B from the last Sunday of October.</summary>
        public static string SeasonFor(DateTime utc)
        {
            var y = utc.Year;
            if (utc.Date >= LastSunday(y, 10)) return $"b{y % 100:00}";
            if (utc.Date >= LastSunday(y, 3)) return $"a{y % 100:00}";
            return $"b{(y - 1) % 100:00}";
        }

        /// <summary>The day a season starts, for the messages.</summary>
        public static DateTime SeasonStart(string season)
        {
            var yy = 2000 + int.Parse(season[1..]);
            return season[0] == 'b' ? LastSunday(yy, 10) : LastSunday(yy, 3);
        }

        /// <summary>Order of the seasons: a26 &lt; b26 &lt; a27... -1 for anything that is not a season name.</summary>
        public static int Rank(string? season) =>
            season is { Length: 3 } && (season[0] == 'a' || season[0] == 'b') && int.TryParse(season[1..], out var yy) ? yy * 2 + (season[0] == 'b' ? 1 : 0) : -1;

        private static string? ReadSeason(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path).Trim().ToLowerInvariant() : null; } catch { return null; }
        }

        public static string? BundledSeason => ReadSeason(Path.Combine(BundledDir, "eibi_season.txt")) ?? "a26";
        public static string? UserSeason => File.Exists(UserFile) ? ReadSeason(UserSeasonFile) : null;

        /// <summary>A downloaded file wins over the bundled one if it is of a later season, or of the same season and not older.</summary>
        public static bool PreferUser(string? userSeason, DateTime? userDate, string? bundledSeason, DateTime? bundledDate)
        {
            if (userSeason == null || Rank(userSeason) < Rank(bundledSeason)) return false;
            return Rank(userSeason) > Rank(bundledSeason) || userDate == null || bundledDate == null || userDate >= bundledDate;
        }

        /// <summary>True when the site's file is later than the copy we have (EiBi corrects the file of a season while the season runs).</summary>
        public static bool IsNewer(DateTime? published, DateTime? have) => published != null && have != null && published.Value > have.Value.AddMinutes(1);

        private static DateTime? ReadDate(string path)
        {
            try
            {
                return File.Exists(path) && DateTime.TryParse(File.ReadAllText(path).Trim(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            }
            catch { return null; }
        }

        private static DateTime? BundledDate => ReadDate(Path.Combine(BundledDir, "eibi_date.txt"));
        // a copy downloaded before the date was recorded: the time it was written is no earlier than the site's date of it
        private static DateTime? UserDate => ReadDate(UserDateFile) ?? (File.Exists(UserFile) ? File.GetLastWriteTimeUtc(UserFile) : null);

        /// <summary>The date of the copy the program reads.</summary>
        public static DateTime? BestDate() => BestFile().Path == UserFile ? UserDate : BundledDate;

        /// <summary>The file the program should read: the downloaded one, or the bundled one if that is more recent.</summary>
        public static (string Path, string? Season) BestFile()
        {
            var bundled = (Path.Combine(BundledDir, "eibi_schedule.csv"), BundledSeason);
            var user = UserSeason;
            return File.Exists(UserFile) && PreferUser(user, UserDate, bundled.Item2, BundledDate) ? (UserFile, user) : bundled;
        }

        // eibispace.de answers on plain http (https gives nothing); https is tried second in case that changes. SDRCREW_EIBI_BASE is a test aid.
        private static string[] Urls(string season)
        {
            var bases = Environment.GetEnvironmentVariable("SDRCREW_EIBI_BASE") is { Length: > 0 } b ? new[] { b } : new[] { "http://www.eibispace.de/dx", "https://www.eibispace.de/dx" };
            return bases.Select(x => $"{x}/sked-{season}.csv").ToArray();
        }
        public static string Url(string season) => Urls(season)[0];

        // ---- what the user has already been asked ("declined=b26" for good, "tried=2026-11-12" for the day)
        private static string? State(string key)
        {
            try { return File.ReadAllLines(StateFile).Select(l => l.Split('=', 2)).Where(p => p.Length == 2 && p[0] == key).Select(p => p[1].Trim()).FirstOrDefault(); }
            catch { return null; }
        }

        private static void SetState(string key, string value)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var lines = File.Exists(StateFile) ? File.ReadAllLines(StateFile).Where(l => !l.StartsWith(key + "=")).ToList() : new System.Collections.Generic.List<string>();
                lines.Add(key + "=" + value);
                File.WriteAllLines(StateFile, lines);
            }
            catch { }
        }

        public static bool Declined(string season) => State("declined") == season;
        public static void Decline(string season) => SetState("declined", season);
        public static bool TriedToday() => State("tried") == DateTime.UtcNow.ToString("yyyy-MM-dd");
        public static void MarkTried() => SetState("tried", DateTime.UtcNow.ToString("yyyy-MM-dd"));

        /// <summary>The season to offer, or null if the copy the program has is already the one in force.</summary>
        public static string? UpdateNeeded()
        {
            var current = SeasonFor(DateTime.UtcNow);
            return Rank(BestFile().Season) < Rank(current) ? current : null;
        }

        /// <summary>A file worth offering: a new season, or the same season corrected on the site after our copy (NewSeason false).</summary>
        public sealed record Offer(string Season, DateTime? Published, bool NewSeason)
        {
            /// <summary>What is remembered when the user says no.</summary>
            public string Id => NewSeason || Published == null ? Season : $"{Season}@{Published:yyyy-MM-ddTHH:mm}";
        }

        /// <summary>Null when the copy we have is up to date. Asks the site only for the date of the file; throws if it cannot be reached.</summary>
        public static async Task<Offer?> CheckAsync(CancellationToken token = default)
        {
            var needed = UpdateNeeded();
            if (needed != null) return new Offer(needed, null, true);
            var season = BestFile().Season;
            if (Rank(season) < 0) return null;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
            var urls = Urls(season!);
            foreach (var url in urls)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Head, url);
                    using var resp = await http.SendAsync(req, token);
                    if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
                    resp.EnsureSuccessStatusCode();
                    var published = resp.Content.Headers.LastModified?.UtcDateTime;
                    return IsNewer(published, BestDate()) ? new Offer(season!, published, false) : null;
                }
                catch (HttpRequestException) when (url != urls[^1]) { }
            }
            return null;
        }

        /// <summary>Downloads the file of a season into the user's data folder. Null when it worked, else the reason (in the user's language).</summary>
        public static async Task<string?> DownloadAsync(string season, CancellationToken token = default)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
                HttpResponseMessage? resp = null;
                foreach (var url in Urls(season))
                {
                    try { resp?.Dispose(); resp = await http.GetAsync(url, token); if (resp.IsSuccessStatusCode || resp.StatusCode == System.Net.HttpStatusCode.NotFound) break; }
                    catch (HttpRequestException) when (url != Urls(season)[^1]) { resp = null; }
                }
                if (resp == null) throw new HttpRequestException("no answer");
                using var _ = resp;
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return Loc.T($"Il file della stagione {season.ToUpperInvariant()} non è ancora stato pubblicato da EiBi: riprova tra qualche giorno.",
                                 $"EiBi has not published the file of season {season.ToUpperInvariant()} yet: try again in a few days.");
                resp.EnsureSuccessStatusCode();
                var bytes = await resp.Content.ReadAsByteArrayAsync(token);
                // what arrived must look like the schedule: the header row, and thousands of broadcasts
                var text = System.Text.Encoding.Latin1.GetString(bytes);
                var lines = text.Split('\n');
                if (bytes.Length < 100_000 || lines.Length < 3_000 || !lines[0].StartsWith("kHz:"))
                    return Loc.T("Il file scaricato non ha il formato dell'elenco EiBi: lo tengo da parte e non lo uso.", "The downloaded file does not have the EiBi schedule format: it is not used.");
                var tmp = UserFile + ".tmp";
                await File.WriteAllBytesAsync(tmp, bytes, token);
                File.Move(tmp, UserFile, true);
                File.WriteAllText(UserSeasonFile, season);
                File.WriteAllText(UserDateFile, (resp.Content.Headers.LastModified?.UtcDateTime ?? DateTime.UtcNow).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));
                return null;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                return Loc.T("Non riesco a scaricare l'elenco (", "Cannot download the schedule (") + ex.Message + ")";
            }
        }
    }
}
