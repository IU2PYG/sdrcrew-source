using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Kiwi
{
    public sealed record KiwiStation(
        string Name, string Url, string Location, int Users, int UsersMax, long MinHz, long MaxHz,
        string Antenna, string Hardware, double? Latitude, double? Longitude, string Grid, string Version, bool IsFlydog)
    {
        public int FreeSlots => Math.Max(0, UsersMax - Users);
        public string UsersText => $"{Users}/{UsersMax}";
        public string BandText => MaxHz <= 0 ? "" : $"{MinHz / 1e6:0.##}-{MaxHz / 1e6:0.##} MHz";
    }

    /// <summary>
    /// The public KiwiSDR list. kiwisdr.com/public is only a web page; this is the machine-readable copy of the same data
    /// (a JavaScript file with one JSON array) that the community map at rx.linkfanel.net is built from. It is cached on
    /// disk for a few hours: it is ~900 KB and receivers only change slowly.
    /// </summary>
    public sealed class KiwiDirectory
    {
        private const string ListUrl = "http://rx.linkfanel.net/kiwisdr_com.js";
        private static readonly TimeSpan MaxAge = TimeSpan.FromHours(4);
        private static readonly string CachePath = Path.Combine(AppPaths.UserDataDir, "kiwi_directory.js");

        public async Task<List<KiwiStation>> LoadAsync(bool forceRefresh, CancellationToken ct)
        {
            string text;
            var fresh = File.Exists(CachePath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(CachePath) < MaxAge;
            if (fresh && !forceRefresh)
                text = await File.ReadAllTextAsync(CachePath, Encoding.UTF8, ct);
            else
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
                    text = await http.GetStringAsync(ListUrl, ct);
                    Directory.CreateDirectory(AppPaths.UserDataDir);
                    await File.WriteAllTextAsync(CachePath, text, new UTF8Encoding(false), ct);
                }
                catch when (File.Exists(CachePath))
                {
                    text = await File.ReadAllTextAsync(CachePath, Encoding.UTF8, ct);   // offline: an old list beats none
                }
            }
            return Parse(text);
        }

        public static List<KiwiStation> Parse(string text)
        {
            var start = text.IndexOf('[');
            var end = text.LastIndexOf(']');
            if (start < 0 || end <= start) throw new InvalidDataException("lista Kiwi non valida");
            using var doc = JsonDocument.Parse(text[start..(end + 1)], new JsonDocumentOptions { AllowTrailingCommas = true });
            var result = new List<KiwiStation>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                string S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                if (S("offline") == "yes" || S("status") != "active") continue;
                var url = S("url").Trim();
                if (url.Length == 0) continue;
                var bands = S("bands").Split('-');
                long.TryParse(bands.ElementAtOrDefault(0), NumberStyles.None, CultureInfo.InvariantCulture, out var minHz);
                long.TryParse(bands.ElementAtOrDefault(1), NumberStyles.None, CultureInfo.InvariantCulture, out var maxHz);
                double? lat = null, lon = null;
                var gps = S("gps").Trim('(', ')', ' ').Split(',');
                if (gps.Length == 2 && double.TryParse(gps[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var la) &&
                    double.TryParse(gps[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lo) && (la != 0 || lo != 0)) { lat = la; lon = lo; }
                int.TryParse(S("users"), NumberStyles.None, CultureInfo.InvariantCulture, out var users);
                int.TryParse(S("users_max"), NumberStyles.None, CultureInfo.InvariantCulture, out var usersMax);
                var hw = Clean(S("sdr_hw"));
                result.Add(new KiwiStation(Clean(S("name")), url, Clean(S("loc")), users, usersMax, minHz, maxHz, Clean(S("antenna")), hw,
                    lat, lon, S("grid"), S("sw_version"), hw.Contains("FlyDog", StringComparison.OrdinalIgnoreCase) || S("name").Contains("FlyDog", StringComparison.OrdinalIgnoreCase)));
            }
            return result;
        }

        // names carry emoji and zero-width joiners (U+2063) used as decoration by the receiver owners
        private static string Clean(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var ch in s)
                if (ch is not ('⁣' or '​' or '‍' or '️') && !char.IsSurrogate(ch)) sb.Append(ch);
            return sb.ToString().Trim();
        }

        /// <summary>Great-circle distance in km (haversine).</summary>
        public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
        {
            const double R = 6371;
            double ToRad(double d) => d * Math.PI / 180;
            var dLat = ToRad(lat2 - lat1); var dLon = ToRad(lon2 - lon1);
            var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(ToRad(lat1)) * Math.Cos(ToRad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(a)));
        }
    }
}
