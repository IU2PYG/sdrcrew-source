using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>One listenable (analog) downlink of a satellite, as published by the SatNOGS DB.</summary>
    public sealed class SatNogsRow
    {
        public int Norad { get; set; }
        public string SatName { get; set; } = "";
        public string Names { get; set; } = "";
        public string Description { get; set; } = "";
        public double DownlinkMHz { get; set; }
        public string Mode { get; set; } = "";
        public string Service { get; set; } = "";
        /// <summary>Half of the downlink passband in kHz (0 for a single frequency): a linear transponder can be tuned inside it.</summary>
        public double HalfBandKHz { get; set; }
        /// <summary>Centre of the uplink in MHz (0 = none published): shown for information, SDRCrew only receives.</summary>
        public double UplinkMHz { get; set; }
        /// <summary>Half of the uplink passband in kHz (0 for a single frequency).</summary>
        public double UplinkHalfBandKHz { get; set; }
        /// <summary>An inverting linear transponder (the sideband flips between uplink and downlink).</summary>
        public bool Invert { get; set; }
    }

    public enum AmsatState { Unknown, Active, Recent, Tlm, NotHeard }

    /// <summary>
    /// Satellite frequency database from SatNOGS DB (db.satnogs.org, public API) and the AMSAT operational-status page.
    /// Only the downlinks an ear can use are kept (FM, SSB, CW, SSTV...): this feeds the HAM list, which is receive only.
    /// Refreshed when older than 7 days (SatNOGS) / 1 day (AMSAT).
    /// </summary>
    public static class SatNogsDb
    {
        private static readonly string BaseDir = Path.Combine(Rtl433SettingsStore.AppDataDir, "satellite");
        private static readonly string CachePath = Path.Combine(BaseDir, "satnogs_ham.json");
        private static readonly string AmsatPath = Path.Combine(BaseDir, "amsat_status.json");
        private static readonly object Gate = new();
        private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

        public static readonly TimeSpan SatNogsMaxAge = TimeSpan.FromDays(7);
        public static readonly TimeSpan AmsatMaxAge = TimeSpan.FromDays(1);

        private sealed class Cache { public int Version { get; set; } public DateTime FetchedUtc { get; set; } public List<SatNogsRow> Rows { get; set; } = new(); }
        private const int CacheVersion = 3;   // 3: uplink and inverting flag added
        private sealed class AmsatCache { public DateTime FetchedUtc { get; set; } public Dictionary<string, string> Status { get; set; } = new(); }

        private static Cache? _cache;
        private static AmsatCache? _amsat;

        // ------------------------------------------------------------------ SatNOGS

        public static DateTime? LastSatNogsSync { get { LoadCaches(); return _cache?.FetchedUtc; } }
        public static DateTime? LastAmsatSync { get { LoadCaches(); return _amsat?.FetchedUtc; } }
        public static bool SatNogsStale => LastSatNogsSync is not { } d || DateTime.UtcNow - d > SatNogsMaxAge || (_cache?.Version ?? 0) < CacheVersion;
        public static bool AmsatStale => LastAmsatSync is not { } d || DateTime.UtcNow - d > AmsatMaxAge;

        public static IReadOnlyList<SatNogsRow> Rows { get { LoadCaches(); return _cache?.Rows ?? new List<SatNogsRow>(); } }

        private static void LoadCaches()
        {
            lock (Gate)
            {
                if (_cache == null)
                {
                    try { if (File.Exists(CachePath)) _cache = JsonSerializer.Deserialize<Cache>(File.ReadAllText(CachePath)); } catch { }
                }
                if (_amsat == null)
                {
                    try { if (File.Exists(AmsatPath)) _amsat = JsonSerializer.Deserialize<AmsatCache>(File.ReadAllText(AmsatPath)); } catch { }
                }
            }
        }

        private static DemodMode? ListenMode(string mode) => mode.ToUpperInvariant() switch
        {
            "FM" or "FMN" or "SSTV" => DemodMode.Nfm,
            "USB" => DemodMode.Usb,
            "LSB" => DemodMode.Lsb,
            "CW" => DemodMode.Cw,
            "AM" => DemodMode.Am,
            _ => null,
        };

        /// <summary>Downloads the transmitters and satellites and keeps the analog downlinks an RTL-SDR can reach. Returns the row count.</summary>
        public static async Task<int> SyncSatNogsAsync()
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
            var txJson = await http.GetStringAsync("https://db.satnogs.org/api/transmitters/?format=json&alive=true");
            var satJson = await http.GetStringAsync("https://db.satnogs.org/api/satellites/?format=json");

            var sats = new Dictionary<string, (int Norad, string Name, string Names, string Status)>();
            using (var sd = JsonDocument.Parse(satJson))
                foreach (var s in sd.RootElement.EnumerateArray())
                {
                    var id = s.GetProperty("sat_id").GetString() ?? "";
                    sats[id] = (s.GetProperty("norad_cat_id").ValueKind == JsonValueKind.Number ? s.GetProperty("norad_cat_id").GetInt32() : 0,
                                s.GetProperty("name").GetString() ?? "", s.TryGetProperty("names", out var nm) ? nm.GetString() ?? "" : "",
                                s.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "");
                }

            var rows = new List<SatNogsRow>();
            using (var td = JsonDocument.Parse(txJson))
                foreach (var t in td.RootElement.EnumerateArray())
                {
                    if (t.TryGetProperty("alive", out var al) && al.ValueKind == JsonValueKind.False) continue;
                    if (!t.TryGetProperty("downlink_low", out var lo) || lo.ValueKind != JsonValueKind.Number) continue;
                    var low = lo.GetDouble();
                    var high = t.TryGetProperty("downlink_high", out var hi) && hi.ValueKind == JsonValueKind.Number ? hi.GetDouble() : low;
                    var mhz = (low + high) / 2 / 1e6;
                    if (mhz < 130 || mhz > 1750) continue;
                    var mode = t.TryGetProperty("mode", out var m) ? m.GetString() ?? "" : "";
                    if (ListenMode(mode) == null) continue;
                    var satId = t.TryGetProperty("sat_id", out var si) ? si.GetString() ?? "" : "";
                    if (!sats.TryGetValue(satId, out var sat) || sat.Norad <= 0) continue;
                    if (!sat.Status.Equals("in orbit", StringComparison.OrdinalIgnoreCase) && !sat.Status.Equals("alive", StringComparison.OrdinalIgnoreCase)) continue;
                    double upMhz = 0, upHalf = 0;
                    if (t.TryGetProperty("uplink_low", out var ul) && ul.ValueKind == JsonValueKind.Number)
                    {
                        var upLow = ul.GetDouble();
                        var upHigh = t.TryGetProperty("uplink_high", out var uh) && uh.ValueKind == JsonValueKind.Number ? uh.GetDouble() : upLow;
                        upMhz = Math.Round((upLow + upHigh) / 2 / 1e6, 4); upHalf = Math.Round((upHigh - upLow) / 2000.0, 1);
                    }
                    rows.Add(new SatNogsRow
                    {
                        Norad = sat.Norad, SatName = sat.Name, Names = sat.Names, Mode = mode, DownlinkMHz = Math.Round(mhz, 4),
                        HalfBandKHz = Math.Round((high - low) / 2000.0, 1),
                        UplinkMHz = upMhz, UplinkHalfBandKHz = upHalf,
                        Invert = t.TryGetProperty("invert", out var inv) && inv.ValueKind == JsonValueKind.True,
                        Description = t.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
                        Service = t.TryGetProperty("service", out var sv) ? sv.GetString() ?? "" : "",
                    });
                }
            rows = rows.OrderBy(r => r.SatName, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.DownlinkMHz).ToList();
            lock (Gate)
            {
                _cache = new Cache { Version = CacheVersion, FetchedUtc = DateTime.UtcNow, Rows = rows };
                try { Directory.CreateDirectory(BaseDir); File.WriteAllText(CachePath, JsonSerializer.Serialize(_cache, Json)); } catch { }
            }
            return rows.Count;
        }

        // ------------------------------------------------------------------ AMSAT status

        // The page is a table: one row per satellite/mode ("AO-123_[FM]"), then 72 cells (6 days x 12 two-hour slots, newest first),
        // coloured by the reports: #648fff active, #ffb000 telemetry/beacon only, #dc267f not heard, #fe6100 conflicting.
        private static readonly Regex RowRx = new(@"<tr>\s*<td[^>]*align=""right""><a[^>]*>([^<]+)</a></td>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex CellRx = new(@"<td width=9 bgcolor=""([^""]+)""", RegexOptions.Compiled);

        /// <summary>Downloads the AMSAT status page. Returns how many satellite/mode rows were read (0 if the page changed shape).</summary>
        public static async Task<int> SyncAmsatAsync()
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
            var html = await http.GetStringAsync("https://www.amsat.org/status/");
            var map = new Dictionary<string, string>();
            foreach (Match m in RowRx.Matches(html))
            {
                var name = m.Groups[1].Value.Trim();
                var cells = CellRx.Matches(m.Groups[2].Value).Select(c => c.Groups[1].Value.ToLowerInvariant().TrimStart('#')).ToList();
                if (cells.Count < 12) continue;
                map[name] = Classify(cells).ToString();
            }
            if (map.Count == 0) return 0;
            lock (Gate)
            {
                _amsat = new AmsatCache { FetchedUtc = DateTime.UtcNow, Status = map };
                try { Directory.CreateDirectory(BaseDir); File.WriteAllText(AmsatPath, JsonSerializer.Serialize(_amsat, Json)); } catch { }
            }
            return map.Count;
        }

        // Active in the last ~3 days -> Active; active earlier in the 6 days -> Recent; only beacon -> Tlm; only "not heard" -> NotHeard.
        private static AmsatState Classify(List<string> cells)
        {
            bool Has(IEnumerable<string> c, string col) => c.Contains(col);
            var recent = cells.Take(36).ToList();
            if (Has(recent, "648fff")) return AmsatState.Active;
            if (Has(cells, "648fff")) return AmsatState.Recent;
            if (Has(cells, "ffb000")) return AmsatState.Tlm;
            if (Has(cells, "dc267f") || Has(cells, "fe6100")) return AmsatState.NotHeard;
            return AmsatState.Unknown;
        }

        private static AmsatState Rank(AmsatState a, AmsatState b)
        {
            static int Score(AmsatState s) => s switch { AmsatState.Active => 4, AmsatState.Recent => 3, AmsatState.Tlm => 2, AmsatState.NotHeard => 1, _ => 0 };
            return Score(a) >= Score(b) ? a : b;
        }

        /// <summary>The best AMSAT state among the status rows that name this satellite (and fit the transmitter's mode).</summary>
        public static AmsatState StateOf(string satName, string names, string mode)
        {
            LoadCaches();
            if (_amsat == null) return AmsatState.Unknown;
            var hay = (satName + "," + names).ToUpperInvariant();
            var best = AmsatState.Unknown; var bestFit = AmsatState.Unknown;
            foreach (var (key, val) in _amsat.Status)
            {
                var cut = key.IndexOf("_[", StringComparison.Ordinal);
                var des = (cut > 0 ? key[..cut] : key).Trim().ToUpperInvariant();
                if (des.Length < 2 || !Regex.IsMatch(hay, @"(?<![A-Z0-9\-])" + Regex.Escape(des) + @"(?![A-Z0-9\-])")) continue;
                var tag = cut > 0 ? key[(cut + 2)..].TrimEnd(']').ToUpperInvariant() : "";
                if (!Enum.TryParse<AmsatState>(val, out var st)) continue;
                best = Rank(best, st);
                var m = mode.ToUpperInvariant();
                var fits = (m is "FM" or "FMN" && tag == "FM") || (m == "SSTV" && tag == "SSTV") || (m is "USB" or "LSB" && tag.Contains('/')) || (m == "CW" && tag is "TLM" or "FM" or "NB");
                if (fits) bestFit = Rank(bestFit, st);
            }
            return bestFit != AmsatState.Unknown ? bestFit : best;
        }

        // ------------------------------------------------------------------ rows -> catalog targets

        /// <summary>Turns the stored rows into HAM targets (one per downlink), skipping the NORAD ids that are already curated.</summary>
        public static List<SatTarget> BuildTargets(ISet<int> skipNorad)
        {
            var list = new List<SatTarget>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Rows)
            {
                if (skipNorad.Contains(r.Norad)) continue;
                var mode = ListenMode(r.Mode);
                if (mode == null) continue;
                var label = r.SatName + " · " + (string.IsNullOrWhiteSpace(r.Description) ? r.Mode : r.Description);
                if (names.Contains(label)) label += " " + r.DownlinkMHz.ToString("0.###", CultureInfo.InvariantCulture);
                if (!names.Add(label)) continue;
                var up = r.UplinkMHz > 0
                    ? " · ↑ " + r.UplinkMHz.ToString("0.####", CultureInfo.InvariantCulture) + (r.UplinkHalfBandKHz > 0 ? $" ±{r.UplinkHalfBandKHz.ToString("0.#", CultureInfo.InvariantCulture)} kHz" : " MHz") + (r.Invert ? Loc.T(" (invertente)", " (inverting)") : "")
                    : "";
                var hint = $"↓ {r.Mode} {r.DownlinkMHz.ToString("0.####", CultureInfo.InvariantCulture)} MHz" + up + (r.Service.Length > 0 && r.Service != "Unknown" ? " · " + r.Service : "") + " · SatNOGS DB";
                list.Add(new SatTarget(label, r.Norad, r.DownlinkMHz, Array.Empty<string>(), SatKind.Leo, hint, hint, 0, mode, r.HalfBandKHz, r.Mode.Equals("SSTV", StringComparison.OrdinalIgnoreCase)));
            }
            return list;
        }
    }
}
