using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Places
{
    /// <summary>A port or other maritime place with coordinates, from the UN/LOCODE list.</summary>
    public sealed record Place(string Code, string Name, string AsciiName, double Lat, double Lon, string Functions, string Status)
    {
        public string Country => Code.Length >= 2 ? Code[..2] : "";
        /// <summary>The three-letter part of the code ("RAN" of "ITRAN").</summary>
        public string Location => Code.Length > 2 ? Code[2..] : "";
        public bool IsPort => Functions.Length > 0 && Functions[0] == '1';
        public bool IsOffshore => Functions.Length > 6 && Functions[6] == '7';
        public bool HasAirport => Functions.Length > 3 && Functions[3] == '4';

        public string CountryName
        {
            get { try { return Loc.Country(new RegionInfo(Country).EnglishName); } catch { return Country; } }
        }

        /// <summary>What the place offers, in words ("porto, ferrovia, strada, aeroporto...").</summary>
        public string FunctionText
        {
            get
            {
                var parts = new List<string>();
                void Add(int i, char c, string it, string en) { if (Functions.Length > i && Functions[i] == c) parts.Add(Loc.T(it, en)); }
                Add(0, '1', "porto", "port"); Add(1, '2', "stazione ferroviaria", "rail terminal"); Add(2, '3', "terminal stradale", "road terminal");
                Add(3, '4', "aeroporto", "airport"); Add(4, '5', "ufficio postale", "postal exchange"); Add(5, '6', "multimodale", "multimodal");
                Add(6, '7', "installazione fissa (piattaforma)", "fixed installation (platform)"); Add(7, 'B', "valico di frontiera", "border crossing");
                return string.Join(", ", parts);
            }
        }
    }

    /// <summary>
    /// A small offline database of ports and maritime places (the UN/LOCODE entries that are ports or offshore installations and have
    /// coordinates, about 12,000), kept in AppData. It is downloaded on request (the UNECE list, through the open "datasets/un-locode"
    /// mirror) and works without Internet afterwards. It resolves the destination written in AIS messages to a place.
    /// </summary>
    public static class PlaceDb
    {
        public const string SourceUrl = "https://raw.githubusercontent.com/datasets/un-locode/main/data/code-list.csv";
        /// <summary>For tests: use another file instead of the one in AppData.</summary>
        public static string? PathOverride { get; set; }
        public static string FilePath => PathOverride ?? Path.Combine(Rtl433SettingsStore.AppDataDir, "places.tsv");

        private static readonly object Lock = new();
        private static List<Place>? _all;
        private static Dictionary<string, Place>? _byCode;
        private static Dictionary<string, List<Place>>? _byName;

        public static event Action? Changed;

        /// <summary>True when there are ports to show: the built-in lists (World Port Index, Italian register) are always there, the UN/LOCODE download only adds to them.</summary>
        public static bool Exists => PathOverride != null ? File.Exists(FilePath) : All().Count > 0;
        public static int Count => All().Count;
        public static DateTime? UpdatedUtc => File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : null;

        public static IReadOnlyList<Place> All()
        {
            lock (Lock)
            {
                if (_all != null) return _all;
                var list = new List<Place>();
                try
                {
                    if (PathOverride != null && File.Exists(FilePath))      // the UN/LOCODE download is no longer used (it brought thousands of doubtful places); only tests read a file
                        foreach (var line in File.ReadLines(FilePath, Encoding.UTF8))
                        {
                            if (line.Length == 0 || line[0] == '#') continue;
                            var f = line.Split('\t');
                            if (f.Length < 7) continue;
                            if (!double.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var la)
                                || !double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var lo)) continue;
                            list.Add(new Place(f[0], f[1], f[2], la, lo, f[5], f[6]));
                        }
                }
                catch { /* a damaged file: start empty, the user can download again */ }
                if (PathOverride == null) { var surveyed = new HashSet<string>(StringComparer.OrdinalIgnoreCase); ApplyWorldPortIndex(list, surveyed); ApplyItalianRegister(list, surveyed, out var pending); ApplyOsmHarbours(list, surveyed, pending); ApplyUserPositions(list); }
                _all = list;
                _byCode = new Dictionary<string, Place>(StringComparer.OrdinalIgnoreCase);
                _byName = new Dictionary<string, List<Place>>(StringComparer.Ordinal);
                foreach (var p in list)
                {
                    _byCode[p.Code] = p;
                    var key = Normalize(p.AsciiName);
                    if (!_byName.TryGetValue(key, out var l)) _byName[key] = l = new List<Place>();
                    l.Add(p);
                }
                return list;
            }
        }

        /// <summary>
        /// The UN/LOCODE coordinates are often the town centre (a square, a road), not the harbour. The World Port Index (NGA Pub. 150, public domain)
        /// puts every port at its entrance or main basin: its position replaces the LOCODE one for the same code, and the ports that LOCODE does not
        /// list as ports (or does not have at all) are added. The list is part of the program, so it also works without the UN/LOCODE download.
        /// </summary>
        private static void ApplyWorldPortIndex(List<Place> list, HashSet<string> surveyed)
        {
            try
            {
                using var s = typeof(PlaceDb).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Places.wpi_positions.tsv");
                if (s == null) return;
                var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < list.Count; i++) index[list[i].Code] = i;
                using var r = new StreamReader(s, Encoding.UTF8);
                string? line;
                while ((line = r.ReadLine()) != null)
                {
                    if (line.Length == 0 || line[0] == '#') continue;
                    var f = line.Split('	');
                    if (f.Length < 4 || !double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var la)
                        || !double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var lo)) continue;
                    surveyed.Add(f[0]);
                    if (index.TryGetValue(f[0], out var at))
                    {
                        var old = list[at];
                        list[at] = old with { Lat = la, Lon = lo, Functions = old.Functions.Length > 0 && old.Functions[0] == '1' ? old.Functions : "1" + (old.Functions.Length > 1 ? old.Functions[1..] : "------") };
                    }
                    else { index[f[0]] = list.Count; list.Add(new Place(f[0], f[3], f[3], la, lo, "1------", "WP")); }
                }
            }
            catch { /* the overlay is an improvement, never a reason to fail */ }
        }

        /// <summary>
        /// The Italian ports register of the Ministry (MIT Open Data, 351 ports). A position that is not rounded to the minute is a surveyed one
        /// and replaces the others; a rounded one (a town position) is only used for a port that has no position yet.
        /// </summary>
        private static void ApplyItalianRegister(List<Place> list, HashSet<string> surveyed, out List<(string Code, string Name)> pending)
        {
            pending = new List<(string, string)>();
            try
            {
                using var s = typeof(PlaceDb).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Places.mit_porti.tsv");
                if (s == null) return;
                var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < list.Count; i++) index[list[i].Code] = i;
                using var r = new StreamReader(s, Encoding.UTF8);
                string? line;
                while ((line = r.ReadLine()) != null)
                {
                    if (line.Length == 0 || line[0] == '#') continue;
                    var f = line.Split('	');
                    if (f.Length < 5) continue;
                    if (f[1].Length == 0) { pending.Add((f[0], f[3])); continue; }                 // in the register, but without a position
                    if (!double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var la)
                        || !double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var lo)) continue;
                    var precise = f[4] == "1"; if (precise) surveyed.Add(f[0]);
                    if (index.TryGetValue(f[0], out var at)) { if (precise) list[at] = list[at] with { Lat = la, Lon = lo, Functions = list[at].Functions.Length > 0 && list[at].Functions[0] == '1' ? list[at].Functions : "1------" }; }
                    else { index[f[0]] = list.Count; list.Add(new Place(f[0], f[3], f[3], la, lo, "1------", "MIT")); }
                }
            }
            catch { }
        }

        /// <summary>
        /// Italian ports whose position is only a town position (rounded to the minute, often on a road) are moved to the OpenStreetMap harbour or marina
        /// of the same name within 6 km; the ports of the Ministry register without any position are placed the same way when the name finds one place.
        /// </summary>
        private static void ApplyOsmHarbours(List<Place> list, HashSet<string> surveyed, List<(string Code, string Name)> pending)
        {
            try
            {
                using var s = typeof(PlaceDb).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Places.osm_harbours.tsv");
                if (s == null) return;
                var osm = new List<(string Key, double Lat, double Lon)>();
                using (var r = new StreamReader(s, Encoding.UTF8))
                {
                    string? line;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        var f = line.Split('	');
                        if (f.Length < 3 || !double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var la) || !double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var lo)) continue;
                        osm.Add((Normalize(f[0]), la, lo));
                    }
                }
                static bool Match(string osmKey, string name) => name.Length >= 4 && (osmKey.Contains(name, StringComparison.Ordinal) || (osmKey.Length >= 6 && name.Contains(osmKey, StringComparison.Ordinal)));
                for (var i = 0; i < list.Count; i++)
                {
                    var p = list[i];
                    if (p.Country != "IT" || !p.IsPort || surveyed.Contains(p.Code)) continue;
                    var name = Normalize(p.AsciiName); (string Key, double Lat, double Lon)? best = null; var bestD = 6.0;
                    foreach (var o in osm) { if (Math.Abs(o.Lat - p.Lat) > 0.07 || !Match(o.Key, name)) continue; var d = Km(p.Lat, p.Lon, o.Lat, o.Lon); if (d < bestD) { bestD = d; best = o; } }
                    if (best is { } b) list[i] = p with { Lat = b.Lat, Lon = b.Lon };
                }
                var have = new HashSet<string>(list.Select(x => x.Code), StringComparer.OrdinalIgnoreCase);
                foreach (var (code, nm) in pending)
                {
                    if (have.Contains(code)) continue;
                    var name = Normalize(nm); var hits = osm.Where(o => Match(o.Key, name)).ToList();
                    if (hits.Count == 0) continue;
                    var first = hits[0]; if (hits.Any(h => Km(first.Lat, first.Lon, h.Lat, h.Lon) > 6)) continue;   // the name stands for several places: do not guess
                    list.Add(new Place(code, nm, nm, hits.Average(h => h.Lat), hits.Average(h => h.Lon), "1------", "OSM"));
                }
            }
            catch { }
        }

        // ------------------------------------------------------------------ positions moved by the user
        public static string UserFilePath => Path.Combine(Rtl433SettingsStore.AppDataDir, "port_positions.tsv");
        private static Dictionary<string, (double Lat, double Lon)>? _user;

        private static Dictionary<string, (double Lat, double Lon)> LoadUser()
        {
            var d = new Dictionary<string, (double, double)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (PathOverride == null && File.Exists(UserFilePath))
                    foreach (var line in File.ReadLines(UserFilePath, Encoding.UTF8))
                    {
                        var f = line.Split('	');
                        if (f.Length >= 3 && double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var la) && double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var lo)) d[f[0]] = (la, lo);
                    }
            }
            catch { }
            return d;
        }

        private static void ApplyUserPositions(List<Place> list)
        {
            _user = LoadUser();
            if (_user.Count == 0) return;
            for (var i = 0; i < list.Count; i++) if (_user.TryGetValue(list[i].Code, out var u)) list[i] = list[i] with { Lat = u.Lat, Lon = u.Lon };
        }

        /// <summary>True when the position of this port was moved by the user.</summary>
        public static bool IsMovedByUser(string code) { All(); return _user != null && _user.ContainsKey(code); }

        /// <summary>The user puts a port where it really is; the choice is kept in AppData and wins over every list.</summary>
        public static void SetUserPosition(string code, double lat, double lon)
        {
            All(); var d = new Dictionary<string, (double, double)>(_user ?? new(), StringComparer.OrdinalIgnoreCase) { [code] = (lat, lon) };
            SaveUser(d);
        }

        /// <summary>Back to the position of the built-in lists.</summary>
        public static void ClearUserPosition(string code)
        {
            All(); var d = new Dictionary<string, (double, double)>(_user ?? new(), StringComparer.OrdinalIgnoreCase); d.Remove(code);
            SaveUser(d);
        }

        private static void SaveUser(Dictionary<string, (double Lat, double Lon)> d)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(UserFilePath)!);
                File.WriteAllLines(UserFilePath, d.OrderBy(k => k.Key).Select(k => string.Join('	', k.Key, k.Value.Lat.ToString("0.00000", CultureInfo.InvariantCulture), k.Value.Lon.ToString("0.00000", CultureInfo.InvariantCulture))), new UTF8Encoding(false));
            }
            catch { }
            lock (Lock) { _all = null; _byCode = null; _byName = null; }
            Changed?.Invoke();
        }

        public static Place? ByCode(string code) { All(); return _byCode!.TryGetValue(code.Replace(" ", ""), out var p) ? p : null; }

        public static string Normalize(string s)
        {
            var d = s.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(d.Length);
            foreach (var c in d)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                sb.Append(char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : ' ');
            }
            return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }

        /// <summary>Places whose name or code matches every word of <paramref name="query"/>, names that start with it first.</summary>
        public static List<Place> Search(string query, int limit = 40)
        {
            var q = Normalize(query);
            if (q.Length < 2) return new List<Place>();
            var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var hits = new List<(int Rank, Place P)>();
            foreach (var p in All())
            {
                var n = Normalize(p.AsciiName);
                var code = p.Code;
                int rank;
                if (code.Equals(q.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)) rank = 0;
                else if (n == q) rank = 1;
                else if (n.StartsWith(q, StringComparison.Ordinal)) rank = 2;
                else if (words.All(w => n.Contains(w, StringComparison.Ordinal))) rank = 3;
                else continue;
                hits.Add((rank * 2 + (p.IsPort ? 0 : 1), p));
            }
            return hits.OrderBy(h => h.Rank).ThenBy(h => h.P.AsciiName, StringComparer.Ordinal).Take(limit).Select(h => h.P).ToList();
        }

        /// <summary>The places inside a rectangle, at most <paramref name="max"/> of them (ports first).</summary>
        public static List<Place> InBox(double south, double west, double north, double east, int max)
        {
            var list = new List<Place>();
            foreach (var p in All())
            {
                if (p.Lat < south || p.Lat > north) continue;
                if (west <= east ? (p.Lon < west || p.Lon > east) : (p.Lon < west && p.Lon > east)) continue;
                list.Add(p);
            }
            return list.OrderByDescending(p => p.IsPort).Take(max).ToList();
        }

        /// <summary>
        /// The place a destination written by a ship ("ITRAN", "IT RAN", "RAVENNA", "GENOA &gt; ANCONA") stands for, or null when the
        /// text is not a clear place (empty, "FOR ORDERS", an ambiguous name). Of a route the last place counts.
        /// </summary>
        public static Place? Resolve(string? destination, double? nearLat = null, double? nearLon = null)
        {
            if (string.IsNullOrWhiteSpace(destination)) return null;
            var parts = destination.Split(new[] { '>', '=', '-', '/', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0) return null;
            var last = parts[^1].Replace("@", "").Trim();
            if (last.Length < 2) return null;
            All();
            var compact = last.Replace(" ", "").ToUpperInvariant();
            if (compact.Length == 5 && compact.All(char.IsLetterOrDigit) && _byCode!.TryGetValue(compact, out var byCode)) return byCode;
            var key = Normalize(last);
            if (_byName!.TryGetValue(key, out var same))
            {
                var ports = same.Where(p => p.IsPort).ToList();
                if (ports.Count == 0) return same.Count == 1 ? same[0] : null;
                if (ports.Count == 1) return ports[0];
                // several ports with the same name: the one that offers most (rail, road, airport...) is the big one a ship means; a tie stays unresolved
                var ranked = ports.OrderByDescending(p => p.Functions.Count(c => c != '-')).ThenByDescending(p => p.Status == "AI" || p.Status == "AA" ? 1 : 0).ToList();
                var top = ranked[0].Functions.Count(c => c != '-');
                if (!(ranked.Count > 1 && ranked[1].Functions.Count(c => c != '-') == top)) return ranked[0];
                // a tie: with the ship's position, the nearest of them (a ship does not sail for the other side of the world)
                if (nearLat is double la && nearLon is double lo)
                {
                    var best = ports.OrderBy(p => Km(la, lo, p.Lat, p.Lon)).First();
                    if (Km(la, lo, best.Lat, best.Lon) < 3000) return best;
                }
                return null;
            }
            return null;
        }

        /// <summary>The place nearest to a position, and its distance in kilometres, among the ports.</summary>
        public static (Place Place, double Km)? Nearest(double lat, double lon, double maxKm = 60)
        {
            Place? best = null; var bestD = double.MaxValue;
            foreach (var p in All())
            {
                if (!p.IsPort) continue;
                if (Math.Abs(p.Lat - lat) > 1.5) continue;
                var d = Km(lat, lon, p.Lat, p.Lon);
                if (d < bestD) { bestD = d; best = p; }
            }
            return best != null && bestD <= maxKm ? (best, bestD) : null;
        }

        private static double Km(double la1, double lo1, double la2, double lo2)
        {
            double r = 6371, dLa = (la2 - la1) * Math.PI / 180, dLo = (lo2 - lo1) * Math.PI / 180;
            var a = Math.Sin(dLa / 2) * Math.Sin(dLa / 2) + Math.Cos(la1 * Math.PI / 180) * Math.Cos(la2 * Math.PI / 180) * Math.Sin(dLo / 2) * Math.Sin(dLo / 2);
            return 2 * r * Math.Asin(Math.Min(1, Math.Sqrt(a)));
        }

        // ------------------------------------------------------------------ download and build
        /// <summary>"4230N 00131E" to degrees; false for an empty or invalid value.</summary>
        public static bool TryCoordinates(string? text, out double lat, out double lon)
        {
            lat = lon = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || parts[0].Length != 5 || parts[1].Length != 6) return false;
            if (!int.TryParse(parts[0].AsSpan(0, 2), out var ld) || !int.TryParse(parts[0].AsSpan(2, 2), out var lm)
                || !int.TryParse(parts[1].AsSpan(0, 3), out var od) || !int.TryParse(parts[1].AsSpan(3, 2), out var om)) return false;
            var ns = parts[0][4]; var ew = parts[1][5];
            if ((ns != 'N' && ns != 'S') || (ew != 'E' && ew != 'W') || ld > 90 || lm > 59 || od > 180 || om > 59) return false;
            lat = (ld + lm / 60.0) * (ns == 'S' ? -1 : 1);
            lon = (od + om / 60.0) * (ew == 'W' ? -1 : 1);
            return true;
        }

        /// <summary>Splits one CSV record (quotes, doubled quotes inside quotes).</summary>
        public static List<string> SplitCsv(string line)
        {
            var f = new List<string>(); var sb = new StringBuilder(); var q = false;
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (q) { if (c == '"') { if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else q = false; } else sb.Append(c); }
                else if (c == '"') q = true;
                else if (c == ',') { f.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
            f.Add(sb.ToString());
            return f;
        }

        /// <summary>Builds the compact file from the UN/LOCODE CSV text; returns the number of places kept.</summary>
        public static int Build(TextReader csv, string path)
        {
            var header = SplitCsv(csv.ReadLine() ?? "");
            int Idx(string n) => header.IndexOf(n);
            int iCh = Idx("Change"), iCo = Idx("Country"), iLo = Idx("Location"), iNa = Idx("Name"), iAs = Idx("NameWoDiacritics"),
                iSt = Idx("Status"), iFu = Idx("Function"), iCr = Idx("Coordinates");
            if (iCo < 0 || iLo < 0 || iNa < 0 || iCr < 0 || iFu < 0) throw new InvalidDataException("not a UN/LOCODE list");
            var rows = new List<string>();
            string? line;
            while ((line = csv.ReadLine()) != null)
            {
                var f = SplitCsv(line);
                if (f.Count < header.Count - 1) continue;
                if (iCh >= 0 && f[iCh] == "X") continue;                                   // removed entry
                var fn = f[iFu];
                if (fn.Length < 7 || (fn[0] != '1' && fn[6] != '7')) continue;           // ports and offshore installations only
                var st = iSt >= 0 ? f[iSt] : "";
                if (st is "XX" or "QQ" or "RR") continue;                                // to be removed / not approved
                if (f[iLo].Length != 3 || f[iCo].Length != 2) continue;
                if (!TryCoordinates(f[iCr], out var la, out var lo)) continue;
                var ascii = iAs >= 0 && f[iAs].Length > 0 ? f[iAs] : f[iNa];
                rows.Add(string.Join('\t', f[iCo] + f[iLo], f[iNa], ascii, la.ToString("0.0000", CultureInfo.InvariantCulture), lo.ToString("0.0000", CultureInfo.InvariantCulture), fn, st));
            }
            var sb = new StringBuilder();
            sb.Append("# UN/LOCODE (UNECE), ports and offshore installations with coordinates, built by SDRCrew on ").Append(DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("# Source: ").Append(SourceUrl).Append(" - (c) UNECE, UN/LOCODE; columns: code, name, ascii name, lat, lon, functions, status\n");
            foreach (var r in rows) sb.Append(r).Append('\n');
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            File.Move(tmp, path, true);
            return rows.Count;
        }

        /// <summary>Downloads the UN/LOCODE list and rebuilds the local file. Only the request for the public file leaves the computer.</summary>
        public static async Task<int> UpdateAsync(CancellationToken ct = default)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew-places");
            using var resp = await http.GetAsync(SourceUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var n = Build(reader, FilePath);
            lock (Lock) { _all = null; _byCode = null; _byName = null; }
            Changed?.Invoke();
            return n;
        }
    }
}
