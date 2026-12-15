using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // Radio ID -> callsign/name lookup for DMR, sourced from RadioID.net's official bulk CSV
    // dump (https://www.radioid.net/database/dumps - "user.csv", ~313k rows, RADIO_ID,CALLSIGN,
    // FIRST_NAME,LAST_NAME,CITY,STATE,COUNTRY). RadioID's own use-restriction notice on that page
    // forbids mirroring/re-publishing the data or reusing it in a competing/commercial service -
    // this class only ever uses it for local, single-user ID resolution inside this receiver app
    // (the same purpose every DMR radio, hotspot, and Brandmeister-adjacent tool downloads this
    // exact file for), never re-serves the raw dataset to anyone else, and re-downloads instead
    // of being bundled/committed as a permanent asset (their own dumps refresh daily).
    //
    // Alongside the users it keeps the two other lists a DMR listener needs, refreshed together on demand
    // (RefreshAllAsync, the "Aggiorna elenchi" button): the repeaters ("ponti") with their IDs from RadioID.net's
    // rptrs.json dump, and the talkgroup names from BrandMeister's public API (radioid.net has no talkgroup list).
    public class DmrUserDirectory
    {
        private const string DownloadUrl = "https://radioid.net/static/user.csv";
        private static readonly TimeSpan MaxCacheAge = TimeSpan.FromDays(1);

        private readonly string _cachePath;
        private readonly ConcurrentDictionary<uint, DmrUserInfo> _byRadioId = new();
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(2) };
        private volatile string _status = "not-loaded";

        private const string RepeatersUrl = "https://radioid.net/static/rptrs.json";
        private const string TalkgroupsUrl = "https://api.brandmeister.network/v2/talkgroup";
        private readonly string _repeatersPath, _talkgroupsPath;
        private readonly SemaphoreSlim _refreshLock = new(1, 1);
        private volatile Dictionary<uint, string> _talkgroups = new();
        private volatile IReadOnlyList<DmrRepeaterInfo> _repeaters = Array.Empty<DmrRepeaterInfo>();
        private volatile Dictionary<uint, DmrRepeaterInfo> _repeaterById = new();
        private volatile string _extraStatus = Loc.T("non caricati", "not loaded");

        public int TalkgroupCount => _talkgroups.Count;
        public int RepeaterCount => _repeaters.Count;
        public string ExtraStatus => _extraStatus;
        public bool IsRefreshing { get; private set; }
        public IReadOnlyList<DmrRepeaterInfo> Repeaters => _repeaters;
        public IEnumerable<KeyValuePair<uint, string>> Talkgroups => _talkgroups;
        public event Action? Refreshed;

        public int Count => _byRadioId.Count;
        public string Status => _status;

        public DmrUserDirectory()
        {
            var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
            Directory.CreateDirectory(dataDir);
            _cachePath = Path.Combine(dataDir, "dmr_users.csv");
            _repeatersPath = Path.Combine(dataDir, "dmr_repeaters.json");
            _talkgroupsPath = Path.Combine(dataDir, "dmr_talkgroups.json");
            _ = EnsureLoadedAsync();
        }

        public bool TryLookup(uint radioId, out DmrUserInfo info) => _byRadioId.TryGetValue(radioId, out info!);
        public bool TryLookupTalkgroup(uint id, out string name) => _talkgroups.TryGetValue(id, out name!);
        public bool TryLookupRepeater(uint id, out DmrRepeaterInfo info) => _repeaterById.TryGetValue(id, out info!);

        private async Task EnsureLoadedAsync()
        {
            try
            {
                var needsDownload = !File.Exists(_cachePath) ||
                                     DateTime.UtcNow - File.GetLastWriteTimeUtc(_cachePath) > MaxCacheAge;
                if (needsDownload)
                {
                    _status = "downloading";
                    Console.WriteLine("[DMR directory] scaricamento user.csv da radioid.net...");
                    var bytes = await _http.GetByteArrayAsync(DownloadUrl);
                    await File.WriteAllBytesAsync(_cachePath, bytes);
                    Console.WriteLine($"[DMR directory] scaricati {bytes.Length / 1024 / 1024}MB, salvati in {_cachePath}");
                }

                ParseCache();
                await EnsureExtraListsAsync();
            }
            catch (Exception ex)
            {
                _status = $"error: {ex.Message}";
                Console.WriteLine($"[DMR directory] impossibile scaricare/caricare user.csv: {ex.Message}");
                // A stale cache is still far more useful than nothing - fall back to it if the
                // download itself failed (e.g. offline) but a previous copy exists on disk.
                if (File.Exists(_cachePath) && _byRadioId.IsEmpty)
                {
                    try { ParseCache(); } catch { /* give up quietly, lookups just miss */ }
                }
            }
        }

        // First run (no cached copy yet): download the repeater and talkgroup lists too; afterwards they only change on
        // an explicit RefreshAllAsync, so an existing cache is just loaded.
        private async Task EnsureExtraListsAsync()
        {
            try
            {
                if (!File.Exists(_talkgroupsPath)) await DownloadAsync(TalkgroupsUrl, _talkgroupsPath);
                if (!File.Exists(_repeatersPath)) await DownloadAsync(RepeatersUrl, _repeatersPath);
                LoadExtra();
            }
            catch (Exception ex)
            {
                _extraStatus = Loc.T($"errore: {ex.Message}", $"error: {ex.Message}");
                Console.WriteLine($"[DMR directory] ponti/talkgroup: {ex.Message}");
                try { LoadExtra(); } catch { /* whatever is cached is all there is */ }
            }
        }

        private async Task DownloadAsync(string url, string path)
        {
            // download to a temp file first: a failed or truncated transfer must not destroy the copy that works
            var tmp = path + ".tmp";
            var bytes = await _http.GetByteArrayAsync(url);
            await File.WriteAllBytesAsync(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }

        // Force-downloads all three lists again (users, repeaters, talkgroups). Each list keeps its previous copy when
        // its own download fails. Returns a one-line report.
        public async Task<string> RefreshAllAsync()
        {
            if (!await _refreshLock.WaitAsync(0)) return Loc.T("Aggiornamento già in corso.", "Update already in progress.");
            IsRefreshing = true;
            var report = new List<string>();
            try
            {
                var previousStatus = _status;
                _status = "downloading";
                try
                {
                    await DownloadAsync(DownloadUrl, _cachePath);
                    ParseCache();
                    report.Add(Loc.T($"nominativi {_byRadioId.Count:N0}", $"callsigns {_byRadioId.Count:N0}"));
                }
                catch (Exception ex) { report.Add(Loc.T("nominativi: errore (", "callsigns: error (") + ex.Message + ")"); _status = previousStatus; }

                try { await DownloadAsync(TalkgroupsUrl, _talkgroupsPath); }
                catch (Exception ex) { report.Add(Loc.T("talkgroup: errore (", "talkgroups: error (") + ex.Message + ")"); }
                try { await DownloadAsync(RepeatersUrl, _repeatersPath); }
                catch (Exception ex) { report.Add(Loc.T("ponti: errore (", "repeaters: error (") + ex.Message + ")"); }
                try
                {
                    LoadExtra();
                    report.Add(Loc.T($"talkgroup {TalkgroupCount:N0}", $"talkgroups {TalkgroupCount:N0}"));
                    report.Add(Loc.T(Loc.T($"ponti {RepeaterCount:N0}", $"repeaters {RepeaterCount:N0}"), $"repeaters {RepeaterCount:N0}"));
                }
                catch (Exception ex) { report.Add(Loc.T("elenchi: errore (", "lists: error (") + ex.Message + ")"); }
                return Loc.T("Aggiornati: ", "Updated: ") + string.Join(", ", report);
            }
            finally
            {
                IsRefreshing = false;
                _refreshLock.Release();
                Refreshed?.Invoke();
            }
        }

        // ----- personal list: the user's own repeaters, talkgroups and callsigns -----
        // A plain text file (comma separated, '#' starts a comment) that wins over the downloaded lists and survives every update:
        //   tg,<id>,<name>
        //   user,<radio id>,<callsign>,<name>,<city>
        //   repeater,<id>,<callsign>,<downlink MHz>,<offset MHz>,<colour code>,<city>
        private static readonly string PersonalPath = Path.Combine(AppPaths.UserDataDir, "dmr_personal.csv");
        public string PersonalListPath => PersonalPath;
        public int PersonalCount { get; private set; }
        private readonly object _personalLock = new();

        /// <summary>Creates the personal list with a commented template when it does not exist yet, and returns its path.</summary>
        public string EnsurePersonalList()
        {
            try
            {
                if (!File.Exists(PersonalPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(PersonalPath)!);
                    File.WriteAllText(PersonalPath,
                        "# SDRCrew - elenco personale DMR / personal DMR list\n" +
                        "# Una riga per voce, campi separati da virgola / one entry per line, comma separated\n" +
                        "#   tg,<id>,<nome/name>\n" +
                        "#   user,<radio id>,<nominativo/callsign>,<nome/name>,<citta'/city>\n" +
                        "#   repeater,<id>,<nominativo/callsign>,<MHz>,<offset MHz>,<color code>,<citta'/city>\n" +
                        "# Esempi / examples:\n" +
                        "# tg,22200,Mio gruppo locale\n" +
                        "# user,2221234,IU2XYZ,Mario,Bergamo\n" +
                        "# repeater,222123,IR2ABC,438.8,-7.6,1,Bergamo\n");
                }
            }
            catch { /* the path is still returned, opening it will just fail */ }
            return PersonalPath;
        }

        /// <summary>Parses personal-list text into the three kinds of entries; bad lines are skipped.</summary>
        public static (Dictionary<uint, string> Tg, List<DmrUserInfo> Users, List<DmrRepeaterInfo> Repeaters) ParsePersonal(IEnumerable<string> lines)
        {
            var tg = new Dictionary<uint, string>(); var users = new List<DmrUserInfo>(); var reps = new List<DmrRepeaterInfo>();
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var f = line.Split(',').Select(x => x.Trim()).ToArray();
                if (f.Length < 3 || !uint.TryParse(f[1], out var id)) continue;
                string At(int i) => i < f.Length ? f[i] : "";
                switch (f[0].ToLowerInvariant())
                {
                    case "tg": case "talkgroup": tg[id] = string.Join(", ", f.Skip(2)); break;
                    case "user": case "utente":
                        users.Add(new DmrUserInfo { RadioId = id, Callsign = At(2), FirstName = At(3), LastName = "", City = At(4), State = "", Country = "" }); break;
                    case "repeater": case "ponte":
                        double.TryParse(At(3), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz);
                        double.TryParse(At(4), NumberStyles.Float, CultureInfo.InvariantCulture, out var off);
                        var cc = int.TryParse(At(5), out var c) ? c : -1;
                        reps.Add(new DmrRepeaterInfo(id, At(2), mhz, off, cc, At(6), "", "", Loc.T("personale", "personal"), "")); break;
                }
            }
            return (tg, users, reps);
        }

        /// <summary>Reads the personal list again and lays it over the downloaded lists. Returns how many entries it holds.</summary>
        public int ReloadPersonal()
        {
            lock (_personalLock)
            {
                var n = 0;
                try
                {
                    if (File.Exists(PersonalPath))
                    {
                        var (tg, users, reps) = ParsePersonal(File.ReadAllLines(PersonalPath));
                        if (tg.Count > 0) { var m = new Dictionary<uint, string>(_talkgroups); foreach (var p in tg) m[p.Key] = p.Value; _talkgroups = m; }
                        foreach (var u in users) _byRadioId[u.RadioId] = u;
                        if (reps.Count > 0)
                        {
                            var ids = reps.Select(r => r.Id).ToHashSet();
                            var merged = _repeaters.Where(r => !ids.Contains(r.Id)).Concat(reps).ToList();
                            _repeaters = merged; _repeaterById = merged.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
                        }
                        n = tg.Count + users.Count + reps.Count;
                    }
                }
                catch (Exception ex) { Console.WriteLine($"[DMR directory] elenco personale: {ex.Message}"); }
                PersonalCount = n;
                Refreshed?.Invoke();
                return n;
            }
        }

        private void LoadExtra()
        {
            if (File.Exists(_talkgroupsPath))
            {
                var tgs = new Dictionary<uint, string>();
                using var doc = JsonDocument.Parse(File.ReadAllBytes(_talkgroupsPath));
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (uint.TryParse(p.Name, out var id) && p.Value.ValueKind == JsonValueKind.String)
                        tgs[id] = p.Value.GetString() ?? "";
                _talkgroups = tgs;
            }
            if (File.Exists(_repeatersPath))
            {
                var list = new List<DmrRepeaterInfo>();
                using var doc = JsonDocument.Parse(File.ReadAllBytes(_repeatersPath));
                foreach (var r in doc.RootElement.GetProperty("rptrs").EnumerateArray())
                {
                    string Str(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    if (!r.TryGetProperty("id", out var idEl) || !idEl.TryGetUInt32(out var id)) continue;
                    var cc = r.TryGetProperty("color_code", out var ccEl) && ccEl.TryGetInt32(out var c) ? c : -1;
                    double.TryParse(Str("frequency"), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz);
                    double.TryParse(Str("offset"), NumberStyles.Float, CultureInfo.InvariantCulture, out var offset);
                    list.Add(new DmrRepeaterInfo(id, Str("callsign"), mhz, offset, cc, Str("city"), Str("state"), Str("country"),
                        Str("ipsc_network"), Str("status")));
                }
                _repeaterById = list.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
                _repeaters = list;
            }
            ReloadPersonal();
            _extraStatus = Loc.T($"{RepeaterCount:N0} ponti, {TalkgroupCount:N0} talkgroup", $"{RepeaterCount:N0} repeaters, {TalkgroupCount:N0} talkgroups");
        }

        private void ParseCache()
        {
            using var reader = new StreamReader(_cachePath);
            reader.ReadLine(); // header: RADIO_ID,CALLSIGN,FIRST_NAME,LAST_NAME,CITY,STATE,COUNTRY
            string? line;
            var count = 0;
            while ((line = reader.ReadLine()) != null)
            {
                var fields = SplitCsvLine(line);
                if (fields.Length < 7) continue;
                if (!uint.TryParse(fields[0], out var radioId)) continue;
                _byRadioId[radioId] = new DmrUserInfo
                {
                    RadioId = radioId,
                    Callsign = fields[1],
                    FirstName = fields[2],
                    LastName = fields[3],
                    City = fields[4],
                    State = fields[5],
                    Country = fields[6],
                };
                count++;
            }
            _status = $"loaded ({count})";
            Console.WriteLine($"[DMR directory] {count} radio ID caricati in memoria.");
        }

        // RadioID's user.csv has no quoted/escaped fields in practice (names are plain text, no
        // embedded commas observed across the real dump) - a plain Split is enough and avoids
        // pulling in a CSV library for one file with a known-simple shape.
        private static string[] SplitCsvLine(string line) => line.Split(',');
    }

    public struct DmrUserInfo
    {
        public uint RadioId;
        public string Callsign;
        public string FirstName;
        public string LastName;
        public string City;
        public string State;
        public string Country;
    }

    // One repeater from RadioID.net's rptrs.json (FrequencyMHz is the downlink; OffsetMHz is the uplink shift).
    public record DmrRepeaterInfo(uint Id, string Callsign, double FrequencyMHz, double OffsetMHz, int ColorCode,
        string City, string State, string Country, string Network, string Status);
}
