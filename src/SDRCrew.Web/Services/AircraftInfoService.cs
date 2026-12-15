using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // Details about the aircraft selected in the ADS-B tab, looked up online by its ICAO hex address (the receiver itself
    // only hears position, speed and callsign): registration, type and operator from hexdb.io (a free, keyless database
    // keyed by the Mode-S hex), photos from airport-data.com, the flight's usual route from hexdb.io, and the ICAO
    // Doc 8643 type table (wake turbulence class, engines, species) fetched once from icao.int and kept in data/.
    // Only the hex address / callsign of the aircraft the user clicked is sent, and each answer is cached in memory.
    public static class AircraftInfoService
    {
        private static readonly HttpClient Http = CreateClient();
        private static readonly ConcurrentDictionary<string, Task<AircraftInfo?>> AircraftCache = new();
        private static readonly ConcurrentDictionary<string, Task<RouteInfo?>> RouteCache = new();
        private static readonly ConcurrentDictionary<string, Task<AirportInfo?>> AirportCache = new();
        private static Task<Dictionary<string, AircraftTypeInfo>>? _types;
        private static readonly object TypesLock = new();

        private const string TypesUrl = "https://doc8643.icao.int/external/aircrafttypes";

        private static HttpClient CreateClient()
        {
            var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew/1.0 (personal ADS-B receiver)");
            return http;
        }

        public static Task<AircraftInfo?> GetAircraftAsync(string icaoHex) => Cached(AircraftCache, icaoHex.ToUpperInvariant(), FetchAircraftAsync);

        public static Task<AirportInfo?> GetAirportAsync(string icao) => Cached(AirportCache, icao.Trim().ToUpperInvariant(), FetchAirportAsync);

        // Registration (I-JENE) -> the aircraft's database entry, through its ICAO hex address.
        public static async Task<AircraftInfo?> GetByRegistrationAsync(string registration)
        {
            var reg = registration.Trim().ToUpperInvariant();
            if (reg.Length < 3) return null;
            string hex;
            try { hex = (await Http.GetStringAsync($"https://hexdb.io/reg-hex?reg={Uri.EscapeDataString(reg)}")).Trim(); }
            catch { return null; }
            if (hex.Length != 6 || !hex.All(Uri.IsHexDigit)) return null;
            try { return await GetAircraftAsync(hex); }
            catch { return null; }
        }

        // Airline, origin and destination of a flight (with coordinates and countries) from adsbdb.com, keyed by the ICAO or IATA callsign.
        private static readonly ConcurrentDictionary<string, Task<RouteDetail?>> RouteDetailCache = new();
        public static Task<RouteDetail?> GetRouteDetailAsync(string callsign) => Cached(RouteDetailCache, callsign.Trim().ToUpperInvariant(), FetchRouteDetailAsync);

        private static async Task<RouteDetail?> FetchRouteDetailAsync(string callsign)
        {
            using var doc = await GetJsonAsync($"https://api.adsbdb.com/v0/callsign/{Uri.EscapeDataString(callsign)}");
            if (doc == null || !doc.RootElement.TryGetProperty("response", out var resp) || resp.ValueKind != JsonValueKind.Object
                || !resp.TryGetProperty("flightroute", out var fr) || fr.ValueKind != JsonValueKind.Object) return null;
            string Str(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            double Num(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.NaN;
            AirportPoint? Point(string name)
            {
                if (!fr.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Object) return null;
                return new AirportPoint(Str(a, "icao_code"), Str(a, "iata_code"), Str(a, "name"), Str(a, "municipality"), Str(a, "country_name"), Num(a, "latitude"), Num(a, "longitude"));
            }
            var origin = Point("origin"); var dest = Point("destination");
            if (origin == null || dest == null) return null;
            var airline = fr.TryGetProperty("airline", out var al) ? Str(al, "name") : "";
            return new RouteDetail(Str(fr, "callsign_icao") is { Length: > 0 } c ? c : callsign, airline, origin, dest);
        }

        public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
        {
            const double r = 6371.0, d = Math.PI / 180;
            var a = Math.Pow(Math.Sin((lat2 - lat1) * d / 2), 2) + Math.Cos(lat1 * d) * Math.Cos(lat2 * d) * Math.Pow(Math.Sin((lon2 - lon1) * d / 2), 2);
            return 2 * r * Math.Asin(Math.Min(1, Math.Sqrt(a)));
        }

        /// <summary>
        /// adsbdb gives the route usually flown under a callsign, which is often not today's flight.
        /// Checks that the aircraft's real position (and heading) lies on the way between the two airports.
        /// </summary>
        public static bool RouteFits(RouteDetail r, double lat, double lon, double? trackDeg)
        {
            if (double.IsNaN(r.Origin.Lat) || double.IsNaN(r.Destination.Lat)) return true;
            var total = DistanceKm(r.Origin.Lat, r.Origin.Lon, r.Destination.Lat, r.Destination.Lon);
            var done = DistanceKm(lat, lon, r.Origin.Lat, r.Origin.Lon);
            var left = DistanceKm(lat, lon, r.Destination.Lat, r.Destination.Lon);
            if (done + left > total * 1.2 + 60) return false;           // far off the corridor
            if (trackDeg is double tr && left > 80)
            {
                const double d = Math.PI / 180;
                var y = Math.Sin((r.Destination.Lon - lon) * d) * Math.Cos(r.Destination.Lat * d);
                var x = Math.Cos(lat * d) * Math.Sin(r.Destination.Lat * d) - Math.Sin(lat * d) * Math.Cos(r.Destination.Lat * d) * Math.Cos((r.Destination.Lon - lon) * d);
                var brg = (Math.Atan2(y, x) / d + 360) % 360;
                var diff = Math.Abs(((brg - tr + 540) % 360) - 180);
                if (diff > 75) return false;                              // flying away from the destination
            }
            return true;
        }

        public static Task<RouteInfo?> GetRouteAsync(string callsign) => Cached(RouteCache, callsign.Trim().ToUpperInvariant(), FetchRouteAsync);

        // Raw bytes of a photo (the site serves them to browsers; fetching here lets the view show them without WPF's own downloader).
        public static async Task<byte[]?> DownloadImageAsync(string url)
        {
            try { return await Http.GetByteArrayAsync(url); }
            catch { return null; }
        }

        // A lookup that failed on the network is not remembered (so it is retried next time); "not in the database" is.
        private static Task<T?> Cached<T>(ConcurrentDictionary<string, Task<T?>> cache, string key, Func<string, Task<T?>> fetch) where T : class
        {
            var task = cache.GetOrAdd(key, fetch);
            _ = task.ContinueWith(t => { if (t.IsFaulted) cache.TryRemove(key, out _); }, TaskScheduler.Default);
            return task;
        }

        private static async Task<AircraftInfo?> FetchAircraftAsync(string hex)
        {
            using var doc = await GetJsonAsync($"https://hexdb.io/api/v1/aircraft/{hex}");
            var found = doc != null && doc.RootElement.TryGetProperty("Registration", out _);
            var r = found ? doc!.RootElement : default;
            string Str(string name) => found && r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

            var typeCode = Str("ICAOTypeCode");
            var registration = Str("Registration");
            var model = Str("Type");
            string liveDesc = "", liveOperator = "";
            var types = await GetTypesAsync();

            if (!found)
            {
                // hexdb.io does not know every aircraft (newer registrations are often missing): ask adsb.lol, which
                // knows the registration and type of whatever is flying right now.
                var live = await GetLiveAsync(hex);
                if (live == null || live.Registration.Length == 0) return null;
                registration = live.Registration; typeCode = live.TypeCode; liveDesc = live.Description; liveOperator = live.Operator;
            }
            types.TryGetValue(typeCode, out var typeInfo);
            if (model.Length == 0 && typeInfo != null) model = typeInfo.ModelName;
            if (model.Length == 0) model = liveDesc;

            var photos = new List<AircraftPhoto>();
            try
            {
                using var thumbs = await GetJsonAsync($"https://airport-data.com/api/ac_thumb.json?m={hex}&n=2");
                if (thumbs != null && thumbs.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                    foreach (var p in data.EnumerateArray())
                    {
                        var image = p.TryGetProperty("image", out var i) ? i.GetString() : null;
                        var link = p.TryGetProperty("link", out var l) ? l.GetString() : null;
                        var by = p.TryGetProperty("photographer", out var ph) ? ph.GetString() : null;
                        if (!string.IsNullOrEmpty(image)) photos.Add(new AircraftPhoto(image, link ?? image, by));
                    }
            }
            catch { /* photos are optional */ }
            if (photos.Count == 0 && registration.Length > 0)
            {
                try
                {
                    var url = (await Http.GetStringAsync($"https://hexdb.io/hex-image?hex={hex}")).Trim();
                    if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) photos.Add(new AircraftPhoto(url, url, null));
                }
                catch { }
            }

            return new AircraftInfo(hex, registration, Str("Manufacturer"), model, typeCode,
                Str("RegisteredOwners").Length > 0 ? Str("RegisteredOwners") : liveOperator, Str("OperatorFlagCode"), typeInfo, photos);
        }

        // ---- what kind of machine it is, the live flight and the track flown so far (adsb.lol, no key) ----
        private static readonly ConcurrentDictionary<string, Task<AircraftKind>> KindCache = new();
        private static readonly ConcurrentDictionary<string, (DateTime At, Task<IReadOnlyList<(double Lat, double Lon)>> Trace)> TraceCache = new();

        /// <summary>Plane, helicopter or something else (glider, balloon, drone...), from the type database and, failing that, adsb.lol.</summary>
        public static Task<AircraftKind> GetKindAsync(string icaoHex) => Cached2(KindCache, icaoHex.ToUpperInvariant(), FetchKindAsync);

        private static Task<T> Cached2<T>(ConcurrentDictionary<string, Task<T>> cache, string key, Func<string, Task<T>> fetch)
        {
            var task = cache.GetOrAdd(key, fetch);
            _ = task.ContinueWith(t => { if (t.IsFaulted) cache.TryRemove(key, out _); }, TaskScheduler.Default);
            return task;
        }

        private static async Task<AircraftKind> FetchKindAsync(string hex)
        {
            var typeCode = "";
            using (var doc = await GetJsonAsync($"https://hexdb.io/api/v1/aircraft/{hex}"))
                if (doc != null && doc.RootElement.TryGetProperty("ICAOTypeCode", out var tc) && tc.ValueKind == JsonValueKind.String) typeCode = tc.GetString() ?? "";
            var category = "";
            if (typeCode.Length == 0)
            {
                var live = await GetLiveAsync(hex);
                typeCode = live?.TypeCode ?? "";
                category = live?.Category ?? "";
            }
            if (typeCode.Length > 0)
            {
                var types = await GetTypesAsync();
                if (types.TryGetValue(typeCode, out var t))
                    return t.Species switch
                    {
                        "LandPlane" or "SeaPlane" or "Amphibian" => AircraftKind.Plane,
                        "Helicopter" or "Gyrocopter" or "Tiltrotor" => AircraftKind.Helicopter,
                        _ => AircraftKind.Other,
                    };
            }
            return category switch
            {
                "A7" => AircraftKind.Helicopter,
                "B1" or "B2" or "B3" or "B4" or "B6" or "B7" or "C1" or "C2" or "C3" => AircraftKind.Other,
                _ when category.StartsWith("A") => AircraftKind.Plane,
                _ => AircraftKind.Unknown,
            };
        }

        /// <summary>The flight as the community ADS-B aggregators see it right now (adsb.lol, then adsb.fi for what is missing); null when not airborne / not tracked.</summary>
        public static async Task<LiveFlight?> GetLiveAsync(string icaoHex)
        {
            var hex = icaoHex.ToLowerInvariant();
            var a = await ReadLiveAsync($"https://api.adsb.lol/v2/hex/{hex}");
            if (a == null || a.Registration.Length == 0 || a.TypeCode.Length == 0)
            {
                // adsb.lol often lacks the registration of aircraft it does track: adsb.fi has it
                var b = await ReadLiveAsync($"https://opendata.adsb.fi/api/v2/hex/{hex}");
                if (a == null) return b;
                if (b != null)
                    a = a with
                    {
                        Registration = a.Registration.Length > 0 ? a.Registration : b.Registration,
                        TypeCode = a.TypeCode.Length > 0 ? a.TypeCode : b.TypeCode,
                        Description = a.Description.Length > 0 ? a.Description : b.Description,
                        Operator = a.Operator.Length > 0 ? a.Operator : b.Operator,
                    };
            }
            return a;
        }

        private static async Task<LiveFlight?> ReadLiveAsync(string url)
        {
            try
            {
                using var doc = await GetJsonAsync(url);
                if (doc == null || !doc.RootElement.TryGetProperty("ac", out var ac) || ac.ValueKind != JsonValueKind.Array || ac.GetArrayLength() == 0) return null;
                var a = ac[0];
                string S(string n) => a.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
                double? D(string n) => a.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
                double? alt = D("alt_baro") ?? D("alt_geom"); // alt_baro is the string "ground" on the ground
                return new LiveFlight(S("flight"), S("r"), S("t"), S("category"), alt, a.TryGetProperty("alt_baro", out var ab) && ab.ValueKind == JsonValueKind.String && ab.GetString() == "ground",
                    D("gs"), D("track"), D("baro_rate"), S("squawk"), D("lat"), D("lon"), S("desc"), S("ownOp"));
            }
            catch { return null; }
        }
        /// <summary>Positions flown in the last hours (thinned), oldest first; empty when adsb.lol has no history for that address.</summary>
        public static Task<IReadOnlyList<(double Lat, double Lon)>> GetTraceAsync(string icaoHex)
        {
            var hex = icaoHex.ToLowerInvariant();
            if (TraceCache.TryGetValue(hex, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(2)) return c.Trace;
            var task = FetchTraceAsync(hex);
            TraceCache[hex] = (DateTime.UtcNow, task);
            return task;
        }

        private static async Task<IReadOnlyList<(double Lat, double Lon)>> FetchTraceAsync(string hex)
        {
            var points = new List<(double, double)>();
            try
            {
                using var doc = await GetJsonAsync($"https://adsb.lol/data/traces/{hex[^2..]}/trace_recent_{hex}.json");
                if (doc != null && doc.RootElement.TryGetProperty("trace", out var trace) && trace.ValueKind == JsonValueKind.Array)
                {
                    var n = trace.GetArrayLength();
                    var step = Math.Max(1, n / 250);
                    var i = 0;
                    foreach (var row in trace.EnumerateArray())
                    {
                        if (i++ % step != 0 && i != n) continue;
                        if (row.ValueKind == JsonValueKind.Array && row.GetArrayLength() > 2 && row[1].ValueKind == JsonValueKind.Number && row[2].ValueKind == JsonValueKind.Number)
                            points.Add((row[1].GetDouble(), row[2].GetDouble()));
                    }
                }
            }
            catch { /* history is optional */ }
            return points;
        }

        private static async Task<RouteInfo?> FetchRouteAsync(string callsign)
        {
            using var doc = await GetJsonAsync($"https://hexdb.io/api/v1/route/icao/{Uri.EscapeDataString(callsign)}");
            if (doc == null || !doc.RootElement.TryGetProperty("route", out var route)) return null;
            var codes = (route.GetString() ?? "").Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (codes.Length < 2) return null;
            var airports = new List<AirportInfo>();
            foreach (var code in codes)
                airports.Add(await Cached(AirportCache, code, FetchAirportAsync) ?? new AirportInfo(code, "", code, ""));
            return new RouteInfo(callsign, airports);
        }

        private static async Task<AirportInfo?> FetchAirportAsync(string icao)
        {
            using var doc = await GetJsonAsync($"https://hexdb.io/api/v1/airport/icao/{icao}");
            if (doc == null || !doc.RootElement.TryGetProperty("airport", out _)) return null;
            var r = doc.RootElement;
            string Str(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            return new AirportInfo(icao, Str("iata"), Str("airport"), Str("region_name"));
        }

        // null = the server answered "not found"; a network failure throws (see Cached).
        /// <summary>Today's whole track of an aircraft (adsb.lol trace_full): position and whether it was on the ground, oldest first.</summary>
        public static async Task<IReadOnlyList<(double Lat, double Lon, bool Ground)>> GetFullTraceAsync(string hex)
        {
            hex = hex.ToLowerInvariant();
            var rows = new List<(double, double, bool)>();
            try
            {
                using var doc = await GetJsonAsync($"https://adsb.lol/data/traces/{hex[^2..]}/trace_full_{hex}.json");
                if (doc != null && doc.RootElement.TryGetProperty("trace", out var trace) && trace.ValueKind == JsonValueKind.Array)
                    foreach (var row in trace.EnumerateArray())
                        if (row.ValueKind == JsonValueKind.Array && row.GetArrayLength() > 3 && row[1].ValueKind == JsonValueKind.Number && row[2].ValueKind == JsonValueKind.Number)
                            rows.Add((row[1].GetDouble(), row[2].GetDouble(), row[3].ValueKind == JsonValueKind.String));
            }
            catch { /* optional */ }
            return rows;
        }

        private static async Task<JsonDocument?> GetJsonAsync(string url)
        {
            using var response = await Http.GetAsync(url);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync();
            var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out _)) { doc.Dispose(); return null; }
            return doc;
        }

        // ---- ICAO Doc 8643 ----
        private static Task<Dictionary<string, AircraftTypeInfo>> GetTypesAsync()
        {
            lock (TypesLock)
            {
                if (_types == null || (_types.IsCompleted && _types.Result.Count == 0)) _types = LoadTypesAsync();
                return _types;
            }
        }

        private static async Task<Dictionary<string, AircraftTypeInfo>> LoadTypesAsync()
        {
            var result = new Dictionary<string, AircraftTypeInfo>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
                Directory.CreateDirectory(dataDir);
                var path = Path.Combine(dataDir, "icao_aircraft_types.json");
                if (!File.Exists(path))
                {
                    var content = new ByteArrayContent(Array.Empty<byte>());
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-www-form-urlencoded");
                    using var response = await Http.SendAsync(new HttpRequestMessage(HttpMethod.Post, TypesUrl) { Content = content });
                    response.EnsureSuccessStatusCode();
                    var bytes = await response.Content.ReadAsByteArrayAsync();
                    JsonDocument.Parse(bytes).Dispose(); // refuse to keep something that is not JSON
                    await File.WriteAllBytesAsync(path, bytes);
                }
                using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
                foreach (var t in doc.RootElement.EnumerateArray())
                {
                    string Str(string name) => t.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    var designator = Str("Designator");
                    if (designator.Length == 0 || result.ContainsKey(designator)) continue;
                    int.TryParse(Str("EngineCount"), out var engines);
                    result[designator] = new AircraftTypeInfo(designator, Str("ModelFullName"), Str("WTC"), engines, Str("EngineType"), Str("AircraftDescription"));
                }
            }
            catch (Exception ex) { Console.WriteLine("[aircraft info] tabella tipi ICAO non disponibile: " + ex.Message); }
            return result;
        }
    }

    public record AircraftTypeInfo(string Designator, string ModelName, string WakeCategory, int EngineCount, string EngineType, string Species);
    public record AircraftPhoto(string ImageUrl, string PageUrl, string? Photographer);
    public record AircraftInfo(string IcaoHex, string Registration, string Manufacturer, string Model, string TypeCode,
        string Operator, string OperatorCode, AircraftTypeInfo? Type, IReadOnlyList<AircraftPhoto> Photos);
    public record AirportPoint(string Icao, string Iata, string Name, string City, string Country, double Lat, double Lon);
    public record RouteDetail(string Callsign, string Airline, AirportPoint Origin, AirportPoint Destination);
    public enum AircraftKind{ Unknown, Plane, Helicopter, Other }
    public record LiveFlight(string Callsign, string Registration, string TypeCode, string Category, double? AltitudeFt, bool OnGround,
        double? SpeedKt, double? TrackDeg, double? ClimbFtMin, string Squawk, double? Lat, double? Lon, string Description = "", string Operator = "");
    public record AirportInfo(string Icao, string Iata, string Name, string Region);
    public record RouteInfo(string Callsign, IReadOnlyList<AirportInfo> Airports);
}
