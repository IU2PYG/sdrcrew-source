using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using One_Sgp4;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Satellite
{
    public sealed class SatSettings
    {
        public int DeviceIndex { get; set; }
        /// <summary>Passes tab: share of the height taken by the pass list and trajectory above the map (the rest is the map).</summary>
        public double PassesSplit { get; set; } = 0.40;
        public int MinElevationDeg { get; set; } = 15;
        public bool GainAuto { get; set; }
        public int GainTenthsDb { get; set; } = 400;
        public bool RtlAgc { get; set; }
        public int PpmError { get; set; }
        public bool AutoRecord { get; set; }
        public bool KeepRaw { get; set; }
        /// <summary>Share the AX.25 frames received from satellites with SatNOGS DB (off by default; needs a station name).</summary>
        public bool SatNogsUpload { get; set; }
        public string SatNogsStation { get; set; } = "";
        public string SatNogsToken { get; set; } = "";
        /// <summary>Delete a finished pass whose pictures are all blank (nothing but the noise floor), unless the raw IQ is kept.</summary>
        public bool AutoDeleteBlank { get; set; } = true;
        /// <summary>A capture stops (and a continuous one ends) when the disk has less than this many GB free.</summary>
        public int MinFreeGB { get; set; } = 5;
        /// <summary>NORAD ids of the low-orbit satellites to follow.</summary>
        public List<int> Targets { get; set; } = new() { 57166, 59051 };
        /// <summary>Per satellite name: a frequency (MHz) that replaces the catalog one.</summary>
        public Dictionary<string, double> FreqMHz { get; set; } = new();
        /// <summary>Per satellite name: the decoding mode id, or "auto" to try every mode of the satellite.</summary>
        public Dictionary<string, string> ModeChoice { get; set; } = new();
        /// <summary>Minutes of a capture of a geostationary satellite.</summary>
        public int GeoMinutes { get; set; } = 15;
        /// <summary>Hamlib rotctld (TCP, default 4533): the antenna follows the satellite while it is above the horizon.</summary>
        public bool RotatorEnabled { get; set; }
        public string RotatorHost { get; set; } = "127.0.0.1";
        public int RotatorPort { get; set; } = 4533;
        /// <summary>Hamlib rigctld of the radio that listens (and, working split, transmits); a second rigctld can carry the uplink alone.</summary>
        public string RadioHost { get; set; } = "127.0.0.1";
        public int RadioPort { get; set; } = 4532;
        public bool Radio2Enabled { get; set; }
        public string Radio2Host { get; set; } = "127.0.0.1";
        public int Radio2Port { get; set; } = 4533;
        /// <summary>Hamlib mode name sent to the radio ("" = not changed): FM, USB, LSB, CW...</summary>
        public string RadioMode { get; set; } = "";
        /// <summary>CTCSS tone for the uplink of FM satellites in Hz (0 = none).</summary>
        public double RadioCtcssHz { get; set; }
        /// <summary>Station on its own: during every HAM pass above <see cref="StationMinElevation"/> the radio and the rotator follow the satellite, one pass after the other.</summary>
        public bool StationAuto { get; set; }
        public int StationMinElevation { get; set; } = 10;
        /// <summary>Send every recorded pass to a logger on the network as an ADIF record in a UDP datagram.</summary>
        public bool AdifUdpEnabled { get; set; }
        public string AdifUdpHost { get; set; } = "127.0.0.1";
        public int AdifUdpPort { get; set; } = 12060;
        /// <summary>HAM satellites: follow the Doppler shift automatically while listening.</summary>
        public bool HamAutoDoppler { get; set; } = true;
        public int HamSquelchPercent { get; set; } = 10;
        public int HamVolumePercent { get; set; } = 80;
        public bool HamMuted { get; set; }
        /// <summary>NORAD ids in autotrack priority order (first = most wanted). Satellites not listed come after, in catalog order.</summary>
        public List<int> PriorityOrder { get; set; } = new();
        /// <summary>Desktop notification shortly before, at the start of and at the end of each pass of a followed satellite.</summary>
        /// <summary>Decode the weather pass while it is being received (SatDump live on the shared dongle), with a lock indicator.
        /// Not used when the raw IQ is to be kept: SatDump live does not save it.</summary>
        public bool LiveDecode { get; set; } = true;
        public bool NotifyPasses { get; set; } = true;
        /// <summary>Satellites added from the archive.</summary>
        public List<CustomSat> CustomSats { get; set; } = new();
        /// <summary>Names of the HAM downlinks the user starred.</summary>
        public List<string> HamFavorites { get; set; } = new();
        public int NotifyLeadMinutes { get; set; } = 5;
    }

    public sealed class SatSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "satellite_settings.json");
        private readonly object _lock = new();
        private SatSettings? _cached;

        public SatSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<SatSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                if (_cached == null)
                {
                    var d = DongleDefaults.FromSpectrum();
                    _cached = new SatSettings { PpmError = d.PpmError };
                }
                return _cached;
            }
        }

        public void Save(SatSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }

    public sealed class SatPass
    {
        public SatTarget Target { get; init; } = null!;
        public DateTime StartUtc { get; init; }
        public DateTime EndUtc { get; init; }
        /// <summary>When the satellite is highest: before it the pass is rising, after it descending.</summary>
        public DateTime MaxTimeUtc { get; init; }
        public double MaxElevationDeg { get; init; }
        public double StartAzimuthDeg { get; init; }
        public double EndAzimuthDeg { get; init; }
        public string State { get; set; } = "";       // "", "recording", "decoding", "done", "failed", "skipped"
        public DateTime StartLocal => StartUtc.ToLocalTime();
        public TimeSpan Duration => EndUtc - StartUtc;
    }

    public sealed class SatRecording
    {
        public string Name { get; init; } = "";
        public string Folder { get; init; } = "";
        public DateTime TimeUtc { get; init; }
        public IReadOnlyList<string> Images { get; init; } = Array.Empty<string>();
        /// <summary>Text, CSV, JSON... that the pipeline produced besides pictures (STD-C messages, telemetry...).</summary>
        public IReadOnlyList<string> Files { get; init; } = Array.Empty<string>();
        public string Pipeline { get; init; } = "";
        public int SampleRate { get; init; }
        public double FrequencyMHz { get; init; }
        public bool HasRaw { get; init; }
        /// <summary>NORAD number and highest elevation of the pass this was recorded from (0 for a recording started by hand or loaded from a file).</summary>
        public int Norad { get; init; }
        public double MaxElevationDeg { get; init; }
    }

    /// <summary>Where a satellite is right now, seen from the receiver.</summary>
    public sealed record SatPosition(string Name, double AzimuthDeg, double ElevationDeg, double RangeKm, double LatDeg, double LonDeg, double AltKm, double DopplerHz);

    /// <summary>What one try at decoding a recording looks like (a satellite with two possible bit rates has two).</summary>
    public sealed record SatAttempt(string Label, string Pipeline, string Extra);

    /// <summary>
    /// Asks a console program (SatDump) to stop as if Ctrl+C was pressed, so it still runs its shutdown stage. A GUI app has no console
    /// of its own: attach to the child's, send the event, detach. (CTRL_BREAK does not work: SatDump only handles SIGINT/SIGTERM.)
    /// </summary>
    internal static class ConsoleCtrl
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(uint pid);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] private static extern bool FreeConsole();
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] private static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint group);

        public static void StopGracefully(Process p)
        {
            try
            {
                if (p.HasExited) return;
                FreeConsole();
                if (!AttachConsole((uint)p.Id)) { p.Kill(true); return; }
                try
                {
                    SetConsoleCtrlHandler(IntPtr.Zero, true);          // this process ignores the Ctrl+C it is about to broadcast
                    GenerateConsoleCtrlEvent(0, 0);
                    System.Threading.Thread.Sleep(300);
                }
                finally { SetConsoleCtrlHandler(IntPtr.Zero, false); FreeConsole(); }
            }
            catch { try { p.Kill(true); } catch { } }
        }
    }

    internal sealed class RecordingMeta
    {
        public string Name { get; set; } = "";
        public string Pipeline { get; set; } = "";
        public int SampleRate { get; set; }
        public double FrequencyMHz { get; set; }
        public string Format { get; set; } = "cu8";
        public DateTime TimeUtc { get; set; }
        public int Norad { get; set; }
        public double MaxElevationDeg { get; set; }
    }

    /// <summary>
    /// Satellites: predicts the passes from the TLEs (CelesTrak) and the receiver's position, records the signal from the dongle
    /// (shared through the hub) as u8 IQ and hands the file to SatDump, which demodulates and builds the products. Covers the
    /// 137 MHz weather satellites, the L-band geostationary ones, Inmarsat, any other SatDump pipeline, and files recorded elsewhere.
    /// SatDump (GPLv3) is downloaded on demand into %AppData%\SDRCrew\satdump.
    /// </summary>
    public sealed class SatelliteEngine : IDisposable
    {
        public const string SatDumpVersion = "1.2.2";
        public static readonly string SatDumpUrl = $"https://github.com/SatDump/SatDump/releases/download/{SatDumpVersion}/SatDump-Windows_x64_Portable.zip";

        private static readonly string BaseDir = Path.Combine(Rtl433SettingsStore.AppDataDir, "satellite");
        private static readonly string TleCachePath = Path.Combine(BaseDir, "tle_cache.json");
        public static string SatDumpDir => Path.Combine(Rtl433SettingsStore.AppDataDir, "satdump");
        public static string SatDumpExe => PlatformPaths.ToolIn(SatDumpDir, "satdump");
        public static string SatDumpUiExe => PlatformPaths.ToolIn(SatDumpDir, "satdump-ui");
        /// <summary>SatDump is no longer used or offered: every decoder is SDRCrew's own, so the paths that still hand a job to it stay switched off.</summary>
        public static bool SatDumpInstalled => false;
        public static string OutputRoot => Path.Combine(BaseDir, "passes");
        /// <summary>A world picture shipped with SatDump, used as the backdrop of the ground-track map (null if not installed).</summary>
        public static string? WorldMapPath
        {
            get
            {
                // the one that comes with SDRCrew (a NASA Blue Marble picture): the map must also show where SatDump is not installed yet
                var own = Path.Combine(AppContext.BaseDirectory, "Assets", "worldmap.jpg");
                if (File.Exists(own)) return own;
                foreach (var n in new[] { "nasa.jpg", "nasa_hd.jpg", "landmask.jpg" })
                {
                    var p = Path.Combine(SatDumpDir, "resources", "maps", n);
                    if (File.Exists(p)) return p;
                }
                return null;
            }
        }

        private readonly object _lock = new();
        private readonly List<string> _log = new();
        private List<SatPass> _passes = new();
        private CancellationTokenSource? _armCts;
        private CancellationTokenSource? _recordCts;
        private CancellationTokenSource? _rotatorCts;
        private Func<int, Task>? _claim;
        private Action<int>? _release;
        private double _obsLat, _obsLon;
        private bool _hasObserver;

        public SatSettingsStore SettingsStore { get; } = new();

        public SatelliteEngine() { SatCatalog.SetCustom(SettingsStore.Load().CustomSats); }

        /// <summary>Adds a satellite from the archive and starts following it. False if it is already a built-in one.</summary>
        public bool AddCustom(int norad, string name)
        {
            if (SatCatalog.IsBuiltIn(norad)) return false;
            var s = SettingsStore.Load();
            if (!s.CustomSats.Any(c => c.Norad == norad)) s.CustomSats.Add(new CustomSat { Norad = norad, Name = name });
            if (!s.Targets.Contains(norad)) s.Targets.Add(norad);
            SettingsStore.Save(s);
            SatCatalog.SetCustom(s.CustomSats);
            return true;
        }

        public void RemoveCustom(int norad)
        {
            var s = SettingsStore.Load();
            s.CustomSats.RemoveAll(c => c.Norad == norad);
            s.Targets.Remove(norad);
            SettingsStore.Save(s);
            SatCatalog.SetCustom(s.CustomSats);
        }
        public event Action? StatusChanged;
        public event Action<string>? LogLine;
        public event Action? PassesChanged;
        public event Action<SatRecording>? RecordingReady;
        /// <summary>(title, text) for a desktop notification: a followed satellite is about to appear, is up, or has gone.</summary>
        public event Action<string, string>? Notify;
        /// <summary>A spectrum snapshot (dB per bin, 512 bins, centre in the middle) of the signal being received, about three times a second: the waterfall.</summary>
        public event Action<float[]>? FftFrame;

        public int DeviceIndex { get; private set; }
        public bool IsArmed { get; private set; }
        public bool IsRecording { get; private set; }
        /// <summary>True while SatDump is decoding the pass as it is received.</summary>
        public bool IsLiveDecode { get; private set; }
        /// <summary>SatDump's Deframer state during a live decode: true = synced, false = searching, null = not known yet.</summary>
        public bool? Locked { get; private set; }
        /// <summary>The last status SatDump reported ("Viterbi BER 0.04 · Deframer SYNCED").</summary>
        public string LockText { get; private set; } = "";
        private static bool IsNativeLrpt(string pipeline) => pipeline == "meteor_m2-x_lrpt" || pipeline == "meteor_m2-x_lrpt_80k";
        // LRPT used to be decoded live by SatDump; our own receiver works on the recorded baseband instead, so nothing is decoded live any more
        private static readonly HashSet<string> LivePipelines = new();
        private int _decoding;
        public bool IsDecoding => Volatile.Read(ref _decoding) > 0;
        private SatPass? _currentPass;
        public string? LastError { get; private set; }
        public string? CurrentName { get; private set; }
        /// <summary>The line SatDump printed last while decoding ("Progress 41.2%, ...").</summary>
        public string DecodeProgress { get; private set; } = "";
        public DateTime RecordingEndUtc { get; private set; }
        public DateTime RecordingStartUtc { get; private set; }
        public long RecordedBytes => Interlocked.Read(ref _bytes);
        /// <summary>Mean level of the IQ being recorded (0 = dead dongle, ~127 = saturated).</summary>
        public double IqLevel { get; private set; }
        public string RotatorStatus { get; private set; } = "";
        public IReadOnlyList<SatPass> Passes { get { lock (_lock) return _passes.ToList(); } }
        public IReadOnlyList<string> Log { get { lock (_lock) return _log.ToList(); } }

        private long _bytes;

        /// <summary>The ModuleManager hooks in here so a recording claims the dongle like every other module does.</summary>
        public void Attach(Func<int, Task> claimAndStart, Action<int> release) { _claim = claimAndStart; _release = release; }

        public void SetObserver(double lat, double lon) { _obsLat = lat; _obsLon = lon; _hasObserver = true; }

        // ------------------------------------------------------------------ settings helpers

        public double FrequencyOf(SatTarget t)
        {
            var s = SettingsStore.Load();
            return s.FreqMHz.TryGetValue(t.Name, out var f) && f > 1 ? f : t.FrequencyMHz;
        }

        public string ModeChoiceOf(SatTarget t)
        {
            var s = SettingsStore.Load();
            return s.ModeChoice.TryGetValue(t.Name, out var m) && (m == "auto" || t.ModeIds.Contains(m)) ? m : "auto";
        }

        private IReadOnlyList<SatMode> ModesToTry(SatTarget t)
        {
            var choice = ModeChoiceOf(t);
            var ids = choice == "auto" ? t.ModeIds : new[] { choice };
            return ids.Select(SatCatalog.Mode).Where(m => m != null).Select(m => m!).ToList();
        }

        // ------------------------------------------------------------------ TLE + passes

        internal sealed class TleEntry { public string Name { get; set; } = ""; public string L1 { get; set; } = ""; public string L2 { get; set; } = ""; public DateTime FetchedUtc { get; set; } public string Source { get; set; } = ""; }

        private static Dictionary<int, TleEntry> LoadTleCache()
        {
            try { if (File.Exists(TleCachePath)) return JsonSerializer.Deserialize<Dictionary<int, TleEntry>>(File.ReadAllText(TleCachePath)) ?? new(); }
            catch { }
            return new();
        }

        /// <summary>How old a satellite's orbital elements may get before they are fetched again: space stations 1 h, amateur 2 h, weather 6 h, the rest 12 h.</summary>
        public static TimeSpan TleMaxAge(SatTarget t)
        {
            if (t.Norad is 25544 or 48274) return TimeSpan.FromHours(1);               // ISS, Tianhe: reboosts and manoeuvres are frequent
            if (t.IsHam) return TimeSpan.FromHours(2);
            var n = t.Name.ToUpperInvariant();
            if (n.StartsWith("METEOR") || n.StartsWith("NOAA") || n.StartsWith("METOP") || n.StartsWith("FENGYUN") || n.StartsWith("GOES") || n.StartsWith("ELEKTRO")) return TimeSpan.FromHours(6);
            return TimeSpan.FromHours(12);
        }

        /// <summary>How often the pass list should be recomputed: as often as the most demanding followed satellite needs fresh elements (at least every 30 minutes).</summary>
        private TimeSpan RefreshInterval()
        {
            var s = SettingsStore.Load();
            var min = SatCatalog.Targets.Where(c => !c.IsGeo && s.Targets.Contains(c.Norad)).Select(TleMaxAge).DefaultIfEmpty(TimeSpan.FromHours(2)).Min();
            return min < TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(30) : min;
        }

        private readonly Dictionary<int, DateTime> _tleFailUtc = new();

        /// <summary>SatNOGS gives its own provisional numbers (90000-99999) to objects that have no NORAD number yet.</summary>
        private static bool IsProvisional(int norad) => norad >= 90000 && norad < 100000;

        private static readonly string[] TleGroups = { "weather", "amateur", "stations", "science" };

        private static TleEntry? ParseTleLines(string name, string l1, string l2, string source) =>
            l1.StartsWith("1 ") && l2.StartsWith("2 ") ? new TleEntry { Name = name.Trim(), L1 = l1.TrimEnd(), L2 = l2.TrimEnd(), FetchedUtc = DateTime.UtcNow, Source = source } : null;

        private static async Task<TleEntry?> FetchCelesTrakAsync(int norad, HttpClient http)
        {
            var text = await http.GetStringAsync($"https://celestrak.org/NORAD/elements/gp.php?CATNR={norad}&FORMAT=tle");
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd()).ToArray();
            return lines.Length >= 3 ? ParseTleLines(lines[0], lines[1], lines[2], "CelesTrak") : null;
        }

        /// <summary>SatNOGS DB keeps the elements of every satellite it follows, and resolves its provisional numbers to the real object.</summary>
        private static async Task<TleEntry?> FetchSatNogsAsync(int norad, HttpClient http)
        {
            var json = await http.GetStringAsync($"https://db.satnogs.org/api/tle/?norad_cat_id={norad}&format=json");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) return null;
            var e = doc.RootElement[0];
            var name = e.TryGetProperty("tle0", out var n0) ? (n0.GetString() ?? "") : "";
            if (name.StartsWith("0 ")) name = name.Substring(2);
            return ParseTleLines(name, e.TryGetProperty("tle1", out var a) ? a.GetString() ?? "" : "", e.TryGetProperty("tle2", out var b) ? b.GetString() ?? "" : "", "SatNOGS");
        }

        private static void StoreTles(IEnumerable<KeyValuePair<int, TleEntry>> items)
        {
            lock (TleFileLock)
            {
                var cache = LoadTleCache();
                foreach (var kv in items) cache[kv.Key] = kv.Value;
                Directory.CreateDirectory(BaseDir);
                File.WriteAllText(TleCachePath, JsonSerializer.Serialize(cache));
            }
        }
        private static readonly object TleFileLock = new();

        /// <summary>
        /// Downloads one satellite's elements into the cache, trying the sources in turn: CelesTrak first (SatNOGS first for a provisional
        /// number, which CelesTrak does not know), then the other. False if every source failed; a failure is not retried for 10 minutes.
        /// </summary>
        private async Task<bool> TryFetchTleAsync(SatTarget t, HttpClient http)
        {
            var order = IsProvisional(t.Norad) ? new[] { "SatNOGS", "CelesTrak" } : new[] { "CelesTrak", "SatNOGS" };
            string? error = null;
            foreach (var src in order)
            {
                try
                {
                    var e = src == "CelesTrak" ? await FetchCelesTrakAsync(t.Norad, http) : await FetchSatNogsAsync(t.Norad, http);
                    if (e == null) continue;
                    StoreTles(new[] { new KeyValuePair<int, TleEntry>(t.Norad, e) });
                    _tleFailUtc.Remove(t.Norad);
                    if (src != order[0]) AddLog(Loc.T($"TLE di {t.Name} presi da {src} ({order[0]} non disponibile{(error != null ? ": " + error : "")}).", $"TLE of {t.Name} taken from {src} ({order[0]} unavailable{(error != null ? ": " + error : "")})."));
                    return true;
                }
                catch (Exception ex) { error = src + ": " + ex.Message; }
            }
            AddLog(Loc.T("TLE non scaricabili ", "Could not download the TLE ") + $"({t.Name})" + (error != null ? ": " + error : ""));
            _tleFailUtc[t.Norad] = DateTime.UtcNow;
            return false;
        }

        /// <summary>One request per CelesTrak group (weather, amateur, stations, science) instead of one per satellite. Returns the NORAD ids that were refreshed.</summary>
        private async Task<HashSet<int>> FetchGroupsAsync(HttpClient http, ISet<int> wanted)
        {
            var got = new HashSet<int>(); var found = new List<KeyValuePair<int, TleEntry>>();
            foreach (var g in TleGroups)
            {
                try
                {
                    var text = await http.GetStringAsync($"https://celestrak.org/NORAD/elements/gp.php?GROUP={g}&FORMAT=tle");
                    var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd()).ToArray();
                    for (var i = 0; i + 2 < lines.Length; i += 3)
                    {
                        if (lines[i + 1].Length < 7 || !int.TryParse(lines[i + 1].Substring(2, 5), out var norad) || !wanted.Contains(norad) || got.Contains(norad)) continue;
                        var e = ParseTleLines(lines[i], lines[i + 1], lines[i + 2], "CelesTrak");
                        if (e == null) continue;
                        found.Add(new KeyValuePair<int, TleEntry>(norad, e)); got.Add(norad);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    // the server does not answer (down, or the connection is cut): the other groups are on the same server, so do not wait for each of them
                    AddLog(Loc.T($"CelesTrak non risponde ({(ex is TaskCanceledException ? "nessuna risposta" : ex.Message)}): provo SatNOGS satellite per satellite.", $"CelesTrak is not answering ({(ex is TaskCanceledException ? "no reply" : ex.Message)}): trying SatNOGS satellite by satellite."));
                    break;
                }
                catch (Exception ex) { AddLog(Loc.T($"Gruppo TLE «{g}» non scaricabile: ", $"TLE group \"{g}\" not available: ") + ex.Message); }
            }
            if (found.Count > 0) StoreTles(found);
            foreach (var n in got) _tleFailUtc.Remove(n);
            return got;
        }

        /// <summary>The sources the stored elements came from, e.g. "CelesTrak, SatNOGS" (empty when none are stored).</summary>
        public static string TleSources()
        {
            var s = LoadTleCache().Values.Select(e => e.Source).Where(x => x.Length > 0).Distinct().OrderBy(x => x);
            return string.Join(", ", s);
        }

        private bool NeedsTle(SatTarget t)
        {
            if (_tleFailUtc.TryGetValue(t.Norad, out var f) && DateTime.UtcNow - f < TimeSpan.FromMinutes(10)) return false;
            return !LoadTleCache().TryGetValue(t.Norad, out var e) || DateTime.UtcNow - e.FetchedUtc > TleMaxAge(t);
        }

        private static Tle? CachedTle(SatTarget t)
        {
            if (t.Norad <= 0) return null;
            var cache = LoadTleCache();
            string l1, l2, nm;
            if (cache.TryGetValue(t.Norad, out var e)) { l1 = e.L1; l2 = e.L2; nm = e.Name; }
            else if (SatDumpTles.TryGet(t.Norad, out l1, out l2)) nm = t.Name;
            else return null;
            try { var tle = ParserTLE.parseTle(l1, l2, nm); return tle.isValidData() ? tle : null; } catch { return null; }
        }

        /// <summary>The two TLE lines of a target (fresh cache, or the copy shipped with the app), for geolocation of weather pictures.</summary>
        public static bool TryGetTleLines(SatTarget t, out string l1, out string l2)
        {
            l1 = l2 = ""; if (t.Norad <= 0) return false;
            if (LoadTleCache().TryGetValue(t.Norad, out var e) && e.L1.Length > 60 && e.L2.Length > 60) { l1 = e.L1; l2 = e.L2; return true; }
            return SatDumpTles.TryGet(t.Norad, out l1, out l2);
        }

        /// <summary>Age of the orbit downloaded for <paramref name="t"/>, ignoring the old copy that may be lying around from another program (null if none was downloaded).</summary>
        public static TimeSpan? DownloadedTleAge(SatTarget t) => t.Norad > 0 && LoadTleCache().TryGetValue(t.Norad, out var e) ? DateTime.UtcNow - e.FetchedUtc : null;

        /// <summary>Age of the stored TLE of <paramref name="t"/>, or null if there is none.</summary>
        public static TimeSpan? TleAge(SatTarget t)
        {
            if (t.Norad <= 0) return null;
            return LoadTleCache().TryGetValue(t.Norad, out var e) ? DateTime.UtcNow - e.FetchedUtc : SatDumpTles.TryGet(t.Norad, out _, out _) ? SatDumpTles.Age : null;
        }

        /// <summary>Downloads the orbital elements again for every low-orbit satellite of the catalog.</summary>
        public async Task RefreshTlesAsync()
        {
            using var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(8) }) { Timeout = TimeSpan.FromSeconds(20) };
            var targets = SatCatalog.Targets.Where(t => !t.IsGeo && t.Norad > 0).GroupBy(t => t.Norad).Select(g => g.First()).ToList();
            var got = await FetchGroupsAsync(http, targets.Where(t => !IsProvisional(t.Norad)).Select(t => t.Norad).ToHashSet());
            var n = got.Count;
            foreach (var t in targets.Where(t => !got.Contains(t.Norad)))
                if (await TryFetchTleAsync(t, http)) n++;
            AddLog(Loc.T($"TLE aggiornati: {n}.", $"TLEs updated: {n}."));
            StatusChanged?.Invoke();
        }

        private List<SatPass> ComputePasses(double lat, double lon, double hours)
        {
            var s = SettingsStore.Load();
            var result = new List<SatPass>();
            var now = DateTime.UtcNow;
            var observer = new Coordinate(lat, lon, 0.05);
            foreach (var t in SatCatalog.Targets.Where(c => !c.IsGeo && s.Targets.Contains(c.Norad)).GroupBy(c => c.Norad).Select(g => g.First()))
            {
                var tle = CachedTle(t);
                if (tle == null) continue;
                foreach (var p in SatFunctions.CalculatePasses(observer, tle, new EpochTime(now.AddMinutes(-20)), (int)Math.Ceiling(hours / 24.0) + 1, 10, Sgp4.wgsConstant.WGS_84))
                {
                    var st = p.getPassDetailsAtStart(); var en = p.getPassDetailsAtEnd(); var mx = p.getPassDetailOfMaxElevation();
                    var startUtc = ToUtc(st.time); var endUtc = ToUtc(en.time);
                    if (endUtc < now || startUtc > now.AddHours(hours) || mx.elevation < s.MinElevationDeg) continue;
                    var existing = _passes.FirstOrDefault(x => x.Target.Norad == t.Norad && Math.Abs((x.StartUtc - startUtc).TotalSeconds) < 90);
                    result.Add(new SatPass
                    {
                        Target = t, StartUtc = startUtc, EndUtc = endUtc, MaxTimeUtc = ToUtc(mx.time), MaxElevationDeg = mx.elevation,
                        StartAzimuthDeg = st.azimuth, EndAzimuthDeg = en.azimuth, State = existing?.State ?? "",
                    });
                }
            }
            return result.OrderBy(p => p.StartUtc).ToList();
        }

        /// <summary>Refreshes the stored elements of one satellite if they are older than their maximum age (same cache, sources and retry pause as the pass list). True if new elements were stored.</summary>
        public async Task<bool> RefreshTleIfStaleAsync(SatTarget t)
        {
            if (!NeedsTle(t)) return false;
            using var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) }) { Timeout = TimeSpan.FromSeconds(8) };
            return await TryFetchTleAsync(t, http);
        }

        /// <summary>Passes of ONE satellite over a place in the next <paramref name="hours"/> hours, whatever the followed list says (the ISS tab). Empty when there are no elements.</summary>
        public List<SatPass> PassesFor(SatTarget t, double lat, double lon, double hours, double minElevationDeg)
        {
            var result = new List<SatPass>(); var tle = CachedTle(t); if (tle == null) return result;
            var now = DateTime.UtcNow; var observer = new Coordinate(lat, lon, 0.05);
            try
            {
                foreach (var p in SatFunctions.CalculatePasses(observer, tle, new EpochTime(now.AddMinutes(-20)), (int)Math.Ceiling(hours / 24.0) + 1, 10, Sgp4.wgsConstant.WGS_84))
                {
                    var st = p.getPassDetailsAtStart(); var en = p.getPassDetailsAtEnd(); var mx = p.getPassDetailOfMaxElevation(); var startUtc = ToUtc(st.time); var endUtc = ToUtc(en.time);
                    if (endUtc < now || startUtc > now.AddHours(hours) || mx.elevation < minElevationDeg) continue;
                    result.Add(new SatPass { Target = t, StartUtc = startUtc, EndUtc = endUtc, MaxTimeUtc = ToUtc(mx.time), MaxElevationDeg = mx.elevation, StartAzimuthDeg = st.azimuth, EndAzimuthDeg = en.azimuth });
                }
            }
            catch (Exception) { }
            return result.OrderBy(x => x.StartUtc).ToList();
        }

        private void Publish(List<SatPass> result) { lock (_lock) _passes = result; PassesChanged?.Invoke(); }

        /// <summary>
        /// The passes of the followed satellites in the next <paramref name="hours"/> hours that reach the minimum elevation. The list is first
        /// built from the orbits already stored, so it appears at once; the stale ones are then downloaded and the list is built again.
        /// </summary>
        public async Task<IReadOnlyList<SatPass>> RefreshPassesAsync(double lat, double lon, double hours = 36)
        {
            SetObserver(lat, lon);
            var s = SettingsStore.Load();
            var result = await Task.Run(() => ComputePasses(lat, lon, hours));
            Publish(result);

            var stale = SatCatalog.Targets.Where(c => !c.IsGeo && s.Targets.Contains(c.Norad)).GroupBy(c => c.Norad).Select(g => g.First()).Where(NeedsTle).ToList();
            if (stale.Count > 0)
            {
                using var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) }) { Timeout = TimeSpan.FromSeconds(8) };
                var updated = false;
                var got = stale.Count >= 3 ? await FetchGroupsAsync(http, stale.Where(t => !IsProvisional(t.Norad)).Select(t => t.Norad).ToHashSet()) : new HashSet<int>();
                if (got.Count > 0) updated = true;
                foreach (var t in stale.Where(t => !got.Contains(t.Norad))) if (await TryFetchTleAsync(t, http)) updated = true;
                if (updated) { result = await Task.Run(() => ComputePasses(lat, lon, hours)); Publish(result); }
            }
            return result;
        }

        private static DateTime ToUtc(EpochTime t) =>
            new DateTime(t.getYear(), t.getMonth(), t.getDay(), t.getHour(), t.getMin(), 0, DateTimeKind.Utc).AddSeconds(t.getSec());

        // ------------------------------------------------------------------ live position, sky track, ground track

        private static (double az, double el, double range) Look(Coordinate obs, Tle tle, DateTime utc)
        {
            var ep = new EpochTime(utc);
            var d = SatFunctions.getSatPositionAtTime(tle, ep, Sgp4.wgsConstant.WGS_84);
            var s = SatFunctions.calcSphericalCoordinate(obs, ep, d);
            return (s.y, s.z, s.x);          // the library returns (range km, azimuth deg, elevation deg)
        }

        /// <summary>Position of a low-orbit satellite now (needs the TLE to be downloaded once). Doppler is for <paramref name="freqMHz"/>.</summary>
        public SatPosition? GetPosition(SatTarget t, double lat, double lon, DateTime utc, double freqMHz)
        {
            var tle = CachedTle(t);
            if (tle == null) return null;
            try
            {
                var obs = new Coordinate(lat, lon, 0.05);
                var ep = new EpochTime(utc);
                var d = SatFunctions.getSatPositionAtTime(tle, ep, Sgp4.wgsConstant.WGS_84);
                var sph = SatFunctions.calcSphericalCoordinate(obs, ep, d);
                var sub = SatFunctions.calcSatSubPoint(ep, d, Sgp4.wgsConstant.WGS_84);
                var next = Look(obs, tle, utc.AddSeconds(1));
                var rangeRate = next.range - sph.x;                      // km/s: positive = moving away
                var doppler = -freqMHz * 1e6 * rangeRate / 299_792.458;
                return new SatPosition(t.Name, sph.y, sph.z, sph.x, sub.getLatitude(), sub.getLongitude(), sub.getHeight(), doppler);
            }
            catch { return null; }
        }

        /// <summary>The point of the Earth under a satellite and its height, from the orbit saved on this PC; null when there is none.</summary>
        public static (double Lat, double Lon, double AltKm)? SubPoint(SatTarget t, DateTime utc)
        {
            var tle = CachedTle(t);
            if (tle == null) return null;
            try
            {
                var ep = new EpochTime(utc);
                var sub = SatFunctions.calcSatSubPoint(ep, SatFunctions.getSatPositionAtTime(tle, ep, Sgp4.wgsConstant.WGS_84), Sgp4.wgsConstant.WGS_84);
                var height = sub.getHeight();
                return height > 100 && height < 3000 ? (sub.getLatitude(), sub.getLongitude(), height) : null;   // low orbits only; decayed or odd ones are left out
            }
            catch { return null; }
        }

        /// <summary>When two stations can both see the satellite: from <see cref="MutualWindow.StartUtc"/> to <see cref="MutualWindow.EndUtc"/>, with the highest elevation each of them gets.</summary>
        public sealed record MutualWindow(DateTime StartUtc, DateTime EndUtc, double MaxElevationA, double MaxElevationB)
        {
            public TimeSpan Duration => EndUtc - StartUtc;
        }

        /// <summary>
        /// The stretches of the next <paramref name="hours"/> hours in which a low-orbit satellite is above <paramref name="minElevationDeg"/> for both
        /// stations at the same time (the ones where a QSO through it is possible). Sampled every 15 s. Null when the satellite's orbit is not downloaded yet.
        /// </summary>
        public IReadOnlyList<MutualWindow>? MutualVisibility(SatTarget t, double latA, double lonA, double latB, double lonB, DateTime fromUtc, double hours, double minElevationDeg)
        {
            var tle = CachedTle(t);
            if (tle == null) return null;
            var a = new Coordinate(latA, lonA, 0.05); var b = new Coordinate(latB, lonB, 0.05);
            var list = new List<MutualWindow>();
            DateTime? start = null; var last = fromUtc; double maxA = -90, maxB = -90;
            try
            {
                var end = fromUtc.AddHours(hours);
                for (var time = fromUtc; time <= end; time = time.AddSeconds(15))
                {
                    var la = Look(a, tle, time); var lb = Look(b, tle, time);
                    if (la.el >= minElevationDeg && lb.el >= minElevationDeg)
                    {
                        start ??= time; last = time;
                        maxA = Math.Max(maxA, la.el); maxB = Math.Max(maxB, lb.el);
                    }
                    else if (start != null)
                    {
                        list.Add(new MutualWindow(start.Value, last, maxA, maxB));
                        start = null; maxA = maxB = -90;
                    }
                }
                if (start != null) list.Add(new MutualWindow(start.Value, last, maxA, maxB));
            }
            catch { return null; }
            return list;
        }

        /// <summary>(azimuth, elevation) every 10 s along a pass, for the sky plot.</summary>
        public IReadOnlyList<(double Az, double El)> PassTrack(SatPass pass, double lat, double lon)
        {
            var list = new List<(double, double)>();
            var tle = CachedTle(pass.Target);
            if (tle == null) return list;
            var obs = new Coordinate(lat, lon, 0.05);
            try
            {
                for (var t = pass.StartUtc; t <= pass.EndUtc; t = t.AddSeconds(10))
                {
                    var l = Look(obs, tle, t);
                    if (l.el >= -1) list.Add((l.az, l.el));
                }
                var last = Look(obs, tle, pass.EndUtc);
                list.Add((last.az, last.el));
            }
            catch { }
            return list;
        }

        /// <summary>Sub-satellite points (lat, lon) from <paramref name="from"/> for <paramref name="minutes"/> minutes, for the map.</summary>
        public IReadOnlyList<(double Lat, double Lon)> GroundTrack(SatTarget t, DateTime from, int minutes, int stepSeconds = 30)
        {
            var list = new List<(double, double)>();
            var tle = CachedTle(t);
            if (tle == null) return list;
            try
            {
                for (var s = 0; s <= minutes * 60; s += stepSeconds)
                {
                    var ep = new EpochTime(from.AddSeconds(s));
                    var d = SatFunctions.getSatPositionAtTime(tle, ep, Sgp4.wgsConstant.WGS_84);
                    var sub = SatFunctions.calcSatSubPoint(ep, d, Sgp4.wgsConstant.WGS_84);
                    list.Add((sub.getLatitude(), sub.getLongitude()));
                }
            }
            catch { }
            return list;
        }

        /// <summary>Samples of a pass (azimuth, elevation and the point under the satellite every <paramref name="stepSeconds"/> s), read from the elements once: used to judge the visibility of an ISS pass.</summary>
        public List<SDRCrew.Web.Services.Satellite.Iss.PassSample> SamplePass(SatTarget t, DateTime fromUtc, DateTime toUtc, double lat, double lon, int stepSeconds = 15)
        {
            var list = new List<SDRCrew.Web.Services.Satellite.Iss.PassSample>(); var tle = CachedTle(t); if (tle == null) return list;
            try
            {
                var obs = new Coordinate(lat, lon, 0.05);
                for (var tm = fromUtc; tm <= toUtc; tm = tm.AddSeconds(stepSeconds))
                {
                    var ep = new EpochTime(tm); var d = SatFunctions.getSatPositionAtTime(tle, ep, Sgp4.wgsConstant.WGS_84);
                    var sph = SatFunctions.calcSphericalCoordinate(obs, ep, d); var sub = SatFunctions.calcSatSubPoint(ep, d, Sgp4.wgsConstant.WGS_84);
                    list.Add(new SDRCrew.Web.Services.Satellite.Iss.PassSample(tm, sph.y, sph.z, sub.getLatitude(), sub.getLongitude(), sub.getHeight(), sph.x));
                }
            }
            catch (Exception) { }
            return list;
        }


        // ------------------------------------------------------------------ background watcher (pass alerts)

        private CancellationTokenSource? _watchCts;
        private readonly HashSet<string> _notified = new();
        private DateTime _lastAutoRefresh = DateTime.MinValue;

        /// <summary>
        /// Keeps the pass list fresh in the background (every 2 hours, from the saved locator) and raises <see cref="Notify"/> for the
        /// satellites that are followed. Runs from start-up, so alerts work without opening the tab.
        /// </summary>
        public void StartWatcher()
        {
            if (_watchCts != null) return;
            _watchCts = new CancellationTokenSource();
            var token = _watchCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(8000, token);
                    while (!token.IsCancellationRequested)
                    {
                        try { await WatchTickAsync(); } catch { /* never let the watcher die */ }
                        await Task.Delay(20_000, token);
                    }
                }
                catch (OperationCanceledException) { }
            }, token);
        }

        private void Alert(string name, string text) { AddLog(Loc.T("Avviso: ", "Alert: ") + name + " - " + text); Notify?.Invoke(name, text); }

        private DateTime _lastFullTleTry = DateTime.MinValue;
        /// <summary>The oldest age a stored orbit may reach before all of them are downloaded again (the pass list only refreshes the followed satellites).</summary>
        internal static readonly TimeSpan AllTlesMaxAge = TimeSpan.FromHours(24);

        /// <summary>
        /// Keeps the orbital elements of every low-orbit satellite of the catalogue up to date on its own, with no button to press: on the first check after start-up and then
        /// whenever one of the stored ones is older than a day (tried at most every 6 hours, so a server that is down is not hammered).
        /// </summary>
        internal static bool AllTlesStale(IReadOnlyDictionary<int, TleEntry> cache, IEnumerable<int> wantedNorads, DateTime nowUtc)
        {
            var any = false;
            foreach (var n in wantedNorads)
            {
                if (!cache.TryGetValue(n, out var e)) continue;      // never fetched (a decayed or unknown object): not a reason to retry all the time
                any = true;
                if (nowUtc - e.FetchedUtc > AllTlesMaxAge) return true;
            }
            return !any;                                              // nothing stored at all: download everything
        }

        private async Task EnsureAllTlesFreshAsync()
        {
            if (DateTime.UtcNow - _lastFullTleTry < TimeSpan.FromHours(6)) return;
            var wanted = SatCatalog.Targets.Where(t => !t.IsGeo && t.Norad > 0).Select(t => t.Norad).Distinct().ToList();
            if (!AllTlesStale(LoadTleCache(), wanted, DateTime.UtcNow)) return;
            _lastFullTleTry = DateTime.UtcNow;
            await RefreshTlesAsync();
            _lastAutoRefresh = DateTime.MinValue;                    // the pass list is built again from the new orbits at the next tick
        }

        private async Task WatchTickAsync()
        {
            try { await SDRCrew.Web.Services.Satellite.Iss.IssEventAlerts.TickAsync((t, m) => Alert(t, m)); } catch (Exception) { /* the ISS event alert must never stop the pass watcher */ }
            try { await EnsureAllTlesFreshAsync(); } catch (Exception) { /* a failed download must never stop the pass watcher */ }
            var s = SettingsStore.Load();
            if (!_hasObserver)
            {
                var a = new AdsbSettingsStore().Load();
                if (MaidenheadLocator.TryParse(a.ReceiverLocator, out var la, out var lo)) SetObserver(la, lo);
            }
            if (!_hasObserver || s.Targets.Count == 0) return;
            if (DateTime.UtcNow - _lastAutoRefresh > RefreshInterval() || (Passes.Count == 0 && DateTime.UtcNow - _lastAutoRefresh > TimeSpan.FromMinutes(10)))
            {
                _lastAutoRefresh = DateTime.UtcNow;
                await RefreshPassesAsync(_obsLat, _obsLon);
            }
            if (!s.NotifyPasses) return;
            var now = DateTime.UtcNow;
            foreach (var p in Passes)
            {
                var name = p.Target.Name.Split(" · ")[0];
                var key = p.Target.Norad + "|" + p.StartUtc.Ticks;
                var lead = TimeSpan.FromMinutes(Math.Clamp(s.NotifyLeadMinutes, 1, 60));
                var az = (double a) => new[] { "N", "NE", "E", "SE", "S", "SW", "W", "NW" }[(int)Math.Round(a / 45.0) % 8];
                if (p.StartUtc > now && p.StartUtc - now <= lead && _notified.Add(key + "|lead"))
                    Alert(name, Loc.T($"Passaggio tra {(int)Math.Ceiling((p.StartUtc - now).TotalMinutes)} min: elevazione massima {p.MaxElevationDeg:0}°, da {az(p.StartAzimuthDeg)} a {az(p.EndAzimuthDeg)}." + (IsArmed ? " Lo registro da solo." : " Registrazione automatica spenta: spuntala per registrarlo."),
                                                $"Pass in {(int)Math.Ceiling((p.StartUtc - now).TotalMinutes)} min: max elevation {p.MaxElevationDeg:0}°, {az(p.StartAzimuthDeg)} to {az(p.EndAzimuthDeg)}." + (IsArmed ? " I will record it automatically." : " Automatic recording is off: tick it to record this pass.")));
                else if (p.StartUtc <= now && now < p.StartUtc.AddMinutes(1) && _notified.Add(key + "|aos"))
                {
                    var rec = IsRecording || IsArmed;
                    Alert(name, Loc.T($"Passaggio in corso adesso (elevazione massima {p.MaxElevationDeg:0}°)." + (rec ? "" : " Non sto registrando: spunta «Registra automaticamente i passaggi» oppure premi ● per registrarlo."),
                                      $"Pass in progress now (max elevation {p.MaxElevationDeg:0}°)." + (rec ? "" : " Not recording: tick “Record passes automatically” or press ● to record it.")));
                }
                if (p.EndUtc <= now && now < p.EndUtc.AddMinutes(1) && _notified.Add(key + "|los"))
                    Alert(name, Loc.T("Passaggio finito.", "Pass over."));
            }
            _notified.RemoveWhere(k => long.TryParse(k.Split('|')[1], out var ticks) && new DateTime(ticks, DateTimeKind.Utc) < now.AddHours(-3));
        }



        // ------------------------------------------------------------------ arming (automatic recording)

        public void Arm(double lat, double lon)
        {
            if (IsArmed) return;
            SetObserver(lat, lon);
            _armCts = new CancellationTokenSource();
            IsArmed = true;
            var token = _armCts.Token;
            AddLog(Loc.T("Registrazione automatica attiva.", "Automatic recording on."));
            StatusChanged?.Invoke();
            _ = Task.Run(() => ArmLoopAsync(lat, lon, token));
        }

        public void Disarm()
        {
            _armCts?.Cancel();
            IsArmed = false;
            AddLog(Loc.T("Registrazione automatica spenta.", "Automatic recording off."));
            StatusChanged?.Invoke();
        }

        // Elevation (degrees) under which a descending pass may be handed over to another one that is already up.
        private const double HandoffElevationDeg = 10;

        /// <summary>Autotrack rank of a satellite: its place in the user's priority list, else after all listed ones in catalog order.</summary>
        public int PriorityOf(int norad)
        {
            var order = SettingsStore.Load().PriorityOrder;
            var i = order.IndexOf(norad);
            return i >= 0 ? i : 1000 + Array.FindIndex(SatCatalog.Targets, t => t.Norad == norad);
        }

        private async Task ArmLoopAsync(double lat, double lon, CancellationToken token)
        {
            var lastRefresh = DateTime.MinValue;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (DateTime.UtcNow - lastRefresh > RefreshInterval() || Passes.Count == 0)
                    {
                        try { await RefreshPassesAsync(lat, lon); } catch (Exception ex) { AddLog("Passes: " + ex.Message); }
                        lastRefresh = DateTime.UtcNow;
                    }
                    var now = DateTime.UtcNow;
                    // passes that are due: about to start, or already up with at least 90 s to go (overlaps are common: Meteor M2-3 and M2-4)
                    var due = Passes.Where(p => p.State == "" && !p.Target.IsHam && !p.Target.Archive && p.EndUtc > now.AddSeconds(90) && p.StartUtc - now <= TimeSpan.FromSeconds(20)).ToList();
                    if (!IsRecording)
                    {
                        // best first: user's priority, then the higher pass, then the earlier one
                        var next = due.OrderBy(p => PriorityOf(p.Target.Norad)).ThenByDescending(p => p.MaxElevationDeg).ThenBy(p => p.StartUtc).FirstOrDefault();
                        if (next != null)
                        {
                            if (due.Count > 1) AddLog(Loc.T($"Passaggi sovrapposti: scelgo {next.Target.Name} per priorità/elevazione.", $"Overlapping passes: picking {next.Target.Name} by priority/elevation."));
                            _ = Task.Run(() => RecordPassAsync(next, token), token);
                            await Task.Delay(5000, token);
                        }
                    }
                    else if (_currentPass is { } cur && cur.Target.Norad > 0)
                    {
                        // early handoff: the current satellite is descending under 10 degrees and another pass is already above 10: switch now
                        var curPos = GetPosition(cur.Target, lat, lon, now, FrequencyOf(cur.Target));
                        if (curPos != null && curPos.ElevationDeg < HandoffElevationDeg && now > cur.MaxTimeUtc)
                        {
                            foreach (var other in due.Where(p => p.Target.Norad != cur.Target.Norad).OrderBy(p => PriorityOf(p.Target.Norad)))
                            {
                                var pos = GetPosition(other.Target, lat, lon, now, FrequencyOf(other.Target));
                                if (pos == null || pos.ElevationDeg < HandoffElevationDeg) continue;
                                AddLog(Loc.T($"Passo da {cur.Target.Name} (sotto i 10°) a {other.Target.Name}.", $"Handing over from {cur.Target.Name} (under 10°) to {other.Target.Name}."));
                                StopRecording();
                                await Task.Delay(4000, token);
                                break;
                            }
                        }
                    }
                    await Task.Delay(2000, token);
                }
            }
            catch (OperationCanceledException) { }
        }

        /// <summary>(time, elevation) every 10 s along a pass, for the elevation chart.</summary>
        public IReadOnlyList<(DateTime Utc, double El)> PassElevations(SatPass pass, double lat, double lon)
        {
            var list = new List<(DateTime, double)>();
            var tle = CachedTle(pass.Target);
            if (tle == null) return list;
            var obs = new Coordinate(lat, lon, 0.05);
            try
            {
                for (var t = pass.StartUtc; t <= pass.EndUtc; t = t.AddSeconds(10)) list.Add((t, Math.Max(0, Look(obs, tle, t).el)));
                list.Add((pass.EndUtc, Math.Max(0, Look(obs, tle, pass.EndUtc).el)));
            }
            catch { }
            return list;
        }

        // ------------------------------------------------------------------ recording entry points

        /// <summary>Records <paramref name="pass"/> (from now until its end) and decodes it.</summary>
        public Task RecordPassAsync(SatPass pass, CancellationToken token = default) =>
            RecordTargetAsync(pass.Target, pass.EndUtc.AddSeconds(5), pass, token);

        /// <summary>Records a fixed beam (geostationary satellite, Inmarsat...) for <paramref name="minutes"/> minutes and decodes it.</summary>
        public Task CaptureAsync(SatTarget target, int minutes, CancellationToken token = default) =>
            RecordTargetAsync(target, DateTime.UtcNow.AddMinutes(Math.Max(1, minutes)), null, token);

        /// <summary>Listens for <paramref name="seconds"/> seconds on the satellite's frequency and logs the carriers found on the spectrum, with their offset from the listed frequency.</summary>
        public async Task VerifyFrequencyAsync(SatTarget target, int seconds)
        {
            var f = FrequencyOf(target);
            if (f < 1) { AddLog(Loc.T($"{target.Name}: nessuna frequenza da verificare.", $"{target.Name}: no frequency to check.")); return; }
            if (IsRecording) { AddLog(Loc.T("Verifica non avviata: una registrazione è in corso.", "Check not started: a recording is running.")); return; }
            if (_claim == null) return;
            var s = SettingsStore.Load();
            var tmp = Path.Combine(Path.GetTempPath(), "sdrcrew_satcheck_" + Guid.NewGuid().ToString("N") + ".cu8");
            try
            {
                AddLog(Loc.T($"Verifica di {target.Name} a {f:0.000} MHz: ascolto {seconds} s…", $"Checking {target.Name} at {f:0.000} MHz: listening {seconds} s…"));
                await _claim(s.DeviceIndex);
                IsRecording = true; CurrentName = target.Name; StatusChanged?.Invoke();
                try
                {
                    using var client = await RtlTcp.ConnectAsync(s.DeviceIndex);
                    var stream = client.GetStream();
                    const int rate = 288_000;
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, rate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                    if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, (long)Math.Round(f * 1e6));
                    var buffer = new byte[rate / 5 * 2]; var first = true; var end = DateTime.UtcNow.AddSeconds(seconds);
                    await using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                        while (DateTime.UtcNow < end)
                        {
                            await RtlTcp.ReadExactAsync(stream, buffer, CancellationToken.None);
                            if (first) { first = false; continue; }
                            await file.WriteAsync(buffer);
                        }
                }
                finally { IsRecording = false; try { _release?.Invoke(s.DeviceIndex); } catch { } StatusChanged?.Invoke(); }
                var peaks = SatIqPostDecoder.Peaks(tmp, 288_000);
                if (peaks.Count == 0) AddLog(Loc.T($"{target.Name}: nessuna portante sopra il rumore entro ±144 kHz da {f:0.000} MHz (antenna/LNA, o il satellite non trasmette qui).", $"{target.Name}: no carrier above the noise within ±144 kHz of {f:0.000} MHz (antenna/LNA, or the satellite does not transmit here)."));
                else
                {
                    var list = string.Join(", ", peaks.Select(p => string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0;0.0} kHz ({1:0} dB) → {2:0.0000} MHz", p.Hz / 1000.0, p.Db, f + p.Hz / 1e6)));
                    AddLog(Loc.T($"{target.Name}: portanti trovate a {f:0.000} MHz: {list}. Se la più forte è quella del satellite, scrivi la sua frequenza nel campo accanto.", $"{target.Name}: carriers found around {f:0.000} MHz: {list}. If the strongest is the satellite's, type its frequency in the field next to it."));
                }
            }
            catch (Exception ex) { AddLog(Loc.T("Verifica non riuscita: ", "Check failed: ") + ex.Message); }
            finally { try { File.Delete(tmp); } catch { } }
        }

        /// <summary>Live signal meter for pointing an antenna: takes the satellites' receiver and reports about four readings a second until cancelled.</summary>
        public async Task MonitorSignalAsync(string name, double freqMHz, IProgress<SignalReading> progress, CancellationToken token)
        {
            if (IsRecording) throw new InvalidOperationException(Loc.T("una registrazione è in corso.", "a recording is running."));
            if (_claim == null) throw new InvalidOperationException(Loc.T("ricevitore non disponibile.", "no receiver available."));
            var s = SettingsStore.Load();
            await _claim(s.DeviceIndex);
            IsRecording = true; CurrentName = name; StatusChanged?.Invoke();
            try
            {
                await Task.Run(async () =>
                {
                    using var client = await RtlTcp.ConnectAsync(s.DeviceIndex);
                    var stream = client.GetStream();
                    const int rate = 288_000;
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, rate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                    if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, (long)Math.Round(freqMHz * 1e6));
                    var buffer = new byte[rate / 4 * 2];
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        await RtlTcp.ReadExactAsync(stream, buffer, token);
                        progress.Report(AntennaPointing.Measure(buffer, rate));
                    }
                }, token);
            }
            finally { IsRecording = false; try { _release?.Invoke(s.DeviceIndex); } catch { } StatusChanged?.Invoke(); }
        }

        /// <summary>Test aid: records the satellite's frequency for <paramref name="seconds"/> seconds and decodes it.</summary>
        public Task RecordNowAsync(SatTarget target, int seconds, CancellationToken token = default) =>
            RecordTargetAsync(target, DateTime.UtcNow.AddSeconds(seconds), null, token);

        private Task RecordTargetAsync(SatTarget target, DateTime endUtc, SatPass? pass, CancellationToken outer, bool background = false)
        {
            var modes = ModesToTry(target);
            if (modes.Count == 0)
            {
                // no decoder for it (ISS, most cubesats...): record the IQ at the narrow rate so the pass is not lost
                var f = FrequencyOf(target);
                if (f < 1)
                {
                    AddLog(Loc.T($"{target.Name}: nessuna frequenza nota, impostala nella scheda del satellite per poterlo registrare.", $"{target.Name}: no known frequency; set it in the satellite's card to be able to record it."));
                    return Task.CompletedTask;
                }
                AddLog(Loc.T($"{target.Name}: nessun modo di decodifica automatico, registro solo l'IQ grezzo.", $"{target.Name}: no automatic decoding mode, recording the raw IQ only."));
                return RecordCoreAsync(target.Name, f, 288_000, endUtc, Array.Empty<SatAttempt>(), pass, target, outer, background);
            }
            // every mode of one satellite shares a sample rate here, so one recording serves all the attempts
            var rate = modes[0].SampleRate;
            if (modes[0].NeedsWideSdr || FrequencyOf(target) > SatCatalog.MaxFreqMHz)
            {
                LastError = Loc.T("Serve un SDR a banda larga (Airspy/HackRF/SDRplay): un RTL-SDR non basta per questo segnale.", "A wide-band SDR (Airspy/HackRF/SDRplay) is needed: an RTL-SDR cannot do this signal.");
                AddLog(LastError);
                if (pass != null) { pass.State = "skipped"; PassesChanged?.Invoke(); }
                StatusChanged?.Invoke();
                return Task.CompletedTask;
            }
            var attempts = modes.Where(m => m.SampleRate == rate).Select(m => new SatAttempt(m.Name, m.Pipeline, m.Extra)).ToList();
            return RecordCoreAsync(target.Name, FrequencyOf(target), rate, endUtc, attempts, pass, target, outer, background);
        }

        /// <summary>Any SatDump pipeline: records <paramref name="minutes"/> minutes on <paramref name="freqMHz"/> and decodes it.</summary>
        public Task CaptureFreeAsync(SatPipelineInfo pipeline, double freqMHz, int sampleRate, int minutes, string extra, CancellationToken token = default)
        {
            var attempts = new List<SatAttempt> { new(pipeline.Name, pipeline.Id, (extra ?? "").Trim()) };
            return RecordCoreAsync(pipeline.Name, freqMHz, sampleRate, DateTime.UtcNow.AddMinutes(Math.Max(1, minutes)), attempts, null, null, token);
        }

        // ------------------------------------------------------------------ continuous decoding

        public bool IsContinuous { get; private set; }
        /// <summary>True when the last recording was cut short because the disk was nearly full.</summary>
        public bool DiskGuardHit { get; private set; }
        private CancellationTokenSource? _continuousCts;

        private static long MinFreeBytes(SatSettings s) => Math.Max(1, s.MinFreeGB) * 1_000_000_000L;

        private static bool DiskTooFull(SatSettings s)
        {
            try { return new DriveInfo(Path.GetPathRoot(OutputRoot)!).AvailableFreeSpace < MinFreeBytes(s); }
            catch { return false; }
        }

        /// <summary>Fixed beam (geostationary, Inmarsat...) decoded without a time limit: segments of <paramref name="segmentMinutes"/> minutes until Stop.</summary>
        public Task CaptureContinuousAsync(SatTarget target, int segmentMinutes, CancellationToken token = default) =>
            RunContinuousAsync(target.Name, segmentMinutes, (end, t) => RecordTargetAsync(target, end, null, t, background: true), token);

        public Task CaptureFreeContinuousAsync(SatPipelineInfo pipeline, double freqMHz, int sampleRate, int segmentMinutes, string extra, CancellationToken token = default)
        {
            var attempts = new List<SatAttempt> { new(pipeline.Name, pipeline.Id, (extra ?? "").Trim()) };
            return RunContinuousAsync(pipeline.Name, segmentMinutes, (end, t) => RecordCoreAsync(pipeline.Name, freqMHz, sampleRate, end, attempts, null, null, t, backgroundDecode: true), token);
        }

        /// <summary>
        /// Records one segment after another; each is decoded in the background while the next one records, so results keep
        /// appearing. Between two segments the dongle is released and claimed again (a gap of a few seconds). Ends on Stop, when
        /// the disk is nearly full, or when a segment cannot even start.
        /// </summary>
        private async Task RunContinuousAsync(string name, int segmentMinutes, Func<DateTime, CancellationToken, Task> segment, CancellationToken outer)
        {
            if (IsContinuous || IsRecording) { AddLog(Loc.T($"Decodifica continua di {name} non avviata: c'è già una registrazione in corso.", $"Continuous decoding of {name} not started: a recording is already running.")); return; }
            segmentMinutes = Math.Clamp(segmentMinutes, 1, 60);
            _continuousCts = CancellationTokenSource.CreateLinkedTokenSource(outer);
            var token = _continuousCts.Token;
            IsContinuous = true; DiskGuardHit = false; StatusChanged?.Invoke();
            AddLog(Loc.T($"Decodifica continua di {name}: segmenti da {segmentMinutes} min, fino a Stop.", $"Continuous decoding of {name}: {segmentMinutes}-min segments until Stop."));
            var n = 0;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    n++; var started = DateTime.UtcNow;
                    await segment(started.AddMinutes(segmentMinutes), token);
                    if (DiskGuardHit) break;
                    if (!token.IsCancellationRequested && DateTime.UtcNow - started < TimeSpan.FromSeconds(20))
                    {
                        AddLog(Loc.T("Il segmento non è partito (dongle o SatDump non disponibili): decodifica continua interrotta.", "The segment did not start (dongle or SatDump unavailable): continuous decoding stopped."));
                        break;
                    }
                }
            }
            finally
            {
                IsContinuous = false; _continuousCts?.Dispose(); _continuousCts = null;
                AddLog(Loc.T($"Decodifica continua finita: {n} segmenti.", $"Continuous decoding finished: {n} segments."));
                StatusChanged?.Invoke();
            }
        }

        private static string WeakSignalText(double level) => Loc.T(
            $"Segnale quasi assente (livello IQ {level:0.0}/127): controlla che l'antenna sia collegata e che il cavo non sia interrotto, poi alza il guadagno.",
            $"Signal almost absent (IQ level {level:0.0}/127): check that the antenna is connected and the cable is intact, then raise the gain.");

        private static string Safe(string s) { foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_'); return s.Replace(' ', '_'); }

        private async Task RecordCoreAsync(string name, double freqMHz, int rate, DateTime endUtc, IReadOnlyList<SatAttempt> attempts, SatPass? pass, SatTarget? target, CancellationToken outer, bool backgroundDecode = false)
        {
            if (IsRecording) { AddLog(Loc.T($"Registrazione di {name} non avviata: ne è già in corso un'altra ({CurrentName}).", $"Recording of {name} not started: another one is already running ({CurrentName}).")); return; }          // a decode of the previous pass may still be running: it does not need the dongle
            var s = SettingsStore.Load();
            var rawOnly = attempts.Count == 0;      // a satellite with no decoding mode: the IQ is only recorded and kept
            if (!rawOnly && !SatDumpInstalled && !attempts.All(a => a.Pipeline == "noaa_apt" || a.Pipeline == "noaa_hrpt" || a.Pipeline == "meteor_hrpt" || a.Pipeline == "goes_hrit" || a.Pipeline == "elektro_lrit" || a.Pipeline == "elektro_hrit" || a.Pipeline == "gk2a_lrit" || a.Pipeline == "inmarsat_std_c" || a.Pipeline == "inmarsat_aero_105" || a.Pipeline == "inmarsat_aero_84" || a.Pipeline == "fengyun4_a_lrit" || a.Pipeline == "fengyun4_b_lrit" || a.Pipeline == "fengyun4_a_hrit" || a.Pipeline == "metop_ahrpt" || a.Pipeline == "fengyun3_c_ahrpt" || a.Pipeline == "orbcomm" || a.Pipeline == "iridium" || a.Pipeline == "inmarsat_aero_6" || a.Pipeline == "inmarsat_aero_12" || SatPipelines.GenericLink(a.Pipeline) != null || IsNativeLrpt(a.Pipeline))) { LastError = Loc.T("Questo modo non è ancora decodificabile da SDRCrew: l'IQ registrato resta nella cartella.", "SDRCrew cannot decode this mode yet: the recorded IQ stays in the folder."); AddLog(LastError); StatusChanged?.Invoke(); return; }
            Directory.CreateDirectory(OutputRoot);

            // IQ is 2 bytes per sample: say so before a long capture fills the disk
            var useLive = !rawOnly && s.LiveDecode && !s.KeepRaw && LivePipelines.Contains(attempts[0].Pipeline);
            var needBytes = useLive ? 0 : (long)rate * 2 * Math.Max(0, (long)(endUtc - DateTime.UtcNow).TotalSeconds);
            try
            {
                var free = new DriveInfo(Path.GetPathRoot(OutputRoot)!).AvailableFreeSpace;
                if (!useLive && free < needBytes + MinFreeBytes(s))
                {
                    LastError = Loc.T($"Spazio su disco insufficiente: servono {needBytes / 1_000_000_000.0:0.0} GB per la registrazione più {MinFreeBytes(s) / 1_000_000_000.0:0.0} GB da lasciare sempre liberi (impostazione «Spazio libero minimo sul disco»), ma ci sono solo {free / 1_000_000_000.0:0.0} GB.", $"Not enough disk space: the recording needs {needBytes / 1_000_000_000.0:0.0} GB plus {MinFreeBytes(s) / 1_000_000_000.0:0.0} GB that must stay free (setting \"Minimum free disk space\"), but only {free / 1_000_000_000.0:0.0} GB are free.");
                    AddLog(LastError);
                    if (pass != null) { pass.State = "skipped"; PassesChanged?.Invoke(); }
                    StatusChanged?.Invoke();
                    return;
                }
            }
            catch { }

            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            var folder = Path.Combine(OutputRoot, $"{Safe(name)}_{stamp}");
            Directory.CreateDirectory(folder);
            var raw = Path.Combine(folder, "pass.cu8");

            if (_claim == null) { AddLog(Loc.T("Registrazione non avviata: motore satelliti non collegato al gestore dei dongle.", "Recording not started: satellite engine is not attached to the dongle manager.")); return; }
            DeviceIndex = s.DeviceIndex;
            AddLog(Loc.T($"Richiedo il dongle #{s.DeviceIndex} per {name}…", $"Requesting dongle #{s.DeviceIndex} for {name}…"));
            try { await _claim(s.DeviceIndex); }
            catch (Exception ex)
            {
                LastError = ex.Message; AddLog(Loc.T("Dongle non disponibile: ", "Dongle not available: ") + ex.Message);
                if (pass != null) { pass.State = "skipped"; PassesChanged?.Invoke(); }
                StatusChanged?.Invoke();
                return;
            }

            _recordCts = CancellationTokenSource.CreateLinkedTokenSource(outer);
            var token = _recordCts.Token;
            IsRecording = true; _currentPass = pass; CurrentName = name; RecordingStartUtc = DateTime.UtcNow; RecordingEndUtc = endUtc; _bytes = 0; LastError = null; IqLevel = 0; DecodeProgress = "";
            if (pass != null) { pass.State = "recording"; PassesChanged?.Invoke(); }
            AddLog(Loc.T("Registro ", "Recording ") + name + $" ({freqMHz.ToString("0.000", CultureInfo.InvariantCulture)} MHz, {rate / 1000.0:0.#} kS/s)…");
            StatusChanged?.Invoke();
            if (target != null && !target.IsGeo) StartRotator(target);
            LiveOutcome? live = null;
            try
            {
              if (useLive)
              {
                live = await RunLiveAsync(name, freqMHz, rate, endUtc, attempts[0], folder, s, token);
              }
              else
              {
                using var client = await RtlTcp.ConnectAsync(s.DeviceIndex);
                var stream = client.GetStream();
                RtlTcp.Send(stream, RtlTcp.CmdSampleRate, rate);
                RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, (long)Math.Round(freqMHz * 1e6));
                var buffer = new byte[rate / 5 * 2];      // 200 ms
                await using var file = new FileStream(raw, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
                var first = true; var lastDisk = DateTime.UtcNow; var weakWarned = false;
                double levelSum = 0; long levelN = 0; var lastLog = DateTime.UtcNow; var lastFft = DateTime.MinValue;
                while (DateTime.UtcNow < endUtc && !token.IsCancellationRequested)
                {
                    if (DateTime.UtcNow - lastDisk >= TimeSpan.FromSeconds(5)) { lastDisk = DateTime.UtcNow; if (DiskTooFull(s)) { DiskGuardHit = true; break; } }
                    await RtlTcp.ReadExactAsync(stream, buffer, token);
                    if (first) { first = false; continue; }   // the first block can still hold the previous tuning
                    await file.WriteAsync(buffer, token);
                    Interlocked.Add(ref _bytes, buffer.Length);
                    double blockSum = 0; var blockN = 0;
                    for (var i = 0; i < buffer.Length; i += 64) { blockSum += Math.Abs(buffer[i] - 127.5); blockN++; }
                    levelSum += blockSum; levelN += blockN; IqLevel = blockSum / Math.Max(1, blockN);
                    if (DateTime.UtcNow - lastFft > TimeSpan.FromMilliseconds(330)) { lastFft = DateTime.UtcNow; EmitFft(buffer); }
                    // every 30 s: how much was recorded and the raw IQ level (0 = dead dongle, ~127 = saturated)
                    if (DateTime.UtcNow - lastLog >= TimeSpan.FromSeconds(30))
                    {
                        lastLog = DateTime.UtcNow;
                        var meanAbs = levelSum / Math.Max(1, levelN);
                        if (!weakWarned && meanAbs < 1.5) { weakWarned = true; AddLog(WeakSignalText(meanAbs)); }
                        AppLog.Write("Satellite", $"registrazione: {RecordedBytes / 1_000_000.0:0} MB, livello IQ medio {levelSum / Math.Max(1, levelN):0.0}/127, mancano {Math.Max(0, (int)(endUtc - DateTime.UtcNow).TotalSeconds)} s");
                    }
                }
                if (DiskGuardHit) AddLog(Loc.T($"Disco quasi pieno (meno di {s.MinFreeGB} GB liberi): registrazione fermata, decodifico quanto registrato.", $"Disk almost full (under {s.MinFreeGB} GB free): recording stopped, decoding what was recorded."));
                AppLog.Write("Satellite", $"registrazione finita: {RecordedBytes / 1_000_000.0:0} MB, livello IQ medio {levelSum / Math.Max(1, levelN):0.0}/127");
              }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Errore di registrazione: ", "Recording error: ") + ex.Message); }
            finally
            {
                IsRecording = false; _currentPass = null;
                StopRotator();
                try { _release?.Invoke(s.DeviceIndex); } catch { }
                StatusChanged?.Invoke();
            }

            if (live != null)
            {
                _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = name, Pipeline = attempts[0].Pipeline, SampleRate = rate, FrequencyMHz = freqMHz, Format = "cu8", TimeUtc = DateTime.UtcNow, Norad = pass?.Target.Norad ?? 0, MaxElevationDeg = Math.Round(pass?.MaxElevationDeg ?? 0, 1) }); SendAdifUdp(folder);
                FinishLive(live, folder, name, attempts[0], rate, pass);
                return;
            }
            if (!File.Exists(raw) || new FileInfo(raw).Length < rate * 2L * 5) { AddLog(Loc.T("Registrazione troppo corta, niente da decodificare.", "Recording too short, nothing to decode.")); if (pass != null) { pass.State = "failed"; PassesChanged?.Invoke(); } try { Directory.Delete(folder, true); } catch { } return; }
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = name, Pipeline = rawOnly ? "" : attempts[0].Pipeline, SampleRate = rate, FrequencyMHz = freqMHz, Format = "cu8", TimeUtc = DateTime.UtcNow, Norad = pass?.Target.Norad ?? 0, MaxElevationDeg = Math.Round(pass?.MaxElevationDeg ?? 0, 1) }); SendAdifUdp(folder);
            if (rawOnly)
            {
                AddLog(Loc.T($"{name}: registrazione IQ salvata ({new FileInfo(raw).Length / 1_000_000.0:0} MB, {freqMHz:0.000} MHz, {rate / 1000.0:0.#} kS/s). Per questo satellite non c'è un decodificatore automatico: aprila da «Risultati» in SatDump, oppure da «Da file» con una pipeline a scelta.",
                    $"{name}: IQ recording saved ({new FileInfo(raw).Length / 1_000_000.0:0} MB, {freqMHz:0.000} MHz, {rate / 1000.0:0.#} kS/s). There is no automatic decoder for this satellite: open it from \"Results\" in SatDump, or from \"From file\" with a pipeline of your choice."));
                if (pass != null) { pass.State = "done"; PassesChanged?.Invoke(); }
                StatusChanged?.Invoke();
                var rawFile = raw;
                _ = Task.Run(() =>
                {
                    try
                    {
                        var frames = new List<byte[]>();
                        try { SatSpectrogram.Render(rawFile, Path.Combine(folder, "decoded", "spettrogramma.png")); } catch { }
                        SatTelemetry.Norad = target?.Norad ?? 0;
                        var res = SatIqPostDecoder.Decode(rawFile, Path.Combine(folder, "decoded"), rate, null, frames.Add);
                        if (s.SatNogsUpload && !string.IsNullOrWhiteSpace(s.SatNogsStation) && target != null && target.Norad > 0 && _hasObserver && frames.Count > 0)
                            foreach (var fr in frames)
                            {
                                try { var code = SatNogsUploader.SendAsync(target.Norad, s.SatNogsStation.Trim(), s.SatNogsToken, _obsLat, _obsLon, DateTime.UtcNow, fr).GetAwaiter().GetResult(); AddLog($"SatNOGS DB: {Ax25Text.Describe(fr).Split(':')[0]} → HTTP {code}"); }
                                catch (Exception ex) { AddLog("SatNOGS DB: " + ex.Message); break; }
                            }
                        AddLog(name + ": " + res.Report + ".");
                        var outDir = Path.Combine(folder, "decoded");
                        var files = Directory.Exists(outDir) ? Directory.GetFiles(outDir, "*.txt").OrderBy(f => f).ToList() : new List<string>();
                        RecordingReady?.Invoke(new SatRecording { Name = name, Folder = folder, TimeUtc = DateTime.UtcNow, Files = files, Pipeline = "", SampleRate = rate, FrequencyMHz = freqMHz, HasRaw = true });
                    }
                    catch (Exception ex) { AddLog(Loc.T($"{name}: decodifica nativa non riuscita: ", $"{name}: native decoding failed: ") + ex.Message); }
                });
                return;
            }
            // A recorded pass is decoded in the background so the dongle is free for the next pass straight away
            var decode = DecodeAsync(raw, folder, name, attempts, rate, "cu8", pass, s.KeepRaw, ownsInput: true, level: "baseband");
            if (pass == null && !backgroundDecode) await decode; else _ = decode;
        }


        // ------------------------------------------------------------------ live decoding (SatDump live on the shared dongle)

        private sealed record LiveOutcome(List<string> Images, List<string> Others, bool EverLocked);

        /// <summary>
        /// Runs <c>satdump live</c> against the hub's rtl_tcp server for the length of the pass: the picture is built while the satellite
        /// is overhead, and SatDump's Deframer state is shown as a lock indicator. SatDump is the only client of the dongle meanwhile.
        /// </summary>
        private async Task<LiveOutcome> RunLiveAsync(string name, double freqMHz, int rate, DateTime endUtc, SatAttempt attempt, string folder, SatSettings s, CancellationToken token)
        {
            var port = await RtlTcpHub.Instance.EnsureAsync(s.DeviceIndex);
            var outDir = Path.Combine(folder, "decoded");
            var seconds = Math.Max(30, (int)Math.Ceiling((endUtc - DateTime.UtcNow).TotalSeconds));
            var args = new StringBuilder();
            args.Append("live ").Append(attempt.Pipeline).Append(" \"").Append(outDir).Append('"')
                .Append(" --source rtltcp --ip_address 127.0.0.1 --port ").Append(port)
                .Append(" --samplerate ").Append(rate).Append(" --frequency ").Append((long)Math.Round(freqMHz * 1e6));
            if (s.GainAuto || s.RtlAgc) args.Append(" --agc true");
            else args.Append(" --gain ").Append(Math.Round(s.GainTenthsDb / 10.0).ToString(CultureInfo.InvariantCulture));
            if (s.PpmError != 0) args.Append(" --ppm_correction ").Append(s.PpmError);
            var fftPort = FreePort();
            args.Append(" --timeout ").Append(seconds).Append(" --finish_processing true")
                .Append(" --fft_enable true --fft_size 512 --fft_rate 3 --http_server 127.0.0.1:").Append(fftPort);
            if (!string.IsNullOrWhiteSpace(attempt.Extra)) args.Append(' ').Append(attempt.Extra.Replace("--dc_block", "").Trim());

            IsLiveDecode = true; Locked = null; LockText = Loc.T("avvio SatDump…", "starting SatDump…");
            AddLog(Loc.T("Decodifica dal vivo con SatDump: ", "Live decoding with SatDump: ") + attempt.Label);
            StatusChanged?.Invoke();
            var logBuf = new StringBuilder();
            var everLocked = false; var lastSnr = ""; var lastBer = "";
            var psi = new ProcessStartInfo
            {
                FileName = SatDumpExe, Arguments = args.ToString(), WorkingDirectory = SatDumpDir,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            try
            {
                using var p = ExternalTool.Start(psi) ?? throw new InvalidOperationException("SatDump did not start");
                void OnLine(string? l)
                {
                    if (l == null) return;
                    lock (logBuf) logBuf.AppendLine(l);
                    var m = Regex.Match(l, @"deframer\s*:\s*(\w+)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        Locked = m.Groups[1].Value.Equals("SYNCED", StringComparison.OrdinalIgnoreCase);
                        if (Locked == true) everLocked = true;
                    }
                    var snr = Regex.Match(l, @"SNR\s*:\s*(-?[\d.]+)\s*dB", RegexOptions.IgnoreCase);
                    var ber = Regex.Match(l, @"BER\s*:\s*([\d.]+)", RegexOptions.IgnoreCase);
                    if (snr.Success) lastSnr = snr.Groups[1].Value;
                    if (ber.Success) lastBer = ber.Groups[1].Value;
                    if (m.Success || snr.Success || ber.Success)
                    {
                        var parts = new List<string>();
                        if (double.TryParse(lastSnr, NumberStyles.Float, CultureInfo.InvariantCulture, out var sv)) parts.Add($"SNR {sv:0.0} dB");
                        if (double.TryParse(lastBer, NumberStyles.Float, CultureInfo.InvariantCulture, out var bv)) parts.Add($"BER {bv:0.00}");
                        LockText = string.Join(" · ", parts);
                        StatusChanged?.Invoke();
                    }
                }
                p.OutputDataReceived += (_, e) => OnLine(e.Data);
                p.ErrorDataReceived += (_, e) => OnLine(e.Data);
                p.BeginOutputReadLine(); p.BeginErrorReadLine();

                var fftCts = new CancellationTokenSource();
                _ = Task.Run(() => PollFftAsync(fftPort, fftCts.Token));
                // while it runs: the signal level from the hub (SatDump holds the only connection), until the pass ends or Stop is pressed
                var weakWarned = false; double weakSum = 0; var weakN = 0;
                var exited = Task.Run(() => p.WaitForExit(6 * 60 * 60 * 1000));
                while (!exited.IsCompleted)
                {
                    var r = RtlTcpHub.Instance.GetReading(s.DeviceIndex);
                    if (r != null) IqLevel = Math.Clamp((r.TotalDbfs + 60) / 60.0, 0, 1) * 127;
                    if (r != null && !weakWarned) { weakSum += r.TotalDbfs; if (++weakN == 45) { weakWarned = true; if (weakSum / weakN < -36) AddLog(WeakSignalText(Math.Clamp((weakSum / weakN + 60) / 60.0, 0, 1) * 127)); } }
                    if (token.IsCancellationRequested || DateTime.UtcNow > endUtc.AddSeconds(20))
                    {
                        // a graceful stop lets SatDump run its finish-processing stage (the pictures are written there)
                        ConsoleCtrl.StopGracefully(p);
                        await Task.WhenAny(exited, Task.Delay(TimeSpan.FromMinutes(5)));
                        if (!p.HasExited) { try { p.Kill(true); } catch { } }
                        break;
                    }
                    await Task.WhenAny(exited, Task.Delay(1000));
                }
                p.WaitForExit();
                fftCts.Cancel();
                string text; lock (logBuf) text = logBuf.ToString();
                try { File.WriteAllText(Path.Combine(folder, "satdump_live.log"), text); } catch { } try { File.WriteAllText(Path.Combine(BaseDir, "last_live.log"), text); } catch { }
                var tail = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).TakeLast(30);
                AppLog.Write("Satellite", $"SatDump live uscita {(p.HasExited ? p.ExitCode : -1)}; ultime righe:");
                foreach (var l in tail) AppLog.Write("Satellite", "  satdump: " + l);
            }
            finally { IsLiveDecode = false; }

            var images = new List<string>(); var others = new List<string>();
            if (Directory.Exists(outDir))
                foreach (var f in Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories).OrderBy(f => f))
                {
                    var ext = Path.GetExtension(f);
                    if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase)) images.Add(f);
                    else if (TextExt.Contains(ext) && !SkipNames.Contains(Path.GetFileName(f)) && new FileInfo(f).Length > 0) others.Add(f);
                }
            return new LiveOutcome(images, others, everLocked);
        }


        private static int FreePort()
        {
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start(); var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop();
            return port;
        }

        // SatDump serves its spectrum at http://127.0.0.1:port/api as {"fft_values":[...]}
        private async Task PollFftAsync(int port, CancellationToken token)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var json = await http.GetStringAsync($"http://127.0.0.1:{port}/api", token);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("fft_values", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                    {
                        var v = new float[arr.GetArrayLength()]; var i = 0;
                        foreach (var x in arr.EnumerateArray()) v[i++] = (float)x.GetDouble();
                        FftFrame?.Invoke(v);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception) { /* the server takes a moment to come up, or one answer was late */ }
                try { await Task.Delay(330, token); } catch (OperationCanceledException) { break; }
            }
        }

        // 512-point spectrum of the last block of 8-bit IQ (Hann window), in dB, DC in the middle
        private void EmitFft(byte[] iq)
        {
            const int n = 512;
            if (iq.Length < n * 2) return;
            var buf = new Complex[n];
            var off = iq.Length - n * 2;
            for (var i = 0; i < n; i++)
            {
                var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
                buf[i] = new Complex((iq[off + 2 * i] - 127.5) / 127.5 * w, (iq[off + 2 * i + 1] - 127.5) / 127.5 * w);
            }
            Fft.Forward(buf);
            var outv = new float[n];
            for (var k = 0; k < n; k++)
            {
                var src = (k + n / 2) % n;                                  // fftshift
                var m = buf[src].Magnitude / n;
                outv[k] = (float)(20 * Math.Log10(Math.Max(m, 1e-9)));
            }
            FftFrame?.Invoke(outv);
        }

        private void FinishLive(LiveOutcome r, string folder, string name, SatAttempt attempt, int rate, SatPass? pass)
        {
            if (r.Images.Count + r.Others.Count == 0)
            {
                AddLog(Loc.T("Nessuna immagine: il segnale era troppo debole o assente" + (r.EverLocked ? " (SatDump si era agganciato ma non ha prodotto immagini)." : " (nessun aggancio)."),
                             "No picture: the signal was too weak or missing" + (r.EverLocked ? " (SatDump locked but made no picture)." : " (never locked).")));
                try { Directory.Delete(folder, recursive: true); } catch { }
                if (pass != null) { pass.State = "failed"; PassesChanged?.Invoke(); }
                StatusChanged?.Invoke();
                return;
            }
            var rec = new SatRecording
            {
                Name = name, Folder = folder, TimeUtc = DateTime.UtcNow, Images = r.Images, Files = r.Others,
                Pipeline = attempt.Pipeline, SampleRate = rate, HasRaw = false,
            };
            AddLog(Loc.T($"Fatto (dal vivo): {r.Images.Count} immagini, {r.Others.Count} altri file.", $"Done (live): {r.Images.Count} images, {r.Others.Count} other files."));
            if (pass != null) { pass.State = "done"; PassesChanged?.Invoke(); }
            RecordingReady?.Invoke(rec);
            StatusChanged?.Invoke();
        }

        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _toCompose = new();

        /// <summary>Ends a decode; after the last one, the colour composites of the folders just written are built in the background.</summary>
        private void EndDecoding()
        {
            if (Interlocked.Decrement(ref _decoding) > 0 || _toCompose.IsEmpty) return;
            Task.Run(() =>
            {
                while (_toCompose.TryDequeue(out var folder))
                {
                    try { SatDumpScripts.ApplyToFolder(folder, m => AddLog(m)); }
                    catch (Exception ex) { AddLog(Loc.T("Composizioni non riuscite: ", "Composites failed: ") + ex.Message); }
                }
                StatusChanged?.Invoke();
            });
        }

        /// <summary>When the logger link is on, sends the recording just saved in <paramref name="folder"/> as an ADIF record by UDP.</summary>
        private void SendAdifUdp(string folder)
        {
            try
            {
                var s = SettingsStore.Load(); if (!s.AdifUdpEnabled || s.AdifUdpHost.Length == 0) return;
                var mp = Path.Combine(folder, "meta.json"); if (!File.Exists(mp)) return;
                var m = JsonSerializer.Deserialize<RecordingMeta>(File.ReadAllText(mp)); if (m == null) return;
                var name = m.Name; var i = name.IndexOf("  ", StringComparison.Ordinal); if (i > 0) name = name[..i];
                var grid = _hasObserver ? SatObservationLog.Locator(_obsLat, _obsLon) : "";
                SatObservationLog.SendAdif(new SatObservation(m.TimeUtc, m.TimeUtc, name, m.Norad, m.FrequencyMHz, m.Pipeline, m.MaxElevationDeg, 0, grid, ""), s.AdifUdpHost, s.AdifUdpPort);
            }
            catch (Exception ex) { AddLog(Loc.T("Invio ADIF al registro non riuscito: ", "Sending ADIF to the logger failed: ") + ex.Message); }
        }

        private static void WriteMeta(string folder, RecordingMeta m)
        {
            try { File.WriteAllText(Path.Combine(folder, "meta.json"), JsonSerializer.Serialize(m)); } catch { }
        }

        // ------------------------------------------------------------------ decoding

        /// <summary>
        /// Tries each attempt in turn on the recording until one gives results. <paramref name="ownsInput"/>: the file is ours
        /// (a fresh recording), so it is deleted when nothing came out of it - a recording of nothing is dead weight at ~35 MB/min.
        /// </summary>
        public async Task DecodeAsync(string inputFile, string folder, string name, IReadOnlyList<SatAttempt> attempts, int sampleRate, string format,
                                      SatPass? pass, bool keepRaw, bool ownsInput, string level)
        {
            Interlocked.Increment(ref _decoding); DecodeProgress = "";
            if (pass != null) { pass.State = "decoding"; PassesChanged?.Invoke(); }
            StatusChanged?.Invoke();
            List<string> images = new(), others = new();
            var usedLabel = "";
            if (format == "cu8" && sampleRate > 0 && File.Exists(inputFile)) { try { SatSpectrogram.Render(inputFile, Path.Combine(folder, "decoded", "spettrogramma.png")); } catch { } }      // a picture of the whole recording, kept with the results
            try
            {
                foreach (var a in attempts)
                {
                    // NOAA APT has a decoder of our own: SatDump is only the fallback
                    if (a.Pipeline == "noaa_apt" && format == "cu8" && sampleRate % 48000 == 0)
                    {
                        AddLog(Loc.T("Decodifico APT con il decodificatore nativo…", "Decoding APT with the native decoder…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var apt = await Task.Run(() => AptDecoder.DecodeAudio(AptDecoder.AudioFromIq(inputFile, sampleRate), 20800));
                            if (apt.Lines >= 40 && apt.MeanSyncCorrelation >= 0.6)
                            {
                                var pngs = AptDecoder.SavePictures(apt, nativeDir);
                                images = pngs.OrderByDescending(p => Path.GetFileName(p) == "apt_A.png" ? 1 : 0).ToList();
                                usedLabel = a.Label + " (nativo)";
                                AddLog(Loc.T($"APT nativo: {apt.Lines} righe, {apt.SyncedLines} agganciate (correlazione {apt.MeanSyncCorrelation:0.00}).", $"Native APT: {apt.Lines} lines, {apt.SyncedLines} locked (correlation {apt.MeanSyncCorrelation:0.00})."));
                                if (apt.Calibrated) AddLog(Loc.T($"APT: livelli calibrati con le barre di telemetria (canale A {apt.ChannelA}, B {apt.ChannelB}).", $"APT: levels calibrated from the telemetry wedges (channel A {apt.ChannelA}, B {apt.ChannelB})."));
                                break;
                            }
                            AddLog(Loc.T("APT nativo: nessun aggancio sufficiente, provo con SatDump.", "Native APT: no usable lock, trying SatDump."));
                        }
                        catch (Exception ex) { AddLog(Loc.T("APT nativo non riuscito: ", "Native APT failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // Meteor-M LRPT (OQPSK) has a receiver of our own too: SatDump is only the fallback
                    if (IsNativeLrpt(a.Pipeline) && format == "cu8" && sampleRate >= 216_000)
                    {
                        AddLog(Loc.T("Decodifico LRPT con il ricevitore nativo…", "Decoding LRPT with the native receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var symRate = a.Pipeline.EndsWith("_80k") ? 80000.0 : 72000.0;
                            var lr = await Task.Run(() => LrptNative.DecodeCu8(inputFile, sampleRate, symRate, nativeDir, p => DecodeProgress = p, m => AddLog("LRPT: " + m), nn => SatCatalog.Targets.FirstOrDefault(x => x.Norad == nn) is { } lt && TryGetTleLines(lt, out var l1, out var l2) ? (l1, l2) : null));
                            if (lr.Images.Count > 0)
                            {
                                images = lr.Images; usedLabel = a.Label + " (nativo)";
                                AddLog(Loc.T($"LRPT nativo: {lr.FramesGood} frame corretti ({lr.FramesBad} persi), {lr.Segments} segmenti d'immagine, {lr.Locks} agganci.", $"Native LRPT: {lr.FramesGood} good frames ({lr.FramesBad} lost), {lr.Segments} image segments, {lr.Locks} locks."));
                                break;
                            }
                            AddLog(Loc.T("LRPT nativo: nessun aggancio sufficiente" + (SatDumpInstalled ? ", provo con SatDump." : "."), "Native LRPT: no usable lock" + (SatDumpInstalled ? ", trying SatDump." : ".")));
                        }
                        catch (Exception ex) { AddLog(Loc.T("LRPT nativo non riuscito: ", "Native LRPT failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // NOAA HRPT (AVHRR 5 channels) has a receiver of our own too
                    if (a.Pipeline == "noaa_hrpt" && format == "cu8" && sampleRate >= 2_000_000)
                    {
                        AddLog(Loc.T("Decodifico HRPT con il ricevitore nativo…", "Decoding HRPT with the native receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            IReadOnlyList<HrptNative.Frame>? hrFrames = null;
                            var hr = await Task.Run(() => HrptNative.DecodeCu8(inputFile, sampleRate, nativeDir, p => DecodeProgress = p, m => AddLog(m), fr => hrFrames = fr));
                            if (hr.Images.Count > 0)
                            {
                                images = hr.Images.ToList(); usedLabel = a.Label + " (nativo)";
                                AddLog(Loc.T($"HRPT nativo: {hr.FramesGood} frame corretti su {hr.FramesTotal}.", $"Native HRPT: {hr.FramesGood} good frames of {hr.FramesTotal}."));
                                // calibration in brightness temperature and, with the orbital elements of the pass, maps with coastlines
                                try
                                {
                                    if (hrFrames != null && hrFrames.Count >= 60)
                                    {
                                        var words = hrFrames.SelectMany(fr => fr.Words.Select(w => (ushort)w)).ToArray(); var scid = pass != null && pass.Target.Norad == 33591 ? 119 : 0;
                                        var ex = NoaaHrpt.ParseWords(words, File.GetLastWriteTimeUtc(inputFile).Year, scid);
                                        var extra = NoaaHrpt.Finish(ex, Path.Combine(nativeDir, "calibrato"), m => AddLog(m), () => pass != null && TryGetTleLines(pass.Target, out var t1, out var t2) ? (t1, t2) : null, words: words);
                                        images.AddRange(extra.Images.Where(i => Path.GetFileName(i).Contains("_bt") || Path.GetFileName(i).StartsWith("mappa") || Path.GetFileName(i).StartsWith("hirs_") || Path.GetFileName(i).StartsWith("amsu_a_") || Path.GetFileName(i).StartsWith("mhs_h")));
                                    }
                                }
                                catch (Exception ex) { AddLog(Loc.T("Calibrazione/mappa HRPT non riuscite: ", "HRPT calibration/map failed: ") + ex.Message); }
                                break;
                            }
                            AddLog(Loc.T("HRPT nativo: nessun aggancio sufficiente" + (SatDumpInstalled ? ", provo con SatDump." : "."), "Native HRPT: no usable lock" + (SatDumpInstalled ? ", trying SatDump." : ".")));
                        }
                        catch (Exception ex) { AddLog(Loc.T("HRPT nativo non riuscito: ", "Native HRPT failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // Meteor-M HRPT (MSU-MR 6 channels): native too
                    if (a.Pipeline == "meteor_hrpt" && format == "cu8" && sampleRate >= 2_000_000)
                    {
                        AddLog(Loc.T("Decodifico HRPT Meteor con il ricevitore nativo…", "Decoding Meteor HRPT with the native receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var mr = await Task.Run(() => MeteorHrpt.DecodeCu8(inputFile, sampleRate, nativeDir, p => DecodeProgress = p, m => AddLog(m), nn => SatCatalog.Targets.FirstOrDefault(x => x.Norad == nn) is { } mt && TryGetTleLines(mt, out var m1, out var m2) ? (m1, m2) : null));
                            if (mr.Images.Count > 0) { images = mr.Images.ToList(); usedLabel = a.Label + " (nativo)"; break; }
                            AddLog(Loc.T("HRPT Meteor nativo: nessuna riga d'immagine agganciata.", "Native Meteor HRPT: no image line locked."));
                        }
                        catch (Exception ex) { AddLog(Loc.T("HRPT Meteor nativo non riuscito: ", "Native Meteor HRPT failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // FengYun-3 AHRPT (QPSK 2.8 Msym/s, conv 3/4, VIRR 10 channels): native; the radio path is verified on a simulated link only (no real FY-3 IQ was available)
                    if (a.Pipeline == "fengyun3_c_ahrpt" && format == "cu8" && sampleRate >= 5_600_000)
                    {
                        AddLog(Loc.T("Decodifico AHRPT FengYun-3 con il ricevitore nativo (verificato solo in simulazione)…", "Decoding FengYun-3 AHRPT with the native receiver (verified in simulation only)…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded"); DateTime? mid = pass != null ? pass.StartUtc.AddTicks((pass.EndUtc - pass.StartUtc).Ticks / 2) : null;
                            var fy = await Task.Run(() => Fy3Virr.DecodeCu8(inputFile, sampleRate, nativeDir, 2_800_000, 3, p => DecodeProgress = p, m => AddLog(m), mid, () => pass != null && TryGetTleLines(pass.Target, out var t1, out var t2) ? (t1, t2) : null));
                            if (fy.Lines > 0) { images = fy.Images.ToList(); usedLabel = a.Label + " (nativo)"; break; }
                            AddLog(Loc.T("FengYun-3 nativo: nessuna riga VIRR agganciata.", "Native FengYun-3: no VIRR line locked."));
                        }
                        catch (Exception ex) { AddLog(Loc.T("FengYun-3 nativo non riuscito: ", "Native FengYun-3 failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // MetOp AHRPT (QPSK 2.33 Msym/s, AVHRR 5 channels): native, verified on a simulated signal only
                    if (a.Pipeline == "metop_ahrpt" && format == "cu8" && sampleRate >= 2_800_000)
                    {
                        AddLog(Loc.T("Decodifico AHRPT MetOp con il ricevitore nativo…", "Decoding MetOp AHRPT with the native receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var mo = await Task.Run(() => AhrptNative.DecodeCu8(inputFile, sampleRate, nativeDir, 2_333_333, 3, p => DecodeProgress = p, m => AddLog(m), () => pass != null && TryGetTleLines(pass.Target, out var t1, out var t2) ? (t1, t2) : null));
                            if (mo.Images.Count > 0) { images = mo.Images.ToList(); usedLabel = a.Label + " (nativo)"; break; }
                            AddLog(Loc.T("AHRPT MetOp nativo: nessuna riga AVHRR agganciata.", "Native MetOp AHRPT: no AVHRR line locked."));
                        }
                        catch (Exception ex) { AddLog(Loc.T("AHRPT MetOp nativo non riuscito: ", "Native MetOp AHRPT failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // GOES-R HRIT: native too (files and pictures; the weak-signal limit is noted in the roadmap)
                    if ((a.Pipeline == "goes_hrit" || a.Pipeline == "elektro_lrit" || a.Pipeline == "gk2a_lrit") && format == "cu8" && sampleRate >= (a.Pipeline == "goes_hrit" ? 1_500_000 : 500_000))
                    {
                        AddLog(Loc.T("Decodifico HRIT con il ricevitore nativo…", "Decoding HRIT with the native receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var gr = await Task.Run(() => GoesHritNative.DecodeCu8(inputFile, sampleRate, nativeDir, a.Pipeline == "elektro_lrit" ? 294_000 : a.Pipeline == "gk2a_lrit" ? 128_000 : 927_000, 8, p => DecodeProgress = p, m => AddLog(m)));
                            if (gr.Images.Count > 0 || gr.Files > 0) { images = gr.Images.ToList(); others = gr.Others.ToList(); usedLabel = a.Label + " (nativo)"; break; }
                            AddLog(Loc.T("HRIT nativo: nessun file completo" + (SatDumpInstalled ? ", provo con SatDump." : "."), "Native HRIT: no complete file" + (SatDumpInstalled ? ", trying SatDump." : ".")));
                        }
                        catch (Exception ex) { AddLog(Loc.T("HRIT nativo non riuscito: ", "Native HRIT failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // Inmarsat-C (STD-C) TDM/EGC: native too, text output
                    if (a.Pipeline == "inmarsat_std_c" && format == "cu8" && sampleRate >= 96_000)
                    {
                        AddLog(Loc.T("Decodifico STD-C con il ricevitore nativo…", "Decoding STD-C with the native receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var ir = await Task.Run(() => InmarsatC.DecodeCu8(inputFile, sampleRate, nativeDir, p => DecodeProgress = p));
                            AddLog(ir.Report + ".");
                            if (ir.Frames > 0) { others = Directory.GetFiles(nativeDir, "stdc.txt").ToList(); usedLabel = a.Label + " (nativo)"; break; }
                            AddLog(Loc.T("STD-C nativo: nessun frame agganciato" + (SatDumpInstalled ? ", provo con SatDump." : "."), "Native STD-C: no frame locked" + (SatDumpInstalled ? ", trying SatDump." : ".")));
                        }
                        catch (Exception ex) { AddLog(Loc.T("STD-C nativo non riuscito: ", "Native STD-C failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // Inmarsat Aero 600/1200 P channel: native too (verified on a real 600 bit/s audio sample)
                    if ((a.Pipeline == "inmarsat_aero_6" || a.Pipeline == "inmarsat_aero_12") && format == "cu8" && sampleRate >= 48_000)
                    {
                        AddLog(Loc.T("Decodifico Aero 600/1200 con il ricevitore nativo…", "Decoding Aero 600/1200 with the native receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var ar = await Task.Run(() => AeroPMsk.DecodeCu8(inputFile, sampleRate, nativeDir, p => DecodeProgress = p));
                            AddLog($"Aero: {ar.Frames} trame, {ar.Messages.Count} messaggi.");
                            if (ar.Frames > 0) { others = Directory.GetFiles(nativeDir, "aero.txt").ToList(); usedLabel = a.Label + " (nativo)"; break; }
                            AddLog(Loc.T("Aero 600/1200 nativo: nessuna trama" + (SatDumpInstalled ? ", provo con SatDump." : "."), "Native Aero 600/1200: no frame" + (SatDumpInstalled ? ", trying SatDump." : ".")));
                        }
                        catch (Exception ex) { AddLog(Loc.T("Aero 600/1200 nativo non riuscito: ", "Native Aero 600/1200 failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // Iridium L-band bursts: native; demodulator verified on a synthetic frame, frame layer by loopback only
                    if (a.Pipeline == "iridium" && format == "cu8" && sampleRate >= 1_000_000)
                    {
                        AddLog(Loc.T("Decodifico Iridium con il ricevitore nativo…", "Decoding Iridium with the native receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var ir = await Task.Run(() => IridiumNative.DecodeCu8(inputFile, sampleRate, (pass?.Target.FrequencyMHz ?? 1626.0) * 1e6, nativeDir, p => DecodeProgress = p));
                            AddLog($"Iridium: {ir.Bursts} burst.");
                            if (ir.Bursts > 0) { others = Directory.GetFiles(nativeDir, "iridium.txt").ToList(); usedLabel = a.Label + " (nativo)"; break; }
                            AddLog(Loc.T("Iridium nativo: nessun burst agganciato.", "Native Iridium: no burst locked."));
                        }
                        catch (Exception ex) { AddLog(Loc.T("Iridium nativo non riuscito: ", "Native Iridium failed: ") + ex.Message); }
                        continue;
                    }
                    // ORBCOMM downlink (137 MHz, 4800 baud): native, verified on two real recordings
                    if (a.Pipeline == "orbcomm" && format == "cu8" && sampleRate >= 200_000)
                    {
                        AddLog(Loc.T("Decodifico ORBCOMM con il ricevitore nativo…", "Decoding ORBCOMM with the native receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var orb = await Task.Run(() => OrbcommNative.DecodeCu8(inputFile, sampleRate, nativeDir, p => DecodeProgress = p));
                            AddLog($"ORBCOMM: {orb.Packets} " + Loc.T("pacchetti validi.", "valid packets."));
                            if (orb.Packets > 0) { others = Directory.GetFiles(nativeDir, "orbcomm.txt").ToList(); usedLabel = a.Label + " (nativo)"; break; }
                            AddLog(Loc.T("ORBCOMM nativo: nessun pacchetto con checksum valido.", "Native ORBCOMM: no packet with a valid checksum."));
                        }
                        catch (Exception ex) { AddLog(Loc.T("ORBCOMM nativo non riuscito: ", "Native ORBCOMM failed: ") + ex.Message); }
                        continue;
                    }
                    // Inmarsat Aero 10.5k P channel: native too (ACARS text)
                    if (a.Pipeline == "inmarsat_aero_105" && format == "cu8" && sampleRate >= 48_000)
                    {
                        AddLog(Loc.T("Decodifico Aero 10,5k con il ricevitore nativo…", "Decoding Aero 10.5k with the native receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var ar = await Task.Run(() => AeroPReceiver.DecodeCu8(inputFile, sampleRate, nativeDir, p => DecodeProgress = p));
                            AddLog($"Aero: {ar.Frames} trame, {ar.Messages.Count} messaggi.");
                            if (ar.Frames > 0) { others = Directory.GetFiles(nativeDir, "aero.txt").ToList(); usedLabel = a.Label + " (nativo)"; break; }
                            AddLog(Loc.T("Aero nativo: nessuna trama" + (SatDumpInstalled ? ", provo con SatDump." : "."), "Native Aero: no frame" + (SatDumpInstalled ? ", trying SatDump." : ".")));
                        }
                        catch (Exception ex) { AddLog(Loc.T("Aero nativo non riuscito: ", "Native Aero failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // Inmarsat Aero 8.4k C channel: call signalling and still-coded voice frames
                    if (a.Pipeline == "inmarsat_aero_84" && format == "cu8" && sampleRate >= 48_000)
                    {
                        AddLog(Loc.T("Decodifico Aero 8,4k con il ricevitore nativo (segnalazioni; la voce resta codificata)…", "Decoding Aero 8.4k with the native receiver (signalling; the voice stays coded)…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var cr = await Task.Run(() => AeroC.DecodeCu8(inputFile, sampleRate, nativeDir, p => DecodeProgress = p));
                            AddLog($"Aero 8,4k: {cr.Frames} trame, {cr.Units} unità di segnale.");
                            if (cr.Units > 0) { others = Directory.GetFiles(nativeDir, "aero.txt").ToList(); usedLabel = a.Label + " (nativo)"; break; }
                            AddLog(Loc.T("Aero 8,4k nativo: nessuna trama" + (SatDumpInstalled ? ", provo con SatDump." : "."), "Native Aero 8.4k: no frame" + (SatDumpInstalled ? ", trying SatDump." : ".")));
                        }
                        catch (Exception ex) { AddLog(Loc.T("Aero 8,4k nativo non riuscito: ", "Native Aero 8.4k failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // FengYun-4A/4B LRIT (DVB-S2 QPSK carrying TS with CADUs): native too
                    if ((a.Pipeline == "fengyun4_a_lrit" || a.Pipeline == "fengyun4_b_lrit" || a.Pipeline == "fengyun4_a_hrit") && format == "cu8" && sampleRate >= (a.Pipeline == "fengyun4_a_hrit" ? 2_000_000 : 400_000))
                    {
                        AddLog(Loc.T("Decodifico FY-4 LRIT con il ricevitore DVB-S2 nativo…", "Decoding FY-4 LRIT with the native DVB-S2 receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded");
                            var fy = await Task.Run(() => Fy4Lrit.DecodeCu8(inputFile, sampleRate, a.Pipeline == "fengyun4_a_lrit" ? 90_000 : a.Pipeline == "fengyun4_a_hrit" ? 1_000_000 : 120_000, nativeDir, p => DecodeProgress = p, m => AddLog(m)));
                            if (fy.Files.Images.Count > 0 || fy.Files.Files > 0) { images = fy.Files.Images.ToList(); others = fy.Files.Others.ToList(); usedLabel = a.Label + " (nativo)"; break; }
                            AddLog(Loc.T("FY-4 nativo: nessun file completo" + (SatDumpInstalled ? ", provo con SatDump." : "."), "Native FY-4: no complete file" + (SatDumpInstalled ? ", trying SatDump." : ".")));
                        }
                        catch (Exception ex) { AddLog(Loc.T("FY-4 nativo non riuscito: ", "Native FY-4 failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // DMSP real-time data (OLS pictures): our own BPSK receiver straight from the baseband, then the frame decoder
                    if (a.Pipeline == "dmsp_rtd" && format is "cu8" or "cs8" or "cs16" or "cf32" && sampleRate >= 2_400_000)
                    {
                        AddLog(Loc.T("Demodulo DMSP (RTD, BPSK 1,024 Msimboli/s) con il ricevitore nativo…", "Demodulating DMSP (RTD, BPSK 1.024 Msym/s) with the native receiver…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(nativeDir);
                            var frmPath = Path.Combine(nativeDir, "dmsp_rtd.frm");
                            var dr = await Task.Run(() => { using var fs = File.OpenRead(inputFile); return DmspRtdReceiver.DecodeFile(fs, sampleRate, frmPath, DmspRtdReceiver.HasWavHeader(inputFile), format, 0.5, 0, p => DecodeProgress = p); });
                            if (dr.Frames > 0 && File.Exists(frmPath))
                            {
                                AddLog(Loc.T($"{dr.Frames} frame DMSP recuperati: ricostruisco le immagini.", $"{dr.Frames} DMSP frames recovered: rebuilding the pictures."));
                                await ProcessCaduFileAsync(frmPath);
                                others = new List<string> { frmPath }; usedLabel = a.Label + " (nativo)"; break;
                            }
                            AddLog(Loc.T("Ricevitore DMSP: nessun frame agganciato.", "DMSP receiver: no frame locked."));
                        }
                        catch (Exception ex) { AddLog(Loc.T("Ricevitore DMSP non riuscito: ", "DMSP receiver failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // S-band science downlinks (Hinode, WSF-M, Coriolis): native receiver to a file of frames, then the instrument decoders; verified with a simulated transmitter only
                    if (SbandReceiver.ByPipeline(a.Pipeline) is { } sbm && format is "cu8" or "cs8" or "cs16" or "cf32" && sampleRate >= sbm.Baud * 2.05)
                    {
                        AddLog(Loc.T($"Demodulo {sbm.Name} con il ricevitore di frame nativo (verificato solo con un trasmettitore simulato)…", $"Demodulating {sbm.Name} with the native frame receiver (verified only with a simulated transmitter)…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(nativeDir);
                            var caduPath = Path.Combine(nativeDir, Safe(sbm.Id) + ".cadu");
                            var sr = await Task.Run(() => SbandReceiver.DecodeFile(inputFile, format, sampleRate, sbm, caduPath, 3, p => DecodeProgress = p, l => AddLog(l)));
                            if (sr.Frames > 0 && File.Exists(caduPath))
                            {
                                AddLog(Loc.T($"{sr.Frames} frame recuperati: li passo ai decodificatori di strumento.", $"{sr.Frames} frames recovered: passing them to the instrument decoders."));
                                await ProcessCaduFileAsync(caduPath);
                                others = new List<string> { caduPath }; usedLabel = a.Label + " (nativo)"; break;
                            }
                            AddLog(Loc.T("Ricevitore S-band: nessun frame agganciato" + (SatDumpInstalled ? ", provo con SatDump." : "."), "S-band receiver: no frame locked" + (SatDumpInstalled ? ", trying SatDump." : ".")));
                        }
                        catch (Exception ex) { AddLog(Loc.T("Ricevitore S-band non riuscito: ", "S-band receiver failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    // every other CCSDS link of SatDump's descriptions: our generic receiver
                    if (SatPipelines.GenericLink(a.Pipeline) is { } gl && SbandReceiver.ByPipeline(a.Pipeline) == null && format is "cu8" or "cs8" or "cs16" or "cf32" && sampleRate >= gl.MinSampleRate)
                    {
                        AddLog(Loc.T($"Demodulo {gl.Name} con il ricevitore di frame generico (provato su registrazioni vere solo con Terra e FengYun-3G)…", $"Demodulating {gl.Name} with the generic frame receiver (tried on real recordings only for Terra and FengYun-3G)…"));
                        try
                        {
                            var nativeDir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(nativeDir);
                            var framesPath = Path.Combine(nativeDir, Safe(gl.Id) + "." + gl.Extension);
                            var lr = await Task.Run(() => SbandReceiver.DecodeFile(inputFile, format, sampleRate, gl, framesPath, 3, p => DecodeProgress = p, l => AddLog(l)));
                            if (lr.Frames > 0 && File.Exists(framesPath))
                            {
                                AddLog(Loc.T($"{lr.Frames} frame recuperati: li passo ai decodificatori di strumento.", $"{lr.Frames} frames recovered: passing them to the instrument decoders."));
                                await ProcessCaduFileAsync(framesPath);
                                others = new List<string> { framesPath }; usedLabel = a.Label + " (nativo)"; break;
                            }
                            AddLog(Loc.T("Ricevitore generico: nessun frame agganciato" + (SatDumpInstalled ? ", provo con SatDump." : "."), "Generic receiver: no frame locked" + (SatDumpInstalled ? ", trying SatDump." : ".")));
                        }
                        catch (Exception ex) { AddLog(Loc.T("Ricevitore generico non riuscito: ", "Generic receiver failed: ") + ex.Message); }
                        if (!SatDumpInstalled) continue;
                    }
                    AddLog(Loc.T("Decodifico con SatDump: ", "Decoding with SatDump: ") + a.Label + "…");
                    var outDir = Path.Combine(folder, attempts.Count > 1 ? "decoded_" + Safe(a.Pipeline) : "decoded");
                    (images, others) = await RunSatDumpAsync(a, inputFile, outDir, sampleRate, format, level, folder);
                    if (images.Count + others.Count > 0)
                    {
                        usedLabel = a.Label;
                        // one winner: give it the plain name the rest of the app looks for
                        if (attempts.Count > 1)
                        {
                            var final = Path.Combine(folder, "decoded");
                            try
                            {
                                if (Directory.Exists(final)) Directory.Delete(final, true);
                                Directory.Move(outDir, final);
                                images = images.Select(i => final + i.Substring(outDir.Length)).ToList();
                                others = others.Select(i => final + i.Substring(outDir.Length)).ToList();
                            }
                            catch { }
                        }
                        break;
                    }
                    try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch { }
                }
                if (ownsInput && !keepRaw && images.Count + others.Count > 0) { try { File.Delete(inputFile); } catch { } }
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Errore di decodifica: ", "Decoding error: ") + ex.Message); }
            finally { EndDecoding(); DecodeProgress = ""; }

            if (images.Count + others.Count == 0)
            {
                AddLog(Loc.T("Nessun risultato: il segnale era troppo debole o assente" + (ownsInput ? " (registrazione eliminata)." : "."), "No result: the signal was too weak or missing" + (ownsInput ? " (recording deleted)." : ".")));
                try { if (ownsInput || !inputFile.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) Directory.Delete(folder, recursive: true); else if (Directory.Exists(Path.Combine(folder, "decoded"))) Directory.Delete(Path.Combine(folder, "decoded"), true); } catch { }
                if (pass != null) { pass.State = "failed"; PassesChanged?.Invoke(); }
                StatusChanged?.Invoke();
                return;
            }

            var rec = new SatRecording
            {
                Name = name, Folder = folder, TimeUtc = DateTime.UtcNow, Images = images, Files = others,
                Pipeline = attempts.FirstOrDefault(a => a.Label == usedLabel)?.Pipeline ?? attempts[0].Pipeline, SampleRate = sampleRate,
                HasRaw = File.Exists(Path.Combine(folder, "pass.cu8")),
            };
            AddLog(Loc.T($"Fatto ({usedLabel}): {images.Count} immagini, {others.Count} altri file.", $"Done ({usedLabel}): {images.Count} images, {others.Count} other files."));
            if (pass != null) { pass.State = "done"; PassesChanged?.Invoke(); }
            RecordingReady?.Invoke(rec);
            StatusChanged?.Invoke();
        }

        private static readonly HashSet<string> TextExt = new(StringComparer.OrdinalIgnoreCase) { ".txt", ".csv", ".json", ".log", ".nmea", ".html", ".xml", ".kml", ".geojson" };
        private static readonly HashSet<string> SkipNames = new(StringComparer.OrdinalIgnoreCase) { "dataset.json", "product.cbor", "satdump.log", "telemetry.json" };

        private async Task<(List<string> Images, List<string> Others)> RunSatDumpAsync(SatAttempt a, string input, string outDir, int sampleRate, string format, string level, string logFolder)
        {
            var args = new StringBuilder();
            args.Append(a.Pipeline).Append(' ').Append(level).Append(" \"").Append(input).Append("\" \"").Append(outDir).Append('"');
            if (level == "baseband") args.Append(" --samplerate ").Append(sampleRate).Append(" --baseband_format ").Append(format);
            if (!string.IsNullOrWhiteSpace(a.Extra)) args.Append(' ').Append(a.Extra.Trim());
            var psi = new ProcessStartInfo
            {
                FileName = SatDumpExe, Arguments = args.ToString(), WorkingDirectory = SatDumpDir,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            var logBuf = new StringBuilder();
            using var p = ExternalTool.Start(psi) ?? throw new InvalidOperationException("SatDump did not start");
            void OnLine(string? l)
            {
                if (l == null) return;
                lock (logBuf) logBuf.AppendLine(l);
                // SatDump's own progress / status lines ("Progress 12%", "Viterbi BER", "SYNC"...)
                if (l.Contains("rogress", StringComparison.Ordinal) || l.Contains("BER", StringComparison.Ordinal) || l.Contains("SYNC", StringComparison.Ordinal))
                {
                    var i = l.IndexOf(')'); DecodeProgress = (i >= 0 && i + 1 < l.Length ? l.Substring(i + 1) : l).Trim();
                    StatusChanged?.Invoke();
                }
            }
            p.OutputDataReceived += (_, e) => OnLine(e.Data);
            p.ErrorDataReceived += (_, e) => OnLine(e.Data);
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            if (!await Task.Run(() => p.WaitForExit(6 * 60 * 60 * 1000))) { try { p.Kill(true); } catch { } throw new TimeoutException("SatDump timeout"); }
            p.WaitForExit();                                   // flushes the async readers
            string text; lock (logBuf) text = logBuf.ToString();
            try { File.WriteAllText(Path.Combine(logFolder, "satdump_" + Safe(a.Pipeline) + ".log"), text); } catch { }
            // The last lines of SatDump's own report (frames/CRC, "no sync"...) say why a pass gave no picture.
            var tail = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).TakeLast(40);
            AppLog.Write("Satellite", $"SatDump {a.Pipeline} uscita {(p.HasExited ? p.ExitCode : -1)}; ultime righe:");
            foreach (var l in tail) AppLog.Write("Satellite", "  satdump: " + l);

            var images = new List<string>(); var others = new List<string>();
            if (Directory.Exists(outDir))
                foreach (var f in Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories).OrderBy(f => f))
                {
                    var ext = Path.GetExtension(f);
                    if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase)) images.Add(f);
                    else if (TextExt.Contains(ext) && !SkipNames.Contains(Path.GetFileName(f)) && new FileInfo(f).Length > 0) others.Add(f);
                }
            return (images, others);
        }

        /// <summary>Decodes a file recorded elsewhere (or a stage in the middle of a pipeline) with any SatDump pipeline.</summary>
        /// <summary>
        /// A .cadu/.frm/.bin/.raw file that is clearly a file of CCSDS frames (it starts with the sync marker 1ACFFC1D, or it is a Meteosat/CloudSat/Coriolis frame file recognised by its own marker),
        /// so the frame decoder is chosen even when the pipeline or format picked in the window says baseband.
        /// </summary>
        public static bool LooksLikeFrameFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                var ext = Path.GetExtension(path).ToLowerInvariant(); if (ext is not (".cadu" or ".frm" or ".bin" or ".raw" or ".dat")) return false;
                var b = new byte[4]; using (var f = File.OpenRead(path)) { if (f.Read(b, 0, 4) != 4) return false; }
                if (b[0] == 0x1A && b[1] == 0xCF && b[2] == 0xFC && b[3] == 0x1D) return true;
                return CloudSatCpr.Looks(path) || CoriolisWindsat.Looks(path);
            }
            catch { return false; }
        }

        public async Task ProcessFileAsync(SatPipelineInfo pipeline, string level, string inputFile, int sampleRate, string format, string extra)
        {
            if (IsRecording || IsDecoding) return;
            if ((format == "raw16" || Path.GetExtension(inputFile).Equals(".raw16", StringComparison.OrdinalIgnoreCase)) && File.Exists(inputFile)) { await ProcessNoaaRaw16FileAsync(inputFile); return; }
            if (ProductFiles.Looks(inputFile)) { await ProcessProductFileAsync(inputFile); return; }
            if (BroadcastFiles.Looks(inputFile)) { await ProcessCaduFileAsync(inputFile); return; }
            if (NoaaGac.Looks(inputFile)) { await ProcessNoaaGacFileAsync(inputFile); return; }
            if (NoaaDsb.Looks(inputFile)) { await ProcessNoaaDsbFileAsync(inputFile); return; }
            if (AwsSterna.Looks(inputFile)) { await ProcessAwsFileAsync(inputFile); return; }
            if (EosModis.Looks(inputFile) || EosInstruments.Looks(inputFile)) { await ProcessModisFileAsync(inputFile); return; }
            if (MetopSg.Looks(inputFile)) { await ProcessMetopSgFileAsync(inputFile); return; }
            if (GoesGrb.Looks(inputFile)) { await ProcessGoesGrbFileAsync(inputFile); return; }
            if (MeteorKmss.Looks(inputFile)) { await ProcessKmssFileAsync(inputFile); return; }
            if (ElektroMsuGs.Looks(inputFile)) { await ProcessMsuGsFileAsync(inputFile); return; }
            if ((format == "cadu" || LooksLikeFrameFile(inputFile)) && File.Exists(inputFile)) { await ProcessCaduFileAsync(inputFile); return; }
            if (pipeline.Id == "dmsp_rtd" && format is "cu8" or "cs8" or "cs16" or "cf32" && sampleRate >= 2_400_000 && File.Exists(inputFile)) { await ProcessDmspIqFileAsync(inputFile, sampleRate, format); return; }
            // S-band science downlinks with a receiver of our own (baseband to frames, then the instrument decoders): needs no SatDump
            if (SbandReceiver.ByPipeline(pipeline.Id) is { } sbm && format is "cu8" or "cs8" or "cs16" or "cf32" && File.Exists(inputFile)) { await ProcessSbandIqFileAsync(sbm, inputFile, sampleRate, format); return; }

            if (pipeline.Id == "cubesat" && File.Exists(inputFile) && SatHamAudioFile.IsMonoAudio(inputFile)) { await ProcessHamAudioFileAsync(inputFile); return; }
            if (SatPipelines.GenericLink(pipeline.Id) is { } gl && format is "cu8" or "cs8" or "cs16" or "cf32" && File.Exists(inputFile)) { await ProcessLinkIqFileAsync(gl, inputFile, sampleRate, format); return; }
            if (!SatDumpInstalled) { LastError = Loc.T("Questo modo non è ancora decodificabile da SDRCrew: l'IQ registrato resta nella cartella.", "SDRCrew cannot decode this mode yet: the recorded IQ stays in the folder."); AddLog(LastError); StatusChanged?.Invoke(); return; }
            if (!File.Exists(inputFile)) { LastError = Loc.T("File non trovato.", "File not found."); AddLog(LastError); StatusChanged?.Invoke(); return; }
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_{Safe(pipeline.Name)}_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            Directory.CreateDirectory(folder);
            LastError = null; CurrentName = Path.GetFileName(inputFile);
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = pipeline.Name + " · " + Path.GetFileName(inputFile), Pipeline = pipeline.Id, SampleRate = sampleRate, Format = format, TimeUtc = DateTime.UtcNow });
            await DecodeAsync(inputFile, folder, pipeline.Name + " · " + Path.GetFileName(inputFile),
                new[] { new SatAttempt(pipeline.Name, pipeline.Id, extra ?? "") }, sampleRate, format, null, keepRaw: true, ownsInput: false, level: level);
        }

        /// <summary>A baseband recording of the DMSP real-time downlink: demodulated and deframed with <see cref="DmspRtdReceiver"/>, then the frames go to the OLS decoder.</summary>
        private async Task ProcessDmspIqFileAsync(string inputFile, int sampleRate, string format)
        {
            LastError = null; CurrentName = Path.GetFileName(inputFile);
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_DMSP_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}"); Directory.CreateDirectory(folder);
            var frm = Path.Combine(folder, "dmsp_rtd.frm"); DmspRtdReceiver.Result? res = null;
            Interlocked.Increment(ref _decoding); DecodeProgress = ""; StatusChanged?.Invoke();
            try
            {
                AddLog(Loc.T("Demodulo DMSP (RTD, BPSK 1,024 Msimboli/s) con il ricevitore nativo…", "Demodulating DMSP (RTD, BPSK 1.024 Msym/s) with the native receiver…"));
                res = await Task.Run(() => { using var fs = File.OpenRead(inputFile); return DmspRtdReceiver.DecodeFile(fs, sampleRate, frm, DmspRtdReceiver.HasWavHeader(inputFile), format, 0.5, 0, p => DecodeProgress = p); });
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Ricevitore DMSP non riuscito: ", "DMSP receiver failed: ") + ex.Message); }
            finally { EndDecoding(); DecodeProgress = ""; StatusChanged?.Invoke(); }
            if (res == null) return;
            if (res.Frames == 0) { AddLog(Loc.T("Nessun frame agganciato: controlla frequenza (2252,5 MHz), frequenza di campionamento (almeno 2,4 MS/s) e il passaggio.", "No frame locked: check the frequency (2252.5 MHz), the sample rate (at least 2.4 MS/s) and the pass.")); return; }
            AddLog(Loc.T($"{res.Frames} frame recuperati ({frm}).", $"{res.Frames} frames recovered ({frm})."));
            await ProcessCaduFileAsync(frm);
        }

        /// <summary>A baseband recording of an S-band science downlink: demodulated and deframed with <see cref="SbandReceiver"/>, then the file of frames goes to the instrument decoders.</summary>
        private async Task ProcessSbandIqFileAsync(SbandMission m, string inputFile, int sampleRate, string format)
        {
            LastError = null; CurrentName = Path.GetFileName(inputFile);
            if (sampleRate < m.Baud * 2.05)
            {
                LastError = Loc.T($"Frequenza di campionamento troppo bassa per {m.Name}: servono almeno {m.Baud * 2.05 / 1e6:0.0} MS/s.", $"Sample rate too low for {m.Name}: at least {m.Baud * 2.05 / 1e6:0.0} MS/s needed.");
                AddLog(LastError); StatusChanged?.Invoke(); return;
            }
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_{Safe(m.Name)}_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}"); Directory.CreateDirectory(folder);
            var cadu = Path.Combine(folder, Safe(m.Id) + ".cadu"); SbandReceiver.Result? res = null;
            Interlocked.Increment(ref _decoding); DecodeProgress = ""; StatusChanged?.Invoke();
            try
            {
                AddLog(Loc.T($"Demodulo {m.Name} con il ricevitore nativo (verificato solo con un trasmettitore simulato)…", $"Demodulating {m.Name} with the native receiver (verified only with a simulated transmitter)…"));
                res = await Task.Run(() => SbandReceiver.DecodeFile(inputFile, format, sampleRate, m, cadu, 3, p => DecodeProgress = p, l => AddLog(l)));
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Ricevitore S-band non riuscito: ", "S-band receiver failed: ") + ex.Message); }
            finally { EndDecoding(); DecodeProgress = ""; StatusChanged?.Invoke(); }
            if (res == null) return;
            if (res.Frames == 0) { AddLog(Loc.T("Nessun frame agganciato: controlla frequenza, frequenza di campionamento e che il passaggio sia quello giusto.", "No frame locked: check the frequency, the sample rate and that the pass is the right one.")); return; }
            AddLog(Loc.T($"{res.Frames} frame recuperati ({cadu}).", $"{res.Frames} frames recovered ({cadu})."));
            await ProcessCaduFileAsync(cadu);
        }

        private async Task ProcessLinkIqFileAsync(CcsdsLink link, string inputFile, int sampleRate, string format)
        {
            LastError = null; CurrentName = Path.GetFileName(inputFile);
            if (sampleRate < link.MinSampleRate)
            {
                LastError = Loc.T($"Frequenza di campionamento troppo bassa per {link.Name}: servono almeno {link.MinSampleRate / 1e6:0.00} MS/s.", $"Sample rate too low for {link.Name}: at least {link.MinSampleRate / 1e6:0.00} MS/s needed.");
                AddLog(LastError); StatusChanged?.Invoke(); return;
            }
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_{Safe(link.Name)}_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}"); Directory.CreateDirectory(folder);
            var frames = Path.Combine(folder, Safe(link.Id) + "." + link.Extension); SbandReceiver.Result? res = null;
            Interlocked.Increment(ref _decoding); DecodeProgress = ""; StatusChanged?.Invoke();
            try
            {
                AddLog(Loc.T($"Demodulo {link.Name} con il ricevitore di frame generico (provato su un segnale vero solo con Terra)…", $"Demodulating {link.Name} with the generic frame receiver (tried on a real signal only with Terra)…"));
                res = await Task.Run(() => SbandReceiver.DecodeFile(inputFile, format, sampleRate, link, frames, 3, p => DecodeProgress = p, l => AddLog(l)));
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Ricevitore generico non riuscito: ", "Generic receiver failed: ") + ex.Message); }
            finally { EndDecoding(); DecodeProgress = ""; StatusChanged?.Invoke(); }
            if (res == null) return;
            if (res.Frames == 0) { AddLog(Loc.T("Nessun frame agganciato: controlla frequenza, frequenza di campionamento e che il passaggio sia quello giusto.", "No frame locked: check the frequency, the sample rate and that the pass is the right one.")); return; }
            if (link.Coding is "s2" or "spino" or "stx") { AddLog(Loc.T($"Fatto: {frames}", $"Done: {frames}")); return; }
            if (link.Id == "gk2a_uhrit")
            {
                await Task.Run(() => GoesHritNative.Assemble(GoesHritNative.CaduFile(frames), Path.Combine(folder, "decoded", "hrit"), m => AddLog(m)));
                return;
            }
            if (link.Id == "goes_grb") { AddLog(Loc.T($"Fatto: {frames}", $"Done: {frames}")); await Task.Run(() => GrbPictures(frames, Path.Combine(folder, "decoded"))); return; }
            if (link.Coding == "gac") { await ProcessNoaaGacFileAsync(frames); return; }
            if (link.Coding == "dsb") { await ProcessNoaaDsbFileAsync(frames); return; }
            if (link.Coding is "dump" or "ax25" or "dvbs" or "mdl" or "insat" or "ham")
            {   // nothing to build from these: the file is the result
                AddLog(Loc.T($"Fatto: {frames}", $"Done: {frames}"));
                return;
            }
            AddLog(Loc.T($"{res.Frames} frame recuperati ({frames}).", $"{res.Frames} frames recovered ({frames})."));
            await ProcessCaduFileAsync(frames);
        }

        /// <summary>A mono WAV of a receiver's audio (an amateur satellite downlink): every known frame format is tried and the frames whose CRC / Reed-Solomon passed are written to frames.txt.</summary>
        public async Task ProcessHamAudioFileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_Cubesat_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = "Cubesat · " + Path.GetFileName(inputFile), Pipeline = "cubesat", SampleRate = 0, Format = "wav", TimeUtc = DateTime.UtcNow });
            try
            {
                AddLog(Loc.T("Audio di un satellite radioamatoriale: provo tutte le trame note…", "Amateur satellite audio: trying every known frame format…"));
                var lines = await Task.Run(() => SatHamAudioFile.Decode(inputFile));
                if (lines.Count == 0) AddLog(Loc.T("Nessun pacchetto con controllo valido (CRC / Reed-Solomon) in questo file.", "No packet with a valid check (CRC / Reed-Solomon) in this file."));
                else { File.WriteAllLines(Path.Combine(dir, "frames.txt"), lines); foreach (var l in lines.Take(30)) AddLog(l); AddLog(Loc.T($"{lines.Count} pacchetti decodificati (frames.txt).", $"{lines.Count} packets decoded (frames.txt).")); }
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi non riuscita: ", "Analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        /// <summary>A NOAA GAC dump (.frm, recorded data sent in S band): AVHRR pictures, HIRS, AMSU-A, MHS and the SEM particle counts; needs no SatDump.</summary>
        public async Task ProcessNoaaGacFileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_GAC_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = "NOAA GAC · " + Path.GetFileName(inputFile), Pipeline = "noaa_gac", SampleRate = 0, Format = "cadu", TimeUtc = DateTime.UtcNow });
            try
            {
                AddLog(Loc.T("File GAC NOAA: ricostruisco AVHRR, HIRS, AMSU-A, MHS e conteggi di particelle SEM…", "NOAA GAC file: rebuilding AVHRR, HIRS, AMSU-A, MHS and the SEM particle counts…"));
                var images = await Task.Run(() => NoaaGac.Decode(inputFile, dir, m => AddLog(m)));
                AddLog(Loc.T($"NOAA GAC: {images.Count} immagini ricostruite.", $"NOAA GAC: {images.Count} pictures rebuilt."));
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi GAC non riuscita: ", "GAC analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        /// <summary>The TIP frames of the NOAA 137 MHz beacon (.tip): HIRS pictures and the SEM particle counts; needs no SatDump.</summary>
        public async Task ProcessNoaaDsbFileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_DSB_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = "NOAA DSB · " + Path.GetFileName(inputFile), Pipeline = "noaa_dsb", SampleRate = 0, Format = "cadu", TimeUtc = DateTime.UtcNow });
            try
            {
                AddLog(Loc.T("Trame DSB NOAA: ricostruisco HIRS e i conteggi di particelle SEM…", "NOAA DSB frames: rebuilding HIRS and the SEM particle counts…"));
                var files = await Task.Run(() => NoaaDsb.Decode(inputFile, dir, x => AddLog(x)));
                AddLog(Loc.T($"NOAA DSB: {files.Count} file prodotti.", $"NOAA DSB: {files.Count} files produced."));
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi DSB non riuscita: ", "DSB analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        /// <summary>A ready-made product file (Himawari HSD, MSG or MetOp native, GOES-R / MTG / GK-2A NetCDF, FengYun / GPM HDF): the pictures of its channels, raw and calibrated.</summary>
        public async Task ProcessProductFileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var what = ProductFiles.Describe(inputFile);
            var folder = Path.Combine(OutputRoot, $"File_Prodotto_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = what + " · " + Path.GetFileName(inputFile), Pipeline = "prodotto", SampleRate = 0, Format = "cadu", TimeUtc = DateTime.UtcNow });
            try
            {
                AddLog(Loc.T($"File di prodotto {what}: ricostruisco le immagini dei canali…", $"{what} product file: rebuilding the channel pictures…"));
                var files = await Task.Run(() => ProductFiles.Process(inputFile, dir, x => AddLog(x)));
                AddLog(Loc.T($"{what}: {files.Count} immagini scritte (grezze e calibrate).", $"{what}: {files.Count} pictures written (raw and calibrated)."));
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi non riuscita: ", "Analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        /// <summary>Frames (CADU) of the Arctic Weather Satellite: the pictures of its microwave radiometer; needs no SatDump.</summary>
        public async Task ProcessAwsFileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_AWS_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = "Arctic Weather Satellite · " + Path.GetFileName(inputFile), Pipeline = "aws_pfm", SampleRate = 0, Format = "cadu", TimeUtc = DateTime.UtcNow });
            try
            {
                AddLog(Loc.T("Trame dell'Arctic Weather Satellite: ricostruisco il radiometro a microonde…", "Arctic Weather Satellite frames: rebuilding the microwave radiometer…"));
                var files = await Task.Run(() => AwsSterna.Decode(inputFile, dir, x => AddLog(x)));
                AddLog(Loc.T($"Arctic Weather Satellite: {files.Count} immagini ricostruite.", $"Arctic Weather Satellite: {files.Count} pictures rebuilt."));
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi non riuscita: ", "Analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        /// <summary>An Elektro-L or Arktika-M RDAS file of frames: the MSU-GS pictures (three visible channels, seven infrared).</summary>
        public async Task ProcessMsuGsFileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_MSUGS_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = "MSU-GS · " + Path.GetFileName(inputFile), Pipeline = "elektro_rdas", SampleRate = 0, Format = "cadu", TimeUtc = DateTime.UtcNow });
            try
            {
                AddLog(Loc.T("Trame RDAS di Elektro-L / Arktika-M: ricostruisco le immagini MSU-GS (può richiedere qualche minuto)…", "Elektro-L / Arktika-M RDAS frames: rebuilding the MSU-GS pictures (this may take a few minutes)…"));
                var files = await Task.Run(() => ElektroMsuGs.Decode(inputFile, dir, x => AddLog(x)));
                AddLog(Loc.T($"MSU-GS: {files.Count} immagini ricostruite.", $"MSU-GS: {files.Count} pictures rebuilt."));
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi non riuscita: ", "Analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        /// <summary>A Meteor-M KMSS (MSU-100) direct broadcast file of frames: six pictures (two camera heads, three channels).</summary>
        public async Task ProcessKmssFileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_KMSS_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = "KMSS · " + Path.GetFileName(inputFile), Pipeline = "meteor_kmss", SampleRate = 0, Format = "cadu", TimeUtc = DateTime.UtcNow });
            try
            {
                AddLog(Loc.T("Trame KMSS di Meteor-M: ricostruisco le immagini (può richiedere qualche minuto)…", "Meteor-M KMSS frames: rebuilding the pictures (this may take a few minutes)…"));
                var files = await Task.Run(() => MeteorKmss.Decode(inputFile, dir, x => AddLog(x)));
                AddLog(Loc.T($"KMSS: {files.Count} immagini ricostruite.", $"KMSS: {files.Count} pictures rebuilt."));
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi non riuscita: ", "Analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        /// <summary>MetOp-SG direct broadcast CADUs: the MWS, METimage and 3MI pictures.</summary>
        public async Task ProcessMetopSgFileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_MetOpSG_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = "MetOp-SG · " + Path.GetFileName(inputFile), Pipeline = "metopsg_ddb", SampleRate = 0, Format = "cadu", TimeUtc = DateTime.UtcNow });
            try
            {
                AddLog(Loc.T("Trame di MetOp-SG: ricostruisco MWS, METimage, 3MI, Sentinel-5 e messaggi (può richiedere diversi minuti)…", "MetOp-SG frames: rebuilding MWS, METimage, 3MI, Sentinel-5 and messages (this may take several minutes)…"));
                var files = await Task.Run(() => MetopSg.Decode(inputFile, dir, x => AddLog(x)));
                AddLog(Loc.T($"MetOp-SG: {files.Count} immagini ricostruite.", $"MetOp-SG: {files.Count} pictures rebuilt."));
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi non riuscita: ", "Analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        private void GrbPictures(string file, string dir)
        {
            AddLog(Loc.T("Trame GOES-R GRB: ricostruisco ABI, SUVI e GLM (può richiedere diversi minuti)…", "GOES-R GRB frames: rebuilding ABI, SUVI and GLM (this may take several minutes)…"));
            var r = GoesGrb.Decode(file, dir, x => AddLog(x));
            AddLog(Loc.T($"GOES-R GRB: {r.Payloads} pacchetti di dati, {r.Files.Count} file ({r.BadCrc} con controllo errato scartati).", $"GOES-R GRB: {r.Payloads} data payloads, {r.Files.Count} files ({r.BadCrc} with a bad check discarded)."));
        }

        /// <summary>A file of GOES-R GRB frames: ABI and SUVI pictures, GLM lightning lists and the XML descriptions.</summary>
        public async Task ProcessGoesGrbFileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_GOESR_GRB_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = "GOES-R GRB · " + Path.GetFileName(inputFile), Pipeline = "goes_grb", SampleRate = 0, Format = "cadu", TimeUtc = DateTime.UtcNow });
            try { await Task.Run(() => GrbPictures(inputFile, dir)); }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi non riuscita: ", "Analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        /// <summary>Terra or Aqua direct broadcast CADUs: the MODIS pictures, one per band.</summary>
        public async Task ProcessModisFileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_MODIS_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = "MODIS · " + Path.GetFileName(inputFile), Pipeline = "terra_aqua_db", SampleRate = 0, Format = "cadu", TimeUtc = DateTime.UtcNow });
            try
            {
                AddLog(Loc.T("Trame di Terra o Aqua: ricostruisco le immagini MODIS (può richiedere qualche minuto)…", "Terra or Aqua frames: rebuilding the MODIS pictures (this may take a few minutes)…"));
                var modisNorad = EosModis.NoradOf(inputFile);
                if (EosModis.Looks(inputFile))
                {
                    var files = await Task.Run(() => EosModis.Decode(inputFile, dir, x => AddLog(x), () => SatCatalog.Targets.FirstOrDefault(x => x.Norad == modisNorad) is { } mt && TryGetTleLines(mt, out var m1, out var m2) ? (m1, m2) : null));
                    AddLog(Loc.T($"MODIS: {files.Count} immagini ricostruite.", $"MODIS: {files.Count} pictures rebuilt."));
                }
                if (EosInstruments.Looks(inputFile))
                {
                    AddLog(Loc.T("Aqua o Aura: ricostruisco AIRS, AMSU-A, CERES e OMI…", "Aqua or Aura: rebuilding AIRS, AMSU-A, CERES and OMI…"));
                    var other = await Task.Run(() => EosInstruments.Decode(inputFile, dir, x => AddLog(x)));
                    AddLog(Loc.T($"Altri strumenti: {other.Count} immagini ricostruite.", $"Other instruments: {other.Count} pictures rebuilt."));
                }
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi non riuscita: ", "Analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        /// <summary>
        /// A NOAA HRPT file of 10-bit words in 16-bit values (raw16): AVHRR pictures and the HIRS, AMSU-A, MHS and SEM instruments; needs no SatDump.
        /// The satellite comes from the frames; the year, which they do not hold, from a date in the file name or else from the file's own date.
        /// </summary>
        public async Task ProcessNoaaRaw16FileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_HRPT_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = "NOAA HRPT · " + Path.GetFileName(inputFile), Pipeline = "noaa_hrpt", SampleRate = 0, Format = "raw16", TimeUtc = DateTime.UtcNow });
            try
            {
                AddLog(Loc.T("File HRPT NOAA: ricostruisco AVHRR, HIRS, AMSU-A, MHS e conteggi di particelle SEM…", "NOAA HRPT file: rebuilding AVHRR, HIRS, AMSU-A, MHS and the SEM particle counts…"));
                var result = await Task.Run(() => NoaaHrpt.DecodeRaw16File(inputFile, dir, m => AddLog(m), nn => SatCatalog.Targets.FirstOrDefault(x => x.Norad == nn) is { } nt && TryGetTleLines(nt, out var n1, out var n2) ? (n1, n2) : null));
                if (result.Images.Count == 0) AddLog(Loc.T("Nessuna riga HRPT NOAA in questo file.", "No NOAA HRPT line in this file."));
                else AddLog(Loc.T($"NOAA HRPT: {result.Images.Count} immagini ricostruite.", $"NOAA HRPT: {result.Images.Count} pictures rebuilt."));
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi HRPT non riuscita: ", "HRPT analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        /// <summary>
        /// Native analysis of a file of CCSDS frames (CADU, 4-byte marker, as saved by S- and X-band receivers): frame layout detected automatically, space packets written per virtual channel / APID,
        /// and PROBA-V VEGETATION images rebuilt when present. Verified on real frame files; needs no SatDump.
        /// </summary>
        public async Task ProcessCaduFileAsync(string inputFile)
        {
            Directory.CreateDirectory(OutputRoot);
            var folder = Path.Combine(OutputRoot, $"File_CADU_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}");
            var dir = Path.Combine(folder, "decoded"); Directory.CreateDirectory(dir); LastError = null; CurrentName = Path.GetFileName(inputFile); Interlocked.Increment(ref _decoding); StatusChanged?.Invoke();
            _toCompose.Enqueue(folder); WriteMeta(folder, new RecordingMeta { Name = "CADU · " + Path.GetFileName(inputFile), Pipeline = "cadu", SampleRate = 0, Format = "cadu", TimeUtc = DateTime.UtcNow });
            try
            {
                if (Path.GetExtension(inputFile).Equals(".pmss", StringComparison.OrdinalIgnoreCase))
                {
                    AddLog(Loc.T("Kanopus-V: ricostruisco le immagini…", "Kanopus-V: rebuilding the pictures…"));
                    await Task.Run(() => Kanopus.Images(inputFile, Path.Combine(dir, "kanopus"), m => AddLog(m)));
                    return;
                }
                if (Path.GetExtension(inputFile).Equals(".mtvza", StringComparison.OrdinalIgnoreCase))
                {
                    AddLog(Loc.T("Meteor-M: ricostruisco le immagini MTVZA…", "Meteor-M: rebuilding the MTVZA pictures…"));
                    await Task.Run(() => MeteorXBand.MtvzaImages(inputFile, Path.Combine(dir, "mtvza"), m => AddLog(m)));
                    return;
                }
                if (Path.GetExtension(inputFile).Equals(".kmss", StringComparison.OrdinalIgnoreCase))
                {
                    AddLog(Loc.T("Meteor-M: ricostruisco le immagini KMSS…", "Meteor-M: rebuilding the KMSS pictures…"));
                    await Task.Run(() => MeteorXBand.KmssImages(inputFile, Path.Combine(dir, "kmss"), m => AddLog(m)));
                    return;
                }
                if (Path.GetExtension(inputFile).Equals(".ocm", StringComparison.OrdinalIgnoreCase))
                {
                    AddLog(Loc.T("Oceansat-2: ricostruisco le immagini OCM…", "Oceansat-2: rebuilding the OCM pictures…"));
                    await Task.Run(() => RawLinks.OcmImages(inputFile, Path.Combine(dir, "ocm"), m => AddLog(m)));
                    return;
                }
                if (Path.GetExtension(inputFile).Equals(".sd", StringComparison.OrdinalIgnoreCase))
                {
                    AddLog(Loc.T("GOES SD: ricostruisco le immagini…", "GOES SD: rebuilding the pictures…"));
                    await Task.Run(() => RawLinks.SdImages(inputFile, Path.Combine(dir, "sd"), m => AddLog(m)));
                    return;
                }
                if (Path.GetExtension(inputFile).Equals(".gvar", StringComparison.OrdinalIgnoreCase))
                {
                    AddLog(Loc.T("GOES GVAR: ricostruisco le immagini visibile e infrarosse…", "GOES GVAR: rebuilding the visible and infrared pictures…"));
                    await Task.Run(() => Gvar.Images(inputFile, Path.Combine(dir, "gvar"), m => AddLog(m)));
                    return;
                }
                if (Path.GetExtension(inputFile).Equals(".svissr", StringComparison.OrdinalIgnoreCase))
                {
                    AddLog(Loc.T("FengYun-2 S-VISSR: ricostruisco le immagini visibile e infrarosse…", "FengYun-2 S-VISSR: rebuilding the visible and infrared pictures…"));
                    await Task.Run(() => Svissr.Images(inputFile, Path.Combine(dir, "svissr"), m => AddLog(m)));
                    return;
                }
                if (await Task.Run(() => GoesHritNative.LooksLikeWaveletCadu(inputFile)))
                {
                    AddLog(Loc.T("Riconosciuto Elektro-L / Meteosat HRIT: decomprimo le immagini e le ricompongo…", "Elektro-L / Meteosat HRIT recognised: unpacking and joining the pictures…"));
                    var hr = await Task.Run(() => GoesHritNative.Assemble(GoesHritNative.CaduFile(inputFile), Path.Combine(dir, "hrit"), m => AddLog(m)));
                    if (hr.Images.Count > 0) return;
                }
                var dcsCount = await Task.Run(() => GoesDcs.ProcessCadu(inputFile, Path.Combine(dir, "goes_lrit"), m => AddLog(m)));
                if (dcsCount >= 0) { AddLog(Loc.T("Riconosciuto GOES LRIT: messaggi DCS e file salvati.", "GOES LRIT recognised: DCS messages and files saved.")); return; }
                if (MsgSeviri.Looks(inputFile))
                {
                    AddLog(Loc.T("Riconosciuto Meteosat (MSG, dati grezzi SEVIRI): ricostruisco le immagini dei 12 canali…", "Meteosat (MSG raw SEVIRI) recognised: rebuilding the pictures of the 12 channels…"));
                    var any = false;
                    for (var first = 0; first < 100000; first += 1500)
                    {
                        var part = await Task.Run(() => MsgSeviri.Decode(inputFile, Path.Combine(dir, $"msg_{first / 1500 + 1}"), first, 1500, true, m => AddLog(m)));
                        if (part.Rotations < 300) break; any = true;
                    }
                    if (any) return;
                }
                if (DmspOls.Looks(inputFile))
                {
                    AddLog(Loc.T("Riconosciuto DMSP (dati RTD): ricostruisco le immagini OLS visibile e infrarosso…", "DMSP recognised (RTD data): rebuilding the OLS visible and infrared pictures…"));
                    var dm = await Task.Run(() => DmspOls.Decode(inputFile, Path.Combine(dir, "dmsp"), 18, 1, m => AddLog(m)));
                    if (dm.Images.Count > 0) return;
                }
                if (CloudSatCpr.Looks(inputFile))
                {
                    AddLog(Loc.T("Riconosciuto CloudSat: ricostruisco i profili del radar nuvole…", "CloudSat recognised: rebuilding the cloud radar profiles…"));
                    var cs = await Task.Run(() => CloudSatCpr.Decode(inputFile, Path.Combine(dir, "cloudsat"), m => AddLog(m)));
                    if (cs.Images.Count > 0) return;
                }
                if (CoriolisWindsat.Looks(inputFile))
                {
                    AddLog(Loc.T("Riconosciuto Coriolis (WindSat): ricostruisco le scansioni del radiometro…", "Coriolis (WindSat) recognised: rebuilding the radiometer scans…"));
                    var co = await Task.Run(() => CoriolisWindsat.Decode(inputFile, Path.Combine(dir, "windsat"), m => AddLog(m)));
                    if (co.Images.Count > 0) return;
                }
                if (BroadcastFiles.Looks(inputFile)) { await Task.Run(() => BroadcastFiles.Process(inputFile, Path.Combine(dir, "trasmissioni"), m => AddLog(m))); return; }
                if (SmallMissions.CaduBytes(inputFile) != 0 && (await Task.Run(() => SmallMissions.Decode(inputFile, Path.Combine(dir, "missioni_minori"), m => AddLog(m)))).Count > 0) return;
                AddLog(Loc.T("Analizzo i frame CCSDS con il decodificatore nativo…", "Analysing the CCSDS frames with the native decoder…"));
                if (await Task.Run(() => LrptNative.LooksLikeLrptCadu(inputFile)))
                {
                    AddLog(Loc.T("Riconosciuto Meteor-M LRPT: ricostruisco le immagini MSU-MR…", "Meteor-M LRPT recognised: rebuilding the MSU-MR pictures…"));
                    var lrpt = await Task.Run(() => LrptNative.DecodeCaduFile(inputFile, Path.Combine(dir, "lrpt"), m => AddLog(m), nn => SatCatalog.Targets.FirstOrDefault(x => x.Norad == nn) is { } lt && TryGetTleLines(lt, out var l1, out var l2) ? (l1, l2) : null));
                    AddLog(Loc.T($"Meteor-M: {lrpt.Count} immagini ricostruite.", $"Meteor-M: {lrpt.Count} pictures rebuilt."));
                    return;
                }
                if (await Task.Run(() => MeteorHrpt.ReadCadu(inputFile).Take(4000).ToList()) is var head && MeteorMtvza.Scans(head).Count >= 4)
                {
                    AddLog(Loc.T("Riconosciuto Meteor-M HRPT: ricostruisco le immagini MSU-MR e i canali a microonde MTVZA…", "Meteor-M HRPT recognised: rebuilding the MSU-MR pictures and the MTVZA microwave channels…"));
                    var meteor = await Task.Run(() => MeteorHrpt.DecodeCaduFile(inputFile, Path.Combine(dir, "meteor"), m => AddLog(m), nn => SatCatalog.Targets.FirstOrDefault(x => x.Norad == nn) is { } mt && TryGetTleLines(mt, out var m1, out var m2) ? (m1, m2) : null));
                    AddLog(Loc.T($"Meteor-M:{meteor.Count} immagini ricostruite.", $"Meteor-M: {meteor.Count} pictures rebuilt."));
                    return;
                }
                if (await Task.Run(() => JpssAtms.Looks(MetopMhs.ReadCadu(inputFile).Take(4000))))
                {
                    AddLog(Loc.T("Riconosciuto Suomi NPP / JPSS: ricostruisco il sondatore a microonde ATMS…", "Suomi NPP / JPSS recognised: rebuilding the ATMS microwave sounder…"));
                    await Task.Run(() =>
                    {
                        var timed = JpssAtms.DecodeTimed(MetopMhs.ReadCadu(inputFile)); var atmsDir = Path.Combine(dir, "atms");
                        JpssAtms.Save(timed.Select(s => s.Counts).ToList(), atmsDir, m => AddLog(m));
                        JpssAtmsCalibration.SaveFromFrames(MetopMhs.ReadCadu(inputFile), atmsDir, m => AddLog(m));
                        var first = MetopMhs.ReadCadu(inputFile).Take(1).FirstOrDefault(); var jn = first == null ? 0 : JpssAtms.SpacecraftId(first) switch { 157 => 37849, 159 => 43013, 177 => 54234, _ => 0 };
                        if (jn > 0 && SatCatalog.Targets.FirstOrDefault(x => x.Norad == jn) is { } jt && TryGetTleLines(jt, out var j1, out var j2)) JpssAtms.Maps(timed, j1, j2, atmsDir, m => AddLog(m));
                    });
                }
                if (await Task.Run(() => JpssViirs.Looks(inputFile)))
                {
                    AddLog(Loc.T("Riconosciuto Suomi NPP / JPSS: ricostruisco le immagini VIIRS (può richiedere qualche minuto)…", "Suomi NPP / JPSS recognised: rebuilding the VIIRS pictures (this may take a few minutes)…"));
                    await Task.Run(() => JpssViirs.Decode(inputFile, Path.Combine(dir, "viirs"), m => AddLog(m), nn => SatCatalog.Targets.FirstOrDefault(x => x.Norad == nn) is { } vt && TryGetTleLines(vt, out var v1, out var v2) ? (v1, v2) : null));
                }
                if (await Task.Run(() => Fy3Mersi2.Looks(inputFile)))
                {
                    AddLog(Loc.T("Riconosciuto FengYun-3D: ricostruisco le immagini MERSI-2 (può richiedere qualche minuto)…", "FengYun-3D recognised: rebuilding the MERSI-2 pictures (this may take a few minutes)…"));
                    await Task.Run(() => Fy3Mersi2.Decode(inputFile, Path.Combine(dir, "mersi2"), m => AddLog(m), () => SatCatalog.Targets.FirstOrDefault(x => x.Norad == 43010) is { } ft && TryGetTleLines(ft, out var f1, out var f2) ? (f1, f2) : null));
                }
                if (await Task.Run(() => Fy3dInstruments.Looks(inputFile)))
                {
                    AddLog(Loc.T("Riconosciuto FengYun-3D: ricostruisco MWRI, MWTS-2 e WAI (può richiedere qualche minuto)…", "FengYun-3D recognised: rebuilding MWRI, MWTS-2 and WAI (this may take a few minutes)…"));
                    await Task.Run(() => Fy3dInstruments.Decode(inputFile, Path.Combine(dir, "fy3d"), m => AddLog(m)));
                }
                if (await Task.Run(() => Fy3eInstruments.Looks(inputFile)))
                {
                    AddLog(Loc.T("Riconosciuto FengYun-3E: ricostruisco XEUVI e WindRAD (può richiedere qualche minuto)…", "FengYun-3E recognised: rebuilding XEUVI and WindRAD (this may take a few minutes)…"));
                    await Task.Run(() => Fy3eInstruments.Decode(inputFile, Path.Combine(dir, "fy3e"), m => AddLog(m)));
                }
                if (await Task.Run(() => TubinXband.LooksFile(inputFile)))
                {
                    AddLog(Loc.T("Riconosciuto TUBIN (banda X): ricostruisco le immagini (non verificato su registrazioni vere)…", "TUBIN X-band recognised: rebuilding the pictures (not verified on real recordings)…"));
                    var tf = await Task.Run(() => TubinXband.Decode(inputFile, Path.Combine(dir, "tubin"), m => AddLog(m)));
                    if (tf.Count > 0) { AddLog(Loc.T("TUBIN: immagini ricostruite.", "TUBIN: pictures rebuilt.")); return; }
                }
                if (await Task.Run(() => Fy3Sounders.Looks(MetopMhs.ReadCadu(inputFile).Take(4000))))
                {
                    AddLog(Loc.T("Riconosciuto FengYun-3: ricostruisco il sondatore di umidità MWHS-2 e il radiometro ERM…", "FengYun-3 recognised: rebuilding the MWHS-2 humidity sounder and the ERM radiometer…"));
                    await Task.Run(() => Fy3Sounders.Save(Fy3Sounders.Decode(MetopMhs.ReadCadu(inputFile)), Path.Combine(dir, "fy3"), m => AddLog(m)));
                }
                var rep = await Task.Run(() => CcsdsDump.Analyze(inputFile, dir, m => AddLog(m)));
                if (rep == null) { AddLog(Loc.T("File di frame non riconosciuto.", "Frame file not recognised.")); return; }
                AddLog($"{rep.Layout}, {rep.FrameSize} " + Loc.T("byte", "bytes") + $", SCID {rep.Scid}, {rep.Frames} frame, " + Loc.T("pacchetti: ", "packets: ") + rep.Apids.Sum(a => a.Packets));
                if (rep.Scid is 11 or 12 or 13 && rep.FrameSize == 1024)
                {
                    AddLog(Loc.T("Riconosciuto MetOp: ricostruisco AVHRR, MHS, AMSU-A, radar ASCAT, spettrometro GOME-2, immagine e spettri infrarossi IASI e conteggi di particelle SEM…", "MetOp recognised: rebuilding AVHRR, MHS, AMSU-A, ASCAT radar, GOME-2 spectrometer, IASI infrared picture and spectra, and SEM particle counts…"));
                    var metopNorad = rep.Scid switch { 11 => 38771, 12 => 29499, 13 => 43689, _ => 0 };
                    var me = await Task.Run(() => AhrptNative.Assemble(MetopMhs.ReadCadu(inputFile), Path.Combine(dir, "metop"), m => AddLog(m), tleSource: () => SatCatalog.Targets.FirstOrDefault(x => x.Norad == metopNorad) is { } mt && TryGetTleLines(mt, out var m1, out var m2) ? (m1, m2) : null));
                    if (me.Images.Count > 0) AddLog(Loc.T("MetOp: immagini ricostruite.", "MetOp: pictures rebuilt."));
                }
                var vc4 = Directory.GetFiles(dir, "vc4_apid*.bin");
                if (vc4.Length > 0)
                {
                    var r = ProbaVSband.Assemble(vc4.SelectMany(ProbaVSband.ReadPacketFile), Path.Combine(dir, "probav"), m => AddLog(m));
                    if (r.Images.Count > 0) AddLog(Loc.T("PROBA-V: immagini ricostruite.", "PROBA-V: pictures rebuilt."));
                    var vx = await Task.Run(() => ProbaVegetationX.Decode(dir, Path.Combine(dir, "probav_x"), m => AddLog(m)));
                    if (vx.Count > 0) AddLog(Loc.T("PROBA-V VEGETATION-X: immagini ricostruite dal flusso compresso BPE (decodificatore uguale alla libreria di riferimento, non provato su registrazioni vere).", "PROBA-V VEGETATION-X: pictures rebuilt from the BPE-compressed stream (decoder identical to the reference library, not tried on real recordings)."));
                }
                var missionFiles = await Task.Run(() => MissionReaders.Decode(dir, Path.Combine(dir, "missioni"), m => AddLog(m)));
                if (missionFiles.Count > 0) AddLog(Loc.T("Strumenti EarthCARE / GCOM-W1 / Landsat / AIM: immagini ricostruite (non verificate su registrazioni vere).", "EarthCARE / GCOM-W1 / Landsat / AIM instruments: pictures rebuilt (not verified on real recordings)."));
                if (rep.Scid == 237 && rep.FrameSize == 1199)
                {
                    AddLog(Loc.T("Riconosciuto SciSat-1: ricostruisco lo spettrometro MAESTRO…", "SciSat-1 recognised: rebuilding the MAESTRO spectrometer…"));
                    var sc = await Task.Run(() => SciSat1.Decode(inputFile, Path.Combine(dir, "scisat1"), m => AddLog(m)));
                    if (sc.Count > 0) AddLog(Loc.T("SciSat-1: immagini ricostruite.", "SciSat-1: pictures rebuilt."));
                }
                var wsfFile = Path.Combine(dir, "vc35_apid1005.bin");
                if (rep.Scid == 120 && File.Exists(wsfFile))
                {
                    var wr = WsfmMwi.Assemble(ProbaVSband.ReadPacketFile(wsfFile), Path.Combine(dir, "wsfm"), m => AddLog(m));
                    if (wr.Images.Count > 0) AddLog(Loc.T("WSF-M: immagini del radiometro ricostruite.", "WSF-M: radiometer pictures rebuilt."));
                }
                var matsFile = Path.Combine(dir, "vc1_apid100.bin");
                if (rep.Scid == 558 && File.Exists(matsFile))
                {
                    var packets = ProbaVSband.ReadPacketFile(matsFile).ToList();
                    var mr = MatsNadir.Assemble(packets, Path.Combine(dir, "mats"), m => AddLog(m));
                    var limb = MatsNadir.Limb(packets, Path.Combine(dir, "mats"), m => AddLog(m));
                    if (mr.Images.Count + limb.Count > 0) AddLog(Loc.T("MATS: immagini ricostruite.", "MATS: pictures rebuilt."));
                }
                if (rep.Scid == 524)
                {
                    var jr = Jason3Telemetry.Write(Directory.GetFiles(dir, "vc*_apid*.bin").SelectMany(ProbaVSband.ReadPacketFile), Path.Combine(dir, "jason3"), m => AddLog(m));
                    if (jr.Files.Count > 0) AddLog(Loc.T("Jason-3: telemetria scientifica salvata (CSV e eco Poseidon).", "Jason-3: science telemetry saved (CSV and Poseidon echoes)."));
                }
                if (rep.Scid == 160)
                    foreach (var apid in new[] { 426, 427 })
                    {
                        var hf = Path.Combine(dir, $"vc4_apid{apid}.bin"); if (!File.Exists(hf)) continue;
                        var hr = HinodeXrt.Assemble(ProbaVSband.ReadPacketFile(hf), Path.Combine(dir, "hinode_xrt" + apid), m => AddLog(m));
                        if (hr.Images.Count > 0) AddLog(Loc.T("Hinode XRT: immagini a raggi X ricostruite (anche parziali: dipende dai pacchetti arrivati).", "Hinode XRT: X-ray pictures rebuilt (partial ones too: it depends on the packets received)."));
                    }
                var txt = Path.Combine(dir, "cadu.txt");
                File.WriteAllLines(txt, rep.Apids.Select(a => $"VC{a.Vc} APID {a.Apid}: {a.Packets} " + Loc.T("pacchetti", "packets") + $", {a.Bytes} " + Loc.T("byte", "bytes")));
            }
            catch (Exception ex) { LastError = ex.Message; AddLog(Loc.T("Analisi CADU non riuscita: ", "CADU analysis failed: ") + ex.Message); }
            finally { EndDecoding(); StatusChanged?.Invoke(); }
        }

        /// <summary>Decodes a kept raw recording again, with another pipeline (e.g. the other LRPT bit rate).</summary>
        public async Task RedecodeAsync(SatRecording rec, SatPipelineInfo pipeline, string extra)
        {
            if (IsRecording || IsDecoding) return;
            var raw = Path.Combine(rec.Folder, "pass.cu8");
            if (!File.Exists(raw)) { AddLog(Loc.T("La registrazione grezza non c'è più (attiva «Conserva il file grezzo»).", "The raw recording is gone (enable \"Keep the raw file\").")); return; }
            var rate = rec.SampleRate > 0 ? rec.SampleRate : (int)(pipeline.DefaultSampleRate > 0 ? pipeline.DefaultSampleRate : 288_000);
            try { var d = Path.Combine(rec.Folder, "decoded"); if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
            await DecodeAsync(raw, rec.Folder, rec.Name, new[] { new SatAttempt(pipeline.Name, pipeline.Id, extra ?? "") }, rate, "cu8", null, keepRaw: true, ownsInput: false, level: "baseband");
        }

        /// <summary>
        /// Projects a decoded picture onto a map with SatDump's projection tool (equirectangular, auto-sized to the swath, with the coast
        /// and borders drawn). Needs the <c>product.cbor</c> that SatDump wrote next to the picture. Returns the new picture, or null.
        /// </summary>
        public async Task<string?> ProjectAsync(string imagePath, bool overlay = true)
        {
            if (!SatDumpInstalled) { AddLog(Loc.T("SatDump non installato.", "SatDump is not installed.")); return null; }
            var dir = Path.GetDirectoryName(imagePath) ?? "";
            var product = Path.Combine(dir, "product.cbor");
            if (!File.Exists(product)) { AddLog(Loc.T("Questa immagine non ha un prodotto SatDump (product.cbor): niente da proiettare.", "This picture has no SatDump product (product.cbor): nothing to project.")); return null; }
            if (new FileInfo(product).Length < 2000) { AddLog(Loc.T("Il prodotto è vuoto (segnale troppo debole): niente da proiettare.", "The product is empty (signal too weak): nothing to project.")); return null; }
            var stem = Path.GetFileNameWithoutExtension(imagePath);
            foreach (var suffix in new[] { "_corrected", "_projected", "_map", "_mappa" }) if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) stem = stem.Substring(0, stem.Length - suffix.Length);
            var outFile = Path.Combine(dir, stem + "_mappa.png");
            // the files are named <instrument>_rgb_<composite>.png and SatDump finds the composite by that last part ("MCIR", "MSA"...)
            var at = stem.LastIndexOf("rgb_", StringComparison.OrdinalIgnoreCase);
            var composite = at >= 0 ? stem.Substring(at + 4) : "";
            if (composite.Length == 0) { AddLog(Loc.T("Si proiettano solo le immagini composite a colori (nome tipo «msu_mr_rgb_MCIR»), non i canali singoli.", "Only colour composite pictures can be projected (named like \"msu_mr_rgb_MCIR\"), not single channels.")); return null; }
            if (composite.All(char.IsDigit)) { AddLog(Loc.T("Questo composito ha un nome solo numerico e lo strumento di SatDump non lo accetta da riga di comando: scegli MCIR o un altro.", "This composite has a purely numeric name that SatDump's command line cannot take: pick MCIR or another one.")); return null; }
            var args = $"project -layer --type product --file \"{product}\" --composite \"{composite}\" -target --file \"{outFile}\" --type equirec --auto_mode true --width 2400 --height 1200"
                       + (overlay ? " --draw_map_overlay true" : "");
            AddLog(Loc.T("Proietto su mappa con SatDump: ", "Projecting onto a map with SatDump: ") + stem + "…");
            var log = new StringBuilder();
            try
            {
                var psi = new ProcessStartInfo { FileName = SatDumpExe, Arguments = args, WorkingDirectory = SatDumpDir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using var p = ExternalTool.Start(psi) ?? throw new InvalidOperationException("SatDump did not start");
                p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
                p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
                await Task.Run(() => { if (!p.WaitForExit(10 * 60 * 1000)) { try { p.Kill(true); } catch { } } });
            }
            catch (Exception ex) { AddLog(Loc.T("Proiezione non riuscita: ", "Projection failed: ") + ex.Message); return null; }
            if (File.Exists(outFile) && new FileInfo(outFile).Length > 0) { AddLog(Loc.T("Proiezione pronta: ", "Projection ready: ") + Path.GetFileName(outFile)); return outFile; }
            string text; lock (log) text = log.ToString();
            var reason = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Contains("(E)") && !l.Contains("plugin") && !l.Contains("SDRPlay")) ?? "";
            AddLog(Loc.T("Proiezione non riuscita", "Projection failed") + (reason.Length > 0 ? ": " + reason : "") + Loc.T(" (immagine o prodotto non proiettabile, per esempio un canale singolo).", " (the picture or product cannot be projected, for example a single channel)."));
            return null;
        }

        public void StopRecording()
        {
            if (IsRecording || IsContinuous) AddLog(Loc.T("Stop premuto: fermo la registrazione.", "Stop pressed: stopping the recording."));
            _continuousCts?.Cancel(); _recordCts?.Cancel();
        }

        /// <summary>Writes the recordings kept on disk as an ADIF file (one record each); the locator is the receiver's when it is known. Returns the number of records.</summary>
        public int ExportAdif(string path)
        {
            var list = SatObservationLog.FromRecordings(LoadRecordings(), _hasObserver ? SatObservationLog.Locator(_obsLat, _obsLon) : "");
            File.WriteAllText(path, SatObservationLog.ToAdif(list), new System.Text.UTF8Encoding(false)); return list.Count;
        }

        public static void DeleteRecording(SatRecording r)
        {
            try { if (Directory.Exists(r.Folder) && r.Folder.StartsWith(OutputRoot, StringComparison.OrdinalIgnoreCase)) Directory.Delete(r.Folder, true); } catch { }
        }

        /// <summary>Earlier recordings found on disk, newest first.</summary>
        public static IReadOnlyList<SatRecording> LoadRecordings()
        {
            var list = new List<SatRecording>();
            try
            {
                if (!Directory.Exists(OutputRoot)) return list;
                foreach (var dir in Directory.EnumerateDirectories(OutputRoot))
                {
                    var decoded = Path.Combine(dir, "decoded");
                    var imgs = new List<string>(); var others = new List<string>();
                    if (Directory.Exists(decoded))
                        foreach (var f in Directory.EnumerateFiles(decoded, "*", SearchOption.AllDirectories).OrderBy(f => f))
                        {
                            var ext = Path.GetExtension(f);
                            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase)) imgs.Add(f);
                            else if (TextExt.Contains(ext) && !SkipNames.Contains(Path.GetFileName(f)) && new FileInfo(f).Length > 0) others.Add(f);
                        }
                    RecordingMeta? meta = null;
                    try { var mp = Path.Combine(dir, "meta.json"); if (File.Exists(mp)) meta = JsonSerializer.Deserialize<RecordingMeta>(File.ReadAllText(mp)); } catch { }
                    list.Add(new SatRecording
                    {
                        Name = meta?.Name is { Length: > 0 } n ? n + "  " + Directory.GetCreationTime(dir).ToString("dd/MM HH:mm", CultureInfo.InvariantCulture) : Path.GetFileName(dir),
                        Folder = dir, TimeUtc = Directory.GetCreationTimeUtc(dir), Images = imgs, Files = others,
                        Pipeline = meta?.Pipeline ?? "", SampleRate = meta?.SampleRate ?? 0, FrequencyMHz = meta?.FrequencyMHz ?? 0,
                        HasRaw = File.Exists(Path.Combine(dir, "pass.cu8")), Norad = meta?.Norad ?? 0, MaxElevationDeg = meta?.MaxElevationDeg ?? 0,
                    });
                }
            }
            catch { }
            return list.OrderByDescending(r => r.TimeUtc).ToList();
        }

        // ------------------------------------------------------------------ antenna rotator (hamlib rotctld)

        /// <summary>Points the rotator at <paramref name="t"/> once a second while it is above the horizon, until <see cref="StopRotator"/>.</summary>
        public void StartRotator(SatTarget t)
        {
            RunRotator(() => { var pos = GetPosition(t, _obsLat, _obsLon, DateTime.UtcNow, FrequencyOf(t)); return pos == null ? null : (pos.AzimuthDeg, pos.ElevationDeg); }, 1000);
        }

        /// <summary>Points the rotator at the Moon, a planet or a space probe whose position comes from JPL Horizons (a table of a few hours, refreshed before it runs out).</summary>
        public void StartRotatorForBody(HorizonsClient.Body body)
        {
            List<HorizonsClient.Point> track = new(); var from = DateTime.MinValue; var client = new HorizonsClient(); var busy = false;
            async Task Refresh()
            {
                busy = true;
                try { var t0 = DateTime.UtcNow.AddMinutes(-2); track = await client.GetTrackAsync(body.Command, _obsLat, _obsLon, 0.1, t0, t0.AddHours(6), 1); from = t0; AddLog(Loc.T($"Horizons: posizione di {body.Name} per le prossime 6 ore.", $"Horizons: position of {body.Name} for the next 6 hours.")); }
                catch (Exception ex) { RotatorStatus = Loc.T("Horizons: ", "Horizons: ") + ex.Message; }
                finally { busy = false; }
            }
            RunRotator(() =>
            {
                if (!busy && (track.Count == 0 || DateTime.UtcNow > track[^1].TimeUtc.AddMinutes(-20))) _ = Refresh();
                var p = HorizonsClient.At(track, DateTime.UtcNow); return p == null ? null : (p.AzimuthDeg, p.ElevationDeg);
            }, 5000);
        }

        private void RunRotator(Func<(double Az, double El)?> position, int periodMs)
        {
            var s = SettingsStore.Load();
            if (!s.RotatorEnabled || !_hasObserver) return;
            StopRotator();
            _rotatorCts = new CancellationTokenSource();
            var token = _rotatorCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var client = new TcpClient();
                    await client.ConnectAsync(s.RotatorHost, s.RotatorPort, token);
                    await using var stream = client.GetStream();
                    var buf = new byte[256];
                    while (!token.IsCancellationRequested)
                    {
                        var pos = position();
                        if (pos != null && pos.Value.El >= 0)
                        {
                            var cmd = Encoding.ASCII.GetBytes($"P {pos.Value.Az.ToString("0.0", CultureInfo.InvariantCulture)} {pos.Value.El.ToString("0.0", CultureInfo.InvariantCulture)}\n");
                            await stream.WriteAsync(cmd, token);
                            _ = await stream.ReadAsync(buf, token);                 // "RPRT 0"
                            RotatorStatus = $"Az {pos.Value.Az:0}° El {pos.Value.El:0}°";
                        }
                        else RotatorStatus = Loc.T("sotto l'orizzonte", "below the horizon");
                        await Task.Delay(periodMs, token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { RotatorStatus = Loc.T("rotore: ", "rotator: ") + ex.Message; AddLog(RotatorStatus); }
            }, token);
        }

        /// <summary>The GeoTIFF that sits next to a map picture made by the native projection (same name, .tif), or null.</summary>
        public static string? GeoTiffOf(string imagePath) { var t = Path.ChangeExtension(imagePath, ".tif"); return File.Exists(t) ? t : null; }

        /// <summary>Re-projects a native map picture (Mercator, stereographic, or a globe view) using its GeoTIFF; returns the new PNG or null.</summary>
        public async Task<string?> ProjectNativeAsync(string imagePath, MapProjection.Kind kind)
        {
            var tif = GeoTiffOf(imagePath);
            // a geostationary picture has no map yet: it is drawn on one first, from its position file
            if (tif == null && GeoRef.For(imagePath) is { Geos: not null } place)
            {
                var map = await Task.Run(() =>
                {
                    var picture = PngReader.Read(File.ReadAllBytes(imagePath));
                    var bytes = Array.ConvertAll(picture.Samples, v => (byte)Math.Clamp(v * 255 + 0.5f, 0, 255));
                    var target = Path.Combine(Path.GetDirectoryName(imagePath) ?? "", "mappa_" + Path.GetFileNameWithoutExtension(imagePath) + ".png");
                    return place.ToMap(bytes, picture.Width, picture.Height, picture.Channels, target);
                });
                if (map != null) { imagePath = map; tif = GeoTiffOf(map); AddLog(Loc.T("Mappa pronta: ", "Map ready: ") + Path.GetFileName(map)); }
            }
            if (tif == null) { AddLog(Loc.T("Questa immagine non ha un GeoTIFF accanto: le proiezioni si fanno sulle mappe native (APT, HRPT, AHRPT, VIRR).", "This picture has no GeoTIFF next to it: projections work on native maps (APT, HRPT, AHRPT, VIRR).")); return null; }
            return await Task.Run(() =>
            {
                var r = GeoTiff.Read(tif); if (r == null) { AddLog(Loc.T("GeoTIFF non leggibile.", "GeoTIFF not readable.")); return null; }
                var src = new MapProjection.Source(r.Pixels, r.Width, r.Height, r.Channels, r.LonWest, r.LatNorth, r.DegPerPixelX, r.DegPerPixelY);
                var res = MapProjection.Reproject(src, kind, 2400);
                var name = kind switch { MapProjection.Kind.Mercator => "mercatore", MapProjection.Kind.Stereographic => "stereografica", MapProjection.Kind.TransverseMercator => "mercatore_trasverso", _ => "globo" };
                var stem = Path.GetFileNameWithoutExtension(imagePath); var outPath = Path.Combine(Path.GetDirectoryName(imagePath) ?? "", stem + "_" + name + ".png");
                PngWriter.Save(outPath, res.Pixels, res.Width, res.Height, r.Channels);
                AddLog(Loc.T("Proiezione pronta: ", "Projection ready: ") + Path.GetFileName(outPath)); return outPath;
            });
        }

        private CancellationTokenSource? _radioCts;
        /// <summary>What the radio Doppler follower is doing ("" when off).</summary>
        public string RadioStatus { get => _radioStatus; private set { if (_radioStatus == value) return; _radioStatus = value; StatusChanged?.Invoke(); } }
        private string _radioStatus = "";

        /// <summary>
        /// Follows the Doppler shift of <paramref name="t"/> on a radio controlled through Hamlib rigctld (host, port): the receive frequency is
        /// <paramref name="downMHz"/> plus the shift, the split transmit frequency (when <paramref name="upMHz"/> is above 0) is moved the other way. Runs once a second above the horizon.
        /// </summary>
        public void StartRadioDoppler(SatTarget t, string host, int port, double downMHz, double upMHz) => StartRadio(t, host, port, downMHz, upMHz, null, 0, "", 0, false);

        /// <summary>Where the uplink of a satellite sits (centre in MHz, 0 when unknown) and whether its transponder inverts, from the SatNOGS list.</summary>
        public static (double UpMHz, bool Invert) UplinkOf(SatTarget t)
        {
            SatNogsRow? best = null;
            foreach (var r in SatNogsDb.Rows)
                if (r.Norad == t.Norad && r.UplinkMHz > 0 && (best == null || Math.Abs(r.DownlinkMHz - t.FrequencyMHz) < Math.Abs(best.DownlinkMHz - t.FrequencyMHz))) best = r;
            return best == null ? (0, false) : (best.UplinkMHz, best.Invert);
        }

        /// <summary>Starts the radio on <paramref name="t"/> with the saved radio settings (uplink and inversion from the SatNOGS list).</summary>
        public bool StartRadioFor(SatTarget t)
        {
            var s = SettingsStore.Load(); var (up, invert) = UplinkOf(t);
            StartRadio(t, s.RadioHost, s.RadioPort, FrequencyOf(t), up, s.Radio2Enabled ? s.Radio2Host : null, s.Radio2Port, s.RadioMode, s.RadioCtcssHz, invert);
            return invert;
        }

        // ---- station on its own: radio + rotator follow the HAM passes in sequence
        private CancellationTokenSource? _stationCts;
        public bool StationRunning { get; private set; }
        /// <summary>The pass the station is following now, or null.</summary>
        public SatPass? StationPass { get; private set; }

        public void StartStation(double lat, double lon)
        {
            if (StationRunning) return;
            SetObserver(lat, lon); _stationCts = new CancellationTokenSource(); StationRunning = true;
            var token = _stationCts.Token;
            AddLog(Loc.T("Stazione automatica attiva: radio e rotore seguono i passaggi HAM uno dopo l'altro.", "Automatic station on: radio and rotator follow the HAM passes one after the other."));
            StatusChanged?.Invoke();
            _ = Task.Run(() => StationLoopAsync(lat, lon, token));
        }

        public void StopStation()
        {
            _stationCts?.Cancel(); StationRunning = false; EndStationPass(false);
            AddLog(Loc.T("Stazione automatica spenta.", "Automatic station off.")); StatusChanged?.Invoke();
        }

        private void EndStationPass(bool announce)
        {
            if (StationPass is not { } p) return;
            StationPass = null; StopRadioDoppler(); StopRotator();
            if (announce) Alert(p.Target.Name, Loc.T("Passaggio finito.", "Pass over."));
            StatusChanged?.Invoke();
        }

        private async Task StationLoopAsync(double lat, double lon, CancellationToken token)
        {
            var lastRefresh = DateTime.MinValue;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (DateTime.UtcNow - lastRefresh > RefreshInterval() || Passes.Count == 0)
                    {
                        try { await RefreshPassesAsync(lat, lon); } catch (Exception ex) { AddLog("Passes: " + ex.Message); }
                        lastRefresh = DateTime.UtcNow;
                    }
                    var now = DateTime.UtcNow; var minEl = Math.Clamp(SettingsStore.Load().StationMinElevation, 0, 80);
                    var due = Passes.Where(p => p.Target.IsHam && p.MaxElevationDeg >= minEl && p.EndUtc > now.AddSeconds(60) && p.StartUtc - now <= TimeSpan.FromSeconds(20)).ToList();
                    if (StationPass is { } cur)
                    {
                        var curPos = GetPosition(cur.Target, lat, lon, now, FrequencyOf(cur.Target));
                        var over = now >= cur.EndUtc || curPos == null || (curPos.ElevationDeg < 0 && now > cur.MaxTimeUtc);
                        // handoff: the current satellite is low and descending and another one is already above 10 degrees
                        var other = !over && curPos != null && curPos.ElevationDeg < HandoffElevationDeg && now > cur.MaxTimeUtc
                            ? due.Where(p => p.Target.Norad != cur.Target.Norad && GetPosition(p.Target, lat, lon, now, FrequencyOf(p.Target)) is { ElevationDeg: >= HandoffElevationDeg }).OrderBy(p => PriorityOf(p.Target.Norad)).FirstOrDefault()
                            : null;
                        if (over || other != null) { EndStationPass(true); if (other != null) BeginStationPass(other); }
                    }
                    else
                    {
                        var next = due.OrderBy(p => PriorityOf(p.Target.Norad)).ThenByDescending(p => p.MaxElevationDeg).ThenBy(p => p.StartUtc).FirstOrDefault();
                        if (next != null) BeginStationPass(next);
                    }
                    await Task.Delay(2000, token);
                }
            }
            catch (OperationCanceledException) { }
        }

        private void BeginStationPass(SatPass p)
        {
            StationPass = p; p.State = "station";
            Alert(p.Target.Name, Loc.T($"Passaggio in corso: elevazione massima {p.MaxElevationDeg:0}°, finisce alle {p.EndUtc.ToLocalTime():HH:mm}. Radio e rotore agganciati.", $"Pass under way: max elevation {p.MaxElevationDeg:0}°, ends at {p.EndUtc.ToLocalTime():HH:mm}. Radio and rotator locked on."));
            StartRotator(p.Target); StartRadioFor(p.Target);
            StatusChanged?.Invoke();
        }

        /// <summary>Shift inside a linear transponder in kHz, changed while the radio follows: the uplink moves by the same amount (the other way when inverting).</summary>
        public double RadioOffsetKHz { get; set; }

        /// <summary>
        /// The radio follows the satellite: downlink plus Doppler on the first rigctld; the uplink on the same radio (split) or on a second rigctld
        /// (<paramref name="txHost"/>, empty = same radio). Sets the mode and the uplink CTCSS tone when given. We only set frequencies: the radio transmits when the operator keys it.
        /// </summary>
        public void StartRadio(SatTarget t, string host, int port, double downMHz, double upMHz, string? txHost, int txPort, string mode, double ctcssHz, bool invert)
        {
            StopRadioDoppler(); if (!_hasObserver) { RadioStatus = Loc.T("radio: manca la posizione del ricevitore", "radio: the receiver position is not set"); return; }
            _radioCts = new CancellationTokenSource(); var token = _radioCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var rig = new RigctldClient();
                    if (!await rig.ConnectAsync(host, port)) { RadioStatus = Loc.T("radio: rigctld non raggiungibile", "radio: rigctld unreachable") + " (" + rig.LastError + ")"; AddLog(RadioStatus); return; }
                    RigctldClient? txRig = null;
                    if (!string.IsNullOrWhiteSpace(txHost) && upMHz > 0)
                    {
                        txRig = new RigctldClient();
                        if (!await txRig.ConnectAsync(txHost!, txPort)) { RadioStatus = Loc.T("radio di salita: rigctld non raggiungibile", "uplink radio: rigctld unreachable") + " (" + txRig.LastError + ")"; AddLog(RadioStatus); txRig.Dispose(); return; }
                    }
                    try
                    {
                    if (!string.IsNullOrWhiteSpace(mode)) await rig.SetModeAsync(mode);
                    if (upMHz > 0 && ctcssHz > 0) await (txRig ?? rig).SetCtcssToneAsync(ctcssHz);
                    var tracker = new RadioDopplerTracker { TxRig = txRig, Invert = invert }; var now = DateTime.UtcNow;
                    while (!token.IsCancellationRequested)
                    {
                        now = DateTime.UtcNow; var pos = GetPosition(t, _obsLat, _obsLon, now, downMHz);
                        if (pos != null && pos.ElevationDeg >= 0)
                        {
                            tracker.OffsetKHz = RadioOffsetKHz;
                            var ok = await tracker.UpdateAsync(rig, downMHz, upMHz, mhz => GetPosition(t, _obsLat, _obsLon, now, mhz)?.DopplerHz ?? 0);
                            RadioStatus = ok ? $"{downMHz:0.000} MHz {pos.DopplerHz:+0;-0} Hz" : Loc.T("radio: comando rifiutato", "radio: command refused");
                        }
                        else RadioStatus = Loc.T("radio: sotto l'orizzonte", "radio: below the horizon");
                        await Task.Delay(1000, token);
                    }
                    }
                    finally { txRig?.Dispose(); }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { RadioStatus = Loc.T("radio: ", "radio: ") + ex.Message; AddLog(RadioStatus); }
            }, token);
        }

        public void StopRadioDoppler() { try { _radioCts?.Cancel(); } catch { } RadioStatus = ""; }

        public void StopRotator() { try { _rotatorCts?.Cancel(); } catch { } RotatorStatus = ""; }

        private void AddLog(string line)
        {
            var text = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + line;
            lock (_lock) { _log.Add(text); if (_log.Count > 200) _log.RemoveAt(0); }
            AppLog.Write("Satellite", line);
            LogLine?.Invoke(text);
        }

        public void Dispose() { _stationCts?.Cancel(); _armCts?.Cancel(); _recordCts?.Cancel(); _watchCts?.Cancel(); StopRotator(); }
    }
}
