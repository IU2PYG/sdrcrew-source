using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>A satellite from the big archive: just a name and a NORAD id.</summary>
    public sealed record ArchiveHit(int Norad, string Name);

    /// <summary>A satellite the user added from the archive: followed on the sky plot, map and pass list (no frequency).</summary>
    public sealed class CustomSat
    {
        public int Norad { get; set; }
        public string Name { get; set; } = "";
    }

    /// <summary>
    /// The archive of every active satellite (about 16,000): names from CelesTrak's "active" group, kept in a small cache file, and
    /// orbits from SatDump's own TLE file when SatDump is installed (so a satellite can be followed without a download).
    /// </summary>
    public static class SatArchive
    {
        private static readonly string BaseDir = Path.Combine(Rtl433SettingsStore.AppDataDir, "satellite");
        private static readonly string NamesPath = Path.Combine(BaseDir, "archive_names.json");
        private static readonly object Gate = new();
        private static List<ArchiveHit>? _names;
        private static DateTime _namesFetched;

        public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

        private sealed class NamesCache { public DateTime FetchedUtc { get; set; } public List<ArchiveHit> Rows { get; set; } = new(); }

        public static bool HasNames { get { Load(); return _names is { Count: > 0 }; } }
        public static bool Stale { get { Load(); return _names == null || DateTime.UtcNow - _namesFetched > MaxAge; } }
        public static int Count { get { Load(); return _names?.Count ?? 0; } }

        private static void Load()
        {
            lock (Gate)
            {
                if (_names != null) return;
                try
                {
                    if (File.Exists(NamesPath))
                    {
                        var c = JsonSerializer.Deserialize<NamesCache>(File.ReadAllText(NamesPath));
                        if (c != null) { _names = c.Rows; _namesFetched = c.FetchedUtc; }
                    }
                }
                catch { }
            }
        }

        /// <summary>Downloads the list of active satellites (names + NORAD ids). Returns how many.</summary>
        public static async Task<int> SyncAsync()
        {
            try { return await SyncCelesTrakAsync(); }
            catch { return await SyncFromSatNogsAsync(); }     // CelesTrak answers 503 now and then: fall back to the SatNOGS list (fewer satellites)
        }

        // The SatNOGS DB names of the satellites in orbit; kept as "old" so the full CelesTrak list is retried the next day.
        private static async Task<int> SyncFromSatNogsAsync()
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
            var json = await http.GetStringAsync("https://db.satnogs.org/api/satellites/?format=json");
            var rows = new List<ArchiveHit>();
            using (var d = JsonDocument.Parse(json))
                foreach (var s in d.RootElement.EnumerateArray())
                {
                    if (!(s.TryGetProperty("status", out var st) && string.Equals(st.GetString(), "in orbit", StringComparison.OrdinalIgnoreCase))) continue;
                    if (s.TryGetProperty("norad_cat_id", out var nc) && nc.ValueKind == JsonValueKind.Number && nc.GetInt32() > 0 && s.TryGetProperty("name", out var nm) && !string.IsNullOrWhiteSpace(nm.GetString()))
                        rows.Add(new ArchiveHit(nc.GetInt32(), nm.GetString()!.Trim()));
                }
            if (rows.Count == 0) return 0;
            rows = rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
            lock (Gate)
            {
                _names = rows; _namesFetched = DateTime.UtcNow - MaxAge + TimeSpan.FromDays(1);
                try { Directory.CreateDirectory(BaseDir); File.WriteAllText(NamesPath, JsonSerializer.Serialize(new NamesCache { FetchedUtc = _namesFetched, Rows = rows })); } catch { }
            }
            return rows.Count;
        }

        private static async Task<int> SyncCelesTrakAsync()
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
            var csv = await http.GetStringAsync("https://celestrak.org/NORAD/elements/gp.php?GROUP=active&FORMAT=csv");
            var rows = new List<ArchiveHit>();
            int idxName = -1, idxNorad = -1;
            foreach (var line in csv.Split('\n'))
            {
                if (line.Length == 0) continue;
                var f = SplitCsv(line.TrimEnd('\r'));
                if (idxName < 0) { idxName = Array.IndexOf(f, "OBJECT_NAME"); idxNorad = Array.IndexOf(f, "NORAD_CAT_ID"); continue; }
                if (idxName < 0 || idxNorad < 0 || f.Length <= Math.Max(idxName, idxNorad)) continue;
                if (int.TryParse(f[idxNorad], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0) rows.Add(new ArchiveHit(n, f[idxName].Trim()));
            }
            if (rows.Count == 0) return 0;
            rows = rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
            lock (Gate)
            {
                _names = rows; _namesFetched = DateTime.UtcNow;
                try { Directory.CreateDirectory(BaseDir); File.WriteAllText(NamesPath, JsonSerializer.Serialize(new NamesCache { FetchedUtc = _namesFetched, Rows = rows })); } catch { }
            }
            return rows.Count;
        }

        private static string[] SplitCsv(string line)
        {
            var list = new List<string>(); var sb = new StringBuilder(); var q = false;
            foreach (var ch in line)
            {
                if (ch == '"') q = !q;
                else if (ch == ',' && !q) { list.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(ch);
            }
            list.Add(sb.ToString());
            return list.ToArray();
        }

        /// <summary>Satellites whose name contains <paramref name="query"/> (or whose NORAD id starts with it), best matches first.</summary>
        public static IReadOnlyList<ArchiveHit> Search(string query, int max = 40)
        {
            Load();
            var q = (query ?? "").Trim();
            if (q.Length < 2 || _names == null) return Array.Empty<ArchiveHit>();
            var isNum = int.TryParse(q, out _);
            return _names.Where(h => isNum ? h.Norad.ToString(CultureInfo.InvariantCulture).StartsWith(q) : h.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                         .OrderBy(h => h.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                         .Take(max).ToList();
        }

        public static string? NameOf(int norad) { Load(); return _names?.FirstOrDefault(h => h.Norad == norad)?.Name; }
    }

    /// <summary>Orbits out of SatDump's own TLE file (config\satdump_tles.txt): blocks of "designator / line 1 / line 2".</summary>
    public static class SatDumpTles
    {
        private static Dictionary<int, (string L1, string L2)>? _map;
        private static DateTime _loadedFile;
        private static string? _path;
        private static readonly object Gate = new();

        private static IEnumerable<string> Candidates()
        {
            yield return Path.Combine(Satellite.SatelliteEngine.SatDumpDir, "config", "satdump_tles.txt");
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(pf)) yield return Path.Combine(pf, "SatDump", "config", "satdump_tles.txt");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SatDump", "config", "satdump_tles.txt");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SatDump", "config", "satdump_tles.txt");
        }

        public static string? FilePath { get { _path ??= Candidates().FirstOrDefault(File.Exists); return _path; } }

        /// <summary>The file's age, or null if there is no SatDump TLE file.</summary>
        public static TimeSpan? Age => FilePath is { } p ? DateTime.UtcNow - File.GetLastWriteTimeUtc(p) : null;

        public static bool TryGet(int norad, out string l1, out string l2)
        {
            l1 = l2 = "";
            var p = FilePath;
            if (p == null) return false;
            lock (Gate)
            {
                var stamp = File.GetLastWriteTimeUtc(p);
                if (_map == null || stamp != _loadedFile)
                {
                    var map = new Dictionary<int, (string, string)>();
                    try
                    {
                        var lines = File.ReadAllLines(p);
                        for (var i = 0; i + 2 < lines.Length; i++)
                            if (lines[i + 1].StartsWith("1 ") && lines[i + 2].StartsWith("2 ") && lines[i + 1].Length >= 7
                                && int.TryParse(lines[i + 1].AsSpan(2, 5), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                            { map[n] = (lines[i + 1].TrimEnd(), lines[i + 2].TrimEnd()); i += 2; }
                    }
                    catch { }
                    _map = map; _loadedFile = stamp;
                }
                if (_map.TryGetValue(norad, out var v)) { l1 = v.L1; l2 = v.L2; return true; }
                return false;
            }
        }
    }
}
