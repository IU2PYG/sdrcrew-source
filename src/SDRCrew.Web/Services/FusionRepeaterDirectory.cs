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

namespace SDRCrew.Web.Services
{
    // Fusion (C4FM / YSF) repeaters and hotspots.
    //  - Italy: the Excel list of IK2ANE (Walter De Vercelli; engineering IZ2OHL and IK2MLS), downloaded from his site. Its own
    //    terms (sheet "copyright") allow every radio amateur to use it free of charge for private use, citing the authors, and
    //    no commercial use: that is why the program downloads it on the user's machine and shows the credit, and never ships it.
    //  - Rest of the world: the free JSON listing of Hearham.com (https://hearham.com/api/repeaters/v1, "free to use in your
    //    application, offline or online").
    // Only the Fusion entries are kept, in small cache files, so the downloads happen at most once a week (or on demand).
    public record FusionRepeater(string Callsign, long FrequencyHz, long OffsetHz, string City, string Country, double ToneHz, string Source,
                                 string Node = "", string Network = "");

    public class FusionRepeaterDirectory
    {
        public const string Credit = "IK2ANE (Walter De Vercelli, IZ2OHL, IK2MLS), Hearham.com";
        private const string ApiUrl = "https://hearham.com/api/repeaters/v1";
        private const string ItalyUrl = "https://www.ik2ane.it/pontixls.xls";
        private static readonly TimeSpan MaxCacheAge = TimeSpan.FromDays(7);

        private readonly string _worldCachePath, _italyCachePath;
        private IReadOnlyList<FusionRepeater> _world = Array.Empty<FusionRepeater>(), _italy = Array.Empty<FusionRepeater>();
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(2) };
        private volatile IReadOnlyList<FusionRepeater> _repeaters = Array.Empty<FusionRepeater>();

        public IReadOnlyList<FusionRepeater> Repeaters => _repeaters;
        public int Count => _repeaters.Count;
        public event Action? Refreshed;

        public FusionRepeaterDirectory()
        {
            var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
            Directory.CreateDirectory(dataDir);
            _worldCachePath = Path.Combine(dataDir, "fusion_repeaters.json");
            _italyCachePath = Path.Combine(dataDir, "fusion_repeaters_it.json");
            try { _world = ParseCache(_worldCachePath); } catch { /* a damaged cache is simply downloaded again */ }
            try { _italy = ParseCache(_italyCachePath); } catch { }
            Merge();
            _ = AutoRefreshAsync();
        }

