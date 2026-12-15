using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Sonde
{
    /// <summary>A radiosonde in flight as SondeHub's open data (CC BY-SA 2.0) reports it: heard by someone, not necessarily by us.</summary>
    public sealed record OnlineSonde(string Id, string Type, double Lat, double Lon, double? AltitudeM, double? VelH, double? VelV, double? Heading, double? FrequencyMHz, DateTime TimeUtc);

    /// <summary>
    /// Reads the radiosondes SondeHub knows about near a position: GET api.v2.sondehub.org/sondes?last=..&amp;lat=..&amp;lon=..&amp;distance=..
    /// (no key; the docs say it is rate limited and must not be polled regularly - the caller asks every few minutes at most).
    /// </summary>
    public static class SondeHubClient
    {
        private static readonly HttpClient Http = CreateHttp();
        public const int MinIntervalSeconds = 120;

        private static HttpClient CreateHttp()
        {
            var h = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            h.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew (radio amateur software; https://codeberg.org/IU2PYG/sdrcrew-releases)");
            return h;
        }

        /// <summary>Position is rounded to 0.1 degree (~10 km): it is sent to a third-party server and the search radius is hundreds of km anyway.</summary>
        public static async Task<List<OnlineSonde>> FetchAsync(double lat, double lon, int radiusKm, int lastSeconds, CancellationToken token = default)
        {
            var url = string.Format(CultureInfo.InvariantCulture,
                "https://api.v2.sondehub.org/sondes?last={0}&lat={1:0.0}&lon={2:0.0}&distance={3}", lastSeconds, lat, lon, radiusKm * 1000);
            using var resp = await Http.GetAsync(url, token);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(token);
            return Parse(json);
        }

        public static List<OnlineSonde> Parse(string json)
        {
            var list = new List<OnlineSonde>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return list;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var r = prop.Value;
                // documented as one telemetry object per serial; an older description says a dictionary of times: take the latest then
                if (r.ValueKind == JsonValueKind.Object && !r.TryGetProperty("lat", out _) && !r.TryGetProperty("serial", out _))
                {
                    JsonElement? latest = null; var latestKey = "";
                    foreach (var t in r.EnumerateObject()) if (string.CompareOrdinal(t.Name, latestKey) > 0) { latestKey = t.Name; latest = t.Value; }
                    if (latest is not { } l) continue;
                    r = l;
                }
                if (r.ValueKind != JsonValueKind.Object) continue;
                double? Num(string n) => r.TryGetProperty(n, out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetDouble(out var d) ? d : null;
                string Str(string n) => r.TryGetProperty(n, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : "";
                if (Num("lat") is not double lat || Num("lon") is not double lon) continue;
                if (lat == 0 && lon == 0) continue;
                var id = Str("serial"); if (id.Length == 0) id = prop.Name;
                var type = Str("subtype") is { Length: > 0 } st ? st : Str("type");
                DateTime.TryParse(Str("datetime"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t0);
                list.Add(new OnlineSonde(id, type, lat, lon, Num("alt"), Num("vel_h"), Num("vel_v"), Num("heading"), Num("frequency"), t0));
            }
            return list;
        }

        /// <summary>Distance (km) and bearing (degrees from north) from one point to another on the sphere.</summary>
        public static (double Km, double Bearing) DistanceBearing(double lat1, double lon1, double lat2, double lon2)
        {
            const double R = 6371.0, rad = Math.PI / 180;
            var p1 = lat1 * rad; var p2 = lat2 * rad; var dl = (lon2 - lon1) * rad;
            var a = Math.Pow(Math.Sin((p2 - p1) / 2), 2) + Math.Cos(p1) * Math.Cos(p2) * Math.Pow(Math.Sin(dl / 2), 2);
            var km = 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(a)));
            var y = Math.Sin(dl) * Math.Cos(p2);
            var x = Math.Cos(p1) * Math.Sin(p2) - Math.Sin(p1) * Math.Cos(p2) * Math.Cos(dl);
            return (km, (Math.Atan2(y, x) / rad + 360) % 360);
        }
    }
}
