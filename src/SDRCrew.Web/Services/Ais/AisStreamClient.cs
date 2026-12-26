using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Ais
{
    public sealed class AisStreamSettings
    {
        public bool Enabled { get; set; }
        /// <summary>The user's own Open Waters AIS token. It lives only in this file, in the user's data folder, and is only ever sent to openwaters.io.</summary>
        public string ApiKey { get; set; } = "";
    }

    public sealed class AisStreamSettingsStore
    {
        private static string Path_ => Path.Combine(Rtl433SettingsStore.AppDataDir, "openwaters_settings.json");

        public AisStreamSettings Load()
        {
            try { if (File.Exists(Path_)) return JsonSerializer.Deserialize<AisStreamSettings>(File.ReadAllText(Path_)) ?? new AisStreamSettings(); }
            catch { /* damaged file: defaults */ }
            return new AisStreamSettings();
        }

        public void Save(AisStreamSettings s)
        {
            try { File.WriteAllText(Path_, JsonSerializer.Serialize(s)); } catch { /* best effort */ }
        }
    }

    public sealed record AisStreamPosition(int Mmsi, double Lat, double Lon, double? SpeedKnots, double? CourseDeg, string? Name);
    /// <summary>A fixed station (AIS base station, message 4): coast stations use the same MMSI on DSC.</summary>
    public sealed record AisStreamStation(int Mmsi, double Lat, double Lon);
    public sealed record AisStreamStatic(int Mmsi, string? Name, string? CallSign, int? Imo, int? ShipType, string? Destination);

    /// <summary>
    /// Follows a few ships (by MMSI, up to 200) on the Open Waters AIS stream (it speaks the
    /// aisstream.io format; aisstream.io itself closed at the end of 2026). Only the MMSIs asked for and the user's token leave the computer;
    /// positions are passed on and never stored. The connection is rebuilt with a pause when it drops (the service gives no guarantee).
    /// </summary>
    public sealed class AisStreamClient : IDisposable
    {
        private const string Url = "wss://ais.openwaters.io/v0/stream";
        // a personal token takes 50 MMSI numbers in one subscription: ten are kept for coast stations when some are wanted
        public const int MaxShips = 50;
        public const int MaxStations = 10;

        private readonly object _lock = new();
        private HashSet<int> _wanted = new();
        private HashSet<int> _stations = new();
        private AisStreamSettings _settings = new();
        private CancellationTokenSource? _cts;
        private Task? _loop;
        private volatile bool _resend;
        private bool _disposed;

        public event Action<AisStreamPosition>? Position;
        public event Action<AisStreamStatic>? Static;
        public event Action<AisStreamStation>? Station;
        public event Action<string>? Status;

        public bool Running => _loop is { IsCompleted: false };

        public void Configure(AisStreamSettings settings)
        {
            lock (_lock) _settings = settings;
            Reconcile();
        }

        /// <summary>The ships to follow now (the most recent callers first); an empty list closes the connection.</summary>
        public void Follow(IEnumerable<int> mmsis)
        {
            var set = new HashSet<int>(mmsis.Where(m => m > 0).Take(MaxShips));
            lock (_lock) { if (set.SetEquals(_wanted)) return; _wanted = set; }
            _resend = true;
            Reconcile();
        }

        /// <summary>Coast stations (00MID...) whose position is not known yet: their AIS base station report is asked for (fixed stations, so the answer is kept).</summary>
        public void FollowStations(IEnumerable<int> mmsis)
        {
            var set = new HashSet<int>(mmsis.Where(m => m > 0).Take(MaxStations));
            lock (_lock) { if (set.SetEquals(_stations)) return; _stations = set; }
            _resend = true;
            Reconcile();
        }

        private void Reconcile()
        {
            lock (_lock)
            {
                var want = !_disposed && _settings.Enabled && _settings.ApiKey.Length >= 20 && (_wanted.Count > 0 || _stations.Count > 0);
                if (want && !Running)
                {
                    _cts = new CancellationTokenSource();
                    var ct = _cts.Token;
                    _loop = Task.Run(() => RunAsync(ct));
                }
                else if (!want && _cts != null)
                {
                    _cts.Cancel(); _cts = null;
                    if (_settings.Enabled && _settings.ApiKey.Length < 20) Status?.Invoke(Loc.T("Chiave non valida", "Invalid key"));
                    else Status?.Invoke(_settings.Enabled ? Loc.T("In attesa di chiamate da seguire", "Waiting for calls to follow") : Loc.T("Spento", "Off"));
                }
            }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            var backoff = 5;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var ws = new ClientWebSocket();
                    ws.Options.DangerousDeflateOptions = new WebSocketDeflateOptions();
                    // the service asks every client to say which program and version it is
                    ws.Options.SetRequestHeader("User-Agent", "SDRCrew/" + (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0") + " (https://www.sdrcrew.com)");
                    Status?.Invoke(Loc.T("Collegamento a openwaters.io…", "Connecting to openwaters.io…"));
                    await ws.ConnectAsync(new Uri(Url), ct);
                    await SendSubscriptionAsync(ws, ct);
                    _resend = false;
                    var buf = new byte[1 << 16];
                    var lastSub = DateTime.UtcNow;
                    // the list of ships changed: send a new subscription (the service allows one per second at most). A send may run while the
                    // read below waits; cancelling a read would abort the socket, so the reader never has a time limit
                    var resender = Task.Run(async () =>
                    {
                        try
                        {
                            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                            {
                                await Task.Delay(1000, ct);
                                if (_resend && DateTime.UtcNow - lastSub > TimeSpan.FromSeconds(3))
                                {
                                    _resend = false; lastSub = DateTime.UtcNow;
                                    await SendSubscriptionAsync(ws, ct);
                                }
                            }
                        }
                        catch { /* the connection ended */ }
                    }, ct);
                    while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                    {
                        using var ms = new MemoryStream();
                        WebSocketReceiveResult r;
                        do { r = await ws.ReceiveAsync(buf, ct); ms.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
                        if (r.MessageType == WebSocketMessageType.Close) { Status?.Invoke(Loc.T("openwaters.io ha chiuso il collegamento: ", "openwaters.io closed the connection: ") + (ws.CloseStatusDescription ?? ws.CloseStatus?.ToString())); break; }
                        backoff = 5;
                        Handle(ms.ToArray());
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { Status?.Invoke(Loc.T("Collegamento caduto: ", "Connection lost: ") + ex.Message); }
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(TimeSpan.FromSeconds(backoff), ct); } catch (OperationCanceledException) { break; }
                backoff = Math.Min(60, backoff * 2);
            }
        }

        private async Task SendSubscriptionAsync(ClientWebSocket ws, CancellationToken ct)
        {
            string key; int[] mmsis, stations;
            lock (_lock) { key = _settings.ApiKey; mmsis = _wanted.ToArray(); stations = _stations.ToArray(); }
            // the box is the whole world: the ships are chosen by their MMSI
            var sub = JsonSerializer.Serialize(new
            {
                APIKey = key,
                BoundingBoxes = new[] { new[] { new[] { -90.0, -180.0 }, new[] { 90.0, 180.0 } } },
                FiltersShipMMSI = mmsis.Take(MaxShips - stations.Length).Concat(stations).Select(m => m.ToString("D9")).ToArray(),
                FilterMessageTypes = new[] { "PositionReport", "StandardClassBPositionReport", "ExtendedClassBPositionReport", "ShipStaticData", "StaticDataReport", "BaseStationReport" },
            });
            await ws.SendAsync(Encoding.UTF8.GetBytes(sub), WebSocketMessageType.Text, true, ct);
            Status?.Invoke(stations.Length == 0
                ? string.Format(Loc.T("Segue {0} navi su openwaters.io", "Following {0} ships on openwaters.io"), Math.Min(mmsis.Length, MaxShips - stations.Length))
                : string.Format(Loc.T("Segue {0} navi e cerca {1} stazioni costiere su openwaters.io", "Following {0} ships and looking for {1} coast stations on openwaters.io"), Math.Min(mmsis.Length, MaxShips - stations.Length), stations.Length));
        }

        private static JsonElement? Prop(JsonElement e, string name)
        {
            if (e.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in e.EnumerateObject()) if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
            return null;
        }

        private void Handle(byte[] data)
        {
            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (Prop(root, "error") is { } err) { Status?.Invoke(Loc.T("openwaters.io: ", "openwaters.io: ") + err.ToString()); return; }
                var type = Prop(root, "MessageType")?.GetString() ?? "";
                if (Prop(root, "MetaData") is not { } meta) return;
                if (Prop(meta, "MMSI") is not { } mm || !mm.TryGetInt32(out var mmsi)) return;
                var name = Prop(meta, "ShipName")?.GetString()?.Trim();
                var body = Prop(root, "Message") is { } msg && Prop(msg, type) is { } b ? b : default;

                if (type is "PositionReport" or "StandardClassBPositionReport" or "ExtendedClassBPositionReport")
                {
                    if (Prop(meta, "latitude") is { } la && Prop(meta, "longitude") is { } lo && la.TryGetDouble(out var lat) && lo.TryGetDouble(out var lon)
                        && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 && !(lat == 91 || lon == 181))
                    {
                        double? sog = Prop(body, "Sog") is { } s && s.TryGetDouble(out var sv) ? sv : null;
                        double? cog = Prop(body, "Cog") is { } c && c.TryGetDouble(out var cv) ? cv : null;
                        Position?.Invoke(new AisStreamPosition(mmsi, lat, lon, sog, cog, name));
                    }
                }
                else if (type == "BaseStationReport")
                {
                    if (Prop(meta, "latitude") is { } la && Prop(meta, "longitude") is { } lo && la.TryGetDouble(out var lat) && lo.TryGetDouble(out var lon)
                        && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 && !(lat == 91 || lon == 181) && !(lat == 0 && lon == 0))
                        Station?.Invoke(new AisStreamStation(mmsi, lat, lon));
                }
                else if (type is "ShipStaticData" or "StaticDataReport")
                {
                    string? callSign = Prop(body, "CallSign")?.GetString()?.Trim();
                    string? dest = Prop(body, "Destination")?.GetString()?.Trim();
                    int? imo = Prop(body, "ImoNumber") is { } i && i.TryGetInt32(out var iv) && iv > 0 ? iv : null;
                    int? st = Prop(body, "Type") is { } t && t.TryGetInt32(out var tv) ? tv : null;
                    var nm = name;
                    if (string.IsNullOrWhiteSpace(nm)) nm = Prop(body, "Name")?.GetString()?.Trim();
                    Static?.Invoke(new AisStreamStatic(mmsi, nm, callSign, imo, st, dest));
                }
            }
            catch { /* a frame that does not parse is skipped */ }
        }

        public void Dispose()
        {
            lock (_lock) { _disposed = true; _cts?.Cancel(); _cts = null; }
        }
    }
}