        // Italy comes from IK2ANE's list; from Hearham only the repeaters of other countries are kept (its Italian copy is older).
        private void Merge() =>
            _repeaters = _italy.Concat(_world.Where(r => _italy.Count == 0 || !r.Country.Equals("Italy", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(r => r.Country).ThenBy(r => r.Callsign).ToList();

        private async Task AutoRefreshAsync()
        {
            try
            {
                bool Fresh(string p) => File.Exists(p) && DateTime.UtcNow - File.GetLastWriteTimeUtc(p) < MaxCacheAge;
                if (!Fresh(_italyCachePath) || !Fresh(_worldCachePath)) await RefreshAsync(false);
            }
            catch { /* offline: the old copy (if any) stays */ }
        }

        // Downloads the lists again. Returns how many Fusion repeaters it holds now; a list that fails to download keeps its
        // previous copy, and the failure is reported only if nothing at all could be updated (or when asked to throw).
        public async Task<int> RefreshAsync(bool throwOnFailure = true)
        {
            if (!await _lock.WaitAsync(0)) return Count;
            try
            {
                var errors = new List<string>();
                try
                {
                    var list = ParseIk2ane(await Download(ItalyUrl));
                    if (list.Count == 0) throw new InvalidDataException("no Fusion repeaters in the IK2ANE list");
                    Save(_italyCachePath, list); _italy = list;
                }
                catch (Exception ex) { errors.Add("IK2ANE: " + ex.Message); }
                try
                {
                    var list = ParseHearham(Encoding.UTF8.GetString(await Download(ApiUrl)));
                    if (list.Count == 0) throw new InvalidDataException("no Fusion repeaters in the listing");
                    Save(_worldCachePath, list); _world = list;
                }
                catch (Exception ex) { errors.Add("Hearham: " + ex.Message); }
                Merge();
                Refreshed?.Invoke();
                if (errors.Count > 0 && throwOnFailure) throw new IOException(string.Join("; ", errors));
                return Count;
            }
            finally { _lock.Release(); }
        }

        private async Task<byte[]> Download(string url)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("SDRCrew");
            using var resp = await _http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync();
        }

        private static void Save(string path, List<FusionRepeater> list)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list));
            File.Move(tmp, path, overwrite: true);
        }

        private static IReadOnlyList<FusionRepeater> ParseCache(string path)
        {
            if (!File.Exists(path)) return Array.Empty<FusionRepeater>();
            return JsonSerializer.Deserialize<List<FusionRepeater>>(File.ReadAllText(path)) ?? new List<FusionRepeater>();
        }

        // Keeps the Fusion repeaters that are on the air. Hearham writes the mode as "YSF", "YSF/FM" (with stray spaces) or,
        // for a few, only mentions Fusion/C4FM/WIRES-X in the description.
        public static List<FusionRepeater> ParseHearham(string json)
        {
            var result = new List<FusionRepeater>();
            var seen = new HashSet<(string, long)>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var mode = Str(e, "mode").ToUpperInvariant();
                var desc = Str(e, "description").ToUpperInvariant();
                var fusion = mode.Contains("YSF") || mode.Contains("FUSION") || mode.Contains("C4FM")
                             || desc.Contains("C4FM") || desc.Contains("WIRES");
                if (!fusion) continue;
                if (e.TryGetProperty("operational", out var op) && op.ValueKind == JsonValueKind.Number && op.GetInt32() == 0) continue;
                var hz = Long(e, "frequency");
                if (hz <= 0) continue;
                var call = Str(e, "callsign").Trim();
                if (call.Length == 0 || !seen.Add((call.ToUpperInvariant(), hz))) continue;
                var group = Str(e, "group").Trim();
                var country = CallsignCountry.LookupEnglish(call) ?? (group.Equals("ik2ane", StringComparison.OrdinalIgnoreCase) ? "Italy" : "");
                // Sicily and Sardinia are separate DXCC entities, but for the country filter they are Italy
                if (country is "Sicily" or "Sardinia") country = "Italy";
                var tone = double.TryParse(Str(e, "encode"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? t : 0;
                result.Add(new FusionRepeater(call, hz, Long(e, "offset"), Str(e, "city").Trim(), country, tone,
                    group.Equals("ik2ane", StringComparison.OrdinalIgnoreCase) ? "IK2ANE" : group));
            }
            return result.OrderBy(r => r.Country).ThenBy(r => r.Callsign).ToList();
        }

        // IK2ANE's sheet "ponti": one row per repeater or hotspot. Columns: Nome, Freq (kHz), shift, tono, regione, Prov., Località,
        // Grp (C4FM, C4FM+A = analogue and C4FM, 3D = D-Star + DMR + C4FM, ...), id (callsign), n° nodo, Rete, ...
        public static List<FusionRepeater> ParseIk2ane(byte[] xls)
        {
            var sheet = XlsReader.Read(xls).FirstOrDefault(s => s.Name.Equals("ponti", StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidDataException("sheet 'ponti' not found");
            if (!sheet.Get(0, 1).Contains("ome", StringComparison.OrdinalIgnoreCase) || !sheet.Get(0, 8).Contains("rp", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("the IK2ANE list has a different layout than expected");
            var result = new List<FusionRepeater>();
            var seen = new HashSet<(string, long)>();
            for (int r = 1; r < sheet.RowCount; r++)
            {
                var grp = sheet.Get(r, 8).Trim().ToUpperInvariant();
                if (!(grp.StartsWith("C4FM") || grp.StartsWith("3D"))) continue;
                if (!double.TryParse(sheet.Get(r, 2), NumberStyles.Float, CultureInfo.InvariantCulture, out var khz) || khz <= 0) continue;
                var hz = (long)Math.Round(khz * 1000);
                var name = sheet.Get(r, 1).Trim();
                var call = sheet.Get(r, 9).Trim();
                if (call.Length == 0) call = name;
                if (call.Length == 0 || !seen.Add((call.ToUpperInvariant(), hz))) continue;
                double.TryParse(sheet.Get(r, 4).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var tone);
                var node = sheet.Get(r, 10).Trim();
                var net = sheet.Get(r, 11).Trim();
                result.Add(new FusionRepeater(call, hz, ParseShift(sheet.Get(r, 3)), sheet.Get(r, 7).Trim(), "Italy", tone, "IK2ANE", node, net));
            }
            return result;
        }

        // "-600 kHz", "+5.0 MHz", "+5.0MHz", "0" or empty -> Hz
        public static long ParseShift(string text)
        {
            var t = (text ?? "").Trim().Replace(',', '.');
            if (t.Length == 0) return 0;
            var m = System.Text.RegularExpressions.Regex.Match(t, @"^([+-]?)\s*([0-9]+(?:\.[0-9]+)?)\s*(kHz|MHz)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) return 0;
            var v = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            v *= m.Groups[3].Value.Equals("MHz", StringComparison.OrdinalIgnoreCase) ? 1e6 : m.Groups[3].Value.Length > 0 ? 1e3 : 1;
            return (long)Math.Round(m.Groups[1].Value == "-" ? -v : v);
        }

        private static string Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        private static long Long(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
    }
}
