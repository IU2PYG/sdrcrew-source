using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Ais;
using SDRCrew.Web.Services.Modes;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>One DSC call as a row of the list.</summary>
    public sealed class DscEntry : ObservableObject
    {
        private static readonly Brush Red = Frozen(Color.FromRgb(0xef, 0x44, 0x44));
        private static readonly Brush Amber = Frozen(Color.FromRgb(0xf5, 0x9e, 0x0b));
        private static readonly Brush Yellow = Frozen(Color.FromRgb(0xea, 0xb3, 0x08));
        private static readonly Brush Blue = Frozen(Color.FromRgb(0x3b, 0x82, 0xf6));
        private static readonly Brush Grey = Frozen(Color.FromRgb(0x64, 0x74, 0x8b));
        private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        public DscEntry(DscCall call) { Call = call; }
        public DscCall Call { get; }

        /// <summary>Where the ship was put on the map when the call carried no position (from the local AIS), with where that came from.</summary>
        public string FoundPosition
        {
            get => _found;
            set { if (Set(ref _found, value)) { OnPropertyChanged(nameof(HasPosition)); OnPropertyChanged(nameof(Position)); } }
        }
        private string _found = "";
        /// <summary>Name of the ship, when the local AIS or openwaters.io told it.</summary>
        public string ShipName
        {
            get => _shipName;
            set { if (Set(ref _shipName, value)) OnPropertyChanged(nameof(FromLine)); }
        }
        private string _shipName = "";
        /// <summary>The coast station of the call, as far as it is known.</summary>
        public string StationText { get; set; } = "";

        public string Title => Call.FormatText;
        public string Time => Call.TimeUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";
        public string BadgeText => (Call.IsDistress ? Loc.T("SOCCORSO", "DISTRESS") : Call.CategoryText.Length > 0 ? Call.CategoryText.ToUpperInvariant() : "DSC");
        public Brush BadgeBrush => Call.IsDistress ? Red : Call.CategoryText == Loc.T("Urgenza", "Urgency") ? Amber : Call.CategoryText == Loc.T("Sicurezza", "Safety") ? Yellow : Call.CategoryText.Length > 0 ? Blue : Grey;
        public string Nature => Call.NatureText;
        public bool HasNature => Call.NatureText.Length > 0;

        public string FromLine
        {
            get
            {
                if (Call.From.Length == 0) return "";
                var who = string.Join(" · ", new[] { Call.FromKind, Call.FromCountry }.Where(s => s.Length > 0));
                return Loc.T("Da ", "From ") + Call.From + (_shipName.Length > 0 ? "  ·  " + _shipName : "") + (who.Length > 0 ? "  ·  " + who : "");
            }
        }

        public string ToLine
        {
            get
            {
                if (Call.To.Length == 0 || Call.IsDistress) return "";
                var who = string.Join(" · ", new[] { Call.ToKind, Call.ToCountry }.Where(s => s.Length > 0));
                return Loc.T("A ", "To ") + Call.To + (who.Length > 0 ? "  ·  " + who : "");
            }
        }

        public string Extra
        {
            get
            {
                var parts = new List<string>();
                if (Call.CommandText.Length > 0) parts.Add(Call.CommandText);
                if (Call.Frequency.Length > 0) parts.Add(Call.Frequency);
                if (Call.Area is { } a) parts.Add(string.Format(CultureInfo.InvariantCulture, Loc.T("area {0:0}° - {1:0}° N, {2:0}° - {3:0}° E", "area {0:0}° to {1:0}° N, {2:0}° to {3:0}° E"), a.South, a.North, a.West, a.East));
                return string.Join("  ·  ", parts);
            }
        }

        public bool HasExtra => Extra.Length > 0;
        public bool HasPosition => Call.Lat != null || FoundPosition.Length > 0;
        public string Position => Call.Lat != null
            ? (Call.PositionText.Length > 0 ? "📍 " + Call.PositionText : "") + (Call.PositionTime.Length > 0 ? "  (" + Call.PositionTime + ")" : "")
            : FoundPosition;
        public bool HasStation => StationText.Length > 0;
        public bool Uncertain => !Call.Valid;
        public string UncertainText => Loc.T("Controllo ECC fallito: i dati potrebbero essere sbagliati", "ECC check failed: the data may be wrong");
        public string Key => Call.From;
    }

    /// <summary>
    /// A station of the DSC layer of the map: a ship placed by its own position report or, failing that, by the local AIS, or a coast station
    /// placed by the AIS base station of the same MMSI. A ship follows its AIS position while it is heard; nothing is saved.
    /// </summary>
    public sealed class DscTrack : ITrackItem
    {
        private static readonly Color DistressColor = Color.FromRgb(0xef, 0x44, 0x44);
        private static readonly Color CallColor = Color.FromRgb(0x38, 0xbd, 0xf8);
        private static readonly Color StationColor = Color.FromRgb(0xa7, 0x8b, 0xfa);
        private readonly List<(double Lat, double Lon)> _trail = new();

        public DscTrack(string mmsi, bool isStation = false) { Mmsi = mmsi; IsStation = isStation; }
        public string Mmsi { get; }
        public bool IsStation { get; }
        public DscCall Last { get; private set; } = new();
        public DateTime LastHeardUtc { get; private set; }
        public bool Distress { get; private set; }
        /// <summary>Where the position comes from: "DSC", "AIS" (the local receiver), or "stazione fissa".</summary>
        public string Source { get; private set; } = "";
        public string? StationName { get; set; }
        /// <summary>Name and details of the ship, from openwaters.io (not saved).</summary>
        public string ShipInfo { get; set; } = "";
        public (double Lat, double Lon, string Label)? Counterpart { get; set; }

        public void Touch(DscCall c) { Last = c; LastHeardUtc = DateTime.UtcNow; Distress |= c.IsDistress; }

        public void Place(double lat, double lon, string source)
        {
            Source = source; LastHeardUtc = DateTime.UtcNow;
            if (_trail.Count == 0 || Math.Abs(_trail[^1].Lat - lat) > 1e-4 || Math.Abs(_trail[^1].Lon - lon) > 1e-4) _trail.Add((lat, lon));
            if (_trail.Count > 100) _trail.RemoveAt(0);
        }

        public double? MapLat => _trail.Count > 0 ? _trail[^1].Lat : null;
        public double? MapLon => _trail.Count > 0 ? _trail[^1].Lon : null;
        public double? MapHeading => null;
        public string MapLabel => IsStation ? (StationName is { Length: > 0 } n ? n : Loc.T("Costiera ", "Coast ") + Mmsi) : (Distress ? "SOS " : "") + Mmsi;
        public Color MapColor => IsStation ? StationColor : Distress ? DistressColor : CallColor;
        public TrackShape MapShape => IsStation ? TrackShape.Square : TrackShape.Ship;
        public string? MapGlyph => null;
        public bool MapStale => DateTime.UtcNow - LastHeardUtc > (IsStation ? TimeSpan.FromDays(3650) : Distress ? TimeSpan.FromHours(24) : TimeSpan.FromHours(6));
        public IReadOnlyList<(double Lat, double Lon)> MapTrail => _trail;

        /// <summary>The line from the ship to the coast station it called, shown while the ship is selected.</summary>
        public TrackRoute? MapRoute => !IsStation && Counterpart is { } c && MapLat is double la && MapLon is double lo
            ? new TrackRoute(la, lo, Mmsi, c.Lat, c.Lon, c.Label) : null;

        public string DetailText
        {
            get
            {
                var lines = new List<string> { Last.FormatText + (Last.NatureText.Length > 0 ? "  ·  " + Last.NatureText : "") };
                var who = string.Join(" · ", new[] { Last.FromKind, Last.FromCountry }.Where(s => s.Length > 0));
                lines.Add("MMSI " + Mmsi + (who.Length > 0 ? "  ·  " + who : ""));
                if (ShipInfo.Length > 0) lines.Add(ShipInfo);
                if (MapLat is double la && MapLon is double lo)
                {
                    var inv = CultureInfo.InvariantCulture;
                    lines.Add($"{Math.Abs(la).ToString("0.000", inv)}°{(la >= 0 ? "N" : "S")}  {Math.Abs(lo).ToString("0.000", inv)}°{(lo >= 0 ? "E" : "W")}"
                        + (Source.Length > 0 ? "  (" + SourceText + ")" : ""));
                }
                if (Counterpart is { } cp) lines.Add(Loc.T("Chiamata verso: ", "Calling: ") + cp.Label);
                lines.Add(LastHeardUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC");
                return string.Join(Environment.NewLine, lines);
            }
        }

        private string SourceText => Source switch
        {
            "DSC" => Loc.T("posizione trasmessa nel DSC", "position sent in the DSC call"),
            "AIS" => Loc.T("dall'AIS ricevuto qui", "from the AIS received here"),
            "Internet" => Loc.T("da Internet (openwaters.io)", "from the Internet (openwaters.io)"),
            _ => Loc.T("stazione fissa nota dall'AIS", "fixed station known from AIS"),
        };
    }

    /// <summary>
    /// Collects the DSC calls heard by any decoder from start-up on: the list of the Modi panel and the map. A ship that sends its position
    /// is placed there; one that does not is placed from the local AIS when its MMSI is heard there too; a coast station is placed from the AIS
    /// base station of the same MMSI (the only thing saved, because a station does not move). Calls with a wrong check character are not placed.
    /// </summary>
    public sealed class DscHub : ObservableObject
    {
        private const int MaxCalls = 300;
        public static DscHub? Shared { get; private set; }

        public static DscHub Start(Dispatcher dispatcher, ModuleManager? manager = null) => Shared ??= new DscHub(dispatcher, manager);

        private readonly Dispatcher _dispatcher;
        private readonly Dictionary<string, DscTrack> _tracks = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, (double Lat, double Lon, DateTime At)> _aisNow = new();     // ships heard on the local AIS, in memory only
        private IReadOnlyList<DscTrack> _items = Array.Empty<DscTrack>();
        private int _version;
        private ITrackItem? _selected;
        private DscEntry? _selectedEntry;
        private readonly AisStreamClient _net = new();
        private readonly AisStreamSettingsStore _netStore = new();
        private AisStreamSettings _netSettings = new();
        private string _netStatus = "";

        private DscHub(Dispatcher dispatcher, ModuleManager? manager)
        {
            _dispatcher = dispatcher;
            DscLog.Received += c => dispatcher.BeginInvoke(() => Add(c));
            if (manager != null) manager.Ais.VesselUpdated += v => dispatcher.BeginInvoke(() => OnAis(v));
            CoastStationDb.Shared.Changed += () => dispatcher.BeginInvoke(RefreshStations);
            // the ships that called are looked up on openwaters.io when the user has put their own key in (nothing is saved)
            _netSettings = _netStore.Load();
            _net.Position += p => dispatcher.BeginInvoke(() => OnNetPosition(p));
            _net.Static += st => dispatcher.BeginInvoke(() => OnNetStatic(st));
            _net.Station += st => dispatcher.BeginInvoke(() => { CoastStationDb.Shared.Update(st.Mmsi, st.Lat, st.Lon); UpdateFollow(); });
            _net.Status += t => dispatcher.BeginInvoke(() => NetStatus = t);
            _net.Configure(_netSettings);
            _netStatus = NetEnabled ? Loc.T("In attesa di chiamate da seguire", "Waiting for calls to follow") : Loc.T("Spento", "Off");
            if (Environment.GetEnvironmentVariable("SDRCREW_DSC_DEMO") == "1") LoadDemo();
        }

        public ObservableCollection<DscEntry> Calls { get; } = new();
        public IReadOnlyList<DscTrack> Items { get => _items; private set => Set(ref _items, value); }
        public int Version { get => _version; private set => Set(ref _version, value); }
        public int Count => _items.Count;
        public bool NoCalls => Calls.Count == 0;
        public bool NoPosition => _items.Count == 0;
        public string Title => string.Format(CultureInfo.InvariantCulture, Loc.T("Mappa · {0} con posizione", "Map · {0} with a position"), _items.Count);
        public string ListTitle => string.Format(CultureInfo.InvariantCulture, Loc.T("Chiamate ricevute · {0}", "Calls received · {0}"), Calls.Count);

        /// <summary>Radius of the VHF reach circle (km) while a recent VHF call has no position of its own: where the ship has to be, roughly.</summary>
        public double? VhfRangeKm => Calls.Any(c => c.Call.IsVhf && c.Call.Lat == null && DateTime.UtcNow - c.Call.TimeUtc < TimeSpan.FromMinutes(30)) ? 50 : null;
        public double? ReceiverLat { get; } = new AdsbSettingsStore().Load().ReceiverLat;
        public double? ReceiverLon { get; } = new AdsbSettingsStore().Load().ReceiverLon;

        public string EmptyHint => Loc.T(
            "Nessuna chiamata ricevuta. Il DSC passa su 2187,5 / 4207,5 / 6312 / 8414,5 kHz (e altre): i soccorsi sono rari, più spesso si sentono le prove e le chiamate di routine delle stazioni costiere. La posizione arriva nei soccorsi e negli aggiornamenti di posizione: appena ne arriva una compare sulla mappa.",
            "No call received yet. DSC runs on 2187.5 / 4207.5 / 6312 / 8414.5 kHz (and others): distress alerts are rare, tests and routine calls from coast stations are more common. The position comes with distress alerts and position updates: as soon as one arrives it shows on the map.");

        public event Action<double, double>? CenterRequested;

        // ----- ships looked up on openwaters.io (the user's own key; only the MMSIs that called are sent) -----
        public bool NetHasKey => _netSettings.ApiKey.Length >= 20;
        public bool NetEnabled
        {
            get => _netSettings.Enabled;
            set
            {
                if (_netSettings.Enabled == value) return;
                _netSettings.Enabled = value; _netStore.Save(_netSettings); _net.Configure(_netSettings); UpdateFollow();
                OnPropertyChanged();
                NetStatus = value ? (NetHasKey ? Loc.T("In attesa di chiamate da seguire", "Waiting for calls to follow") : Loc.T("Manca la chiave", "No key yet")) : Loc.T("Spento", "Off");
            }
        }
        public string NetStatus { get => _netStatus; private set => Set(ref _netStatus, value); }
        public string NetHeader => Loc.T("Posizioni da Internet (openwaters.io)", "Positions from the Internet (openwaters.io)");
        public string NetEnabledText => Loc.T("Cerca le navi che chiamano su openwaters.io", "Look up the calling ships on openwaters.io");
        public string NetSaveText => Loc.T("Salva la chiave", "Save the key");
        public string NetKeyText => NetHasKey ? Loc.T("Chiave: salvata (nascosta)", "Key: saved (hidden)") : Loc.T("Chiave: non inserita", "Key: not entered");
        public string NetHelp => Loc.T(
            "Con la tua chiave gratuita (token personale) di openwaters.io il programma cerca su Internet la posizione e i dati delle navi che hanno chiamato in DSC (fino a 50) e la posizione delle stazioni costiere che chiamano (fino a 10: sono fisse, quindi si ricordano). Escono solo i numeri MMSI e la chiave; le posizioni delle navi restano a schermo e non vengono salvate.",
            "With your free openwaters.io key (personal token) the program looks up on the Internet the position and details of the ships that called on DSC (up to 50) and the position of the coast stations that call (up to 10: they are fixed, so they are remembered). Only the MMSI numbers and the key leave the computer; ship positions stay on screen and are not saved.");

        public void SetNetKey(string key)
        {
            _netSettings.ApiKey = (key ?? "").Trim(); _netStore.Save(_netSettings); _net.Configure(_netSettings); UpdateFollow();
            OnPropertyChanged(nameof(NetHasKey)); OnPropertyChanged(nameof(NetKeyText));
            NetStatus = NetHasKey ? Loc.T("Chiave salvata", "Key saved") : Loc.T("Chiave non valida", "Invalid key");
        }

        private void UpdateFollow()
        {
            var list = Calls.Where(e => e.Call.Valid && e.Call.From.Length == 9 && !IsCoastStation(e.Call.From) && int.TryParse(e.Call.From, out _))
                .Select(e => int.Parse(e.Call.From)).Distinct().Take(AisStreamClient.MaxShips).ToList();
            _net.Follow(list);
            // coast stations called or calling whose position is still unknown: asked for from their AIS base station report
            var unknown = Calls.Where(e => e.Call.Valid).SelectMany(e => new[] { e.Call.From, e.Call.To })
                .Where(m => m != null && IsCoastStation(m) && CoastStationDb.Shared.Get(m) == null && int.TryParse(m, out _))
                .Select(m => int.Parse(m!)).Distinct().Take(AisStreamClient.MaxStations).ToList();
            _net.FollowStations(unknown);
        }

        private void OnNetPosition(AisStreamPosition p)
        {
            var key = p.Mmsi.ToString("D9", CultureInfo.InvariantCulture);
            if (!_tracks.TryGetValue(key, out var t) || t.IsStation) return;
            t.Place(p.Lat, p.Lon, "Internet");
            if (!string.IsNullOrWhiteSpace(p.Name)) SetShipName(key, p.Name!);
            var e = Calls.FirstOrDefault(c => c.Key == key && !c.HasPosition);
            if (e != null) e.FoundPosition = "📍 " + string.Format(CultureInfo.InvariantCulture, "{0:0.000}°{1}  {2:0.000}°{3}", Math.Abs(p.Lat), p.Lat >= 0 ? "N" : "S", Math.Abs(p.Lon), p.Lon >= 0 ? "E" : "W")
                + "  (" + Loc.T("da Internet (openwaters.io)", "from the Internet (openwaters.io)") + ")";
            Publish();
        }

        private void OnNetStatic(AisStreamStatic st)
        {
            var key = st.Mmsi.ToString("D9", CultureInfo.InvariantCulture);
            if (!_tracks.TryGetValue(key, out var t) || t.IsStation) return;
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(st.Name)) { parts.Add(st.Name!); SetShipName(key, st.Name!); }
            if (st.CallSign is { Length: > 0 }) parts.Add(Loc.T("nominativo ", "call sign ") + st.CallSign);
            if (st.Imo is > 0) parts.Add("IMO " + st.Imo);
            if (st.Destination is { Length: > 0 }) parts.Add(Loc.T("destinazione ", "destination ") + st.Destination);
            if (parts.Count > 0) t.ShipInfo = string.Join("  ·  ", parts);
            Publish();
        }

        private void SetShipName(string key, string name)
        {
            foreach (var e in Calls.Where(c => c.Key == key)) e.ShipName = name;
        }

        public ITrackItem? Selected
        {
            get => _selected;
            set { if (Set(ref _selected, value)) { OnPropertyChanged(nameof(HasSelection)); OnPropertyChanged(nameof(SelectionTitle)); OnPropertyChanged(nameof(SelectionText)); } }
        }

        public bool HasSelection => _selected != null;
        public string SelectionTitle => (_selected as DscTrack)?.MapLabel ?? "";
        public string SelectionText => (_selected as DscTrack)?.DetailText ?? "";

        public DscEntry? SelectedEntry
        {
            get => _selectedEntry;
            set
            {
                if (!Set(ref _selectedEntry, value)) return;
                if (value != null && _tracks.TryGetValue(value.Key, out var t) && t.MapLat is double la && t.MapLon is double lo)
                {
                    Selected = t;
                    CenterRequested?.Invoke(la, lo);
                }
            }
        }

        /// <summary>The user clicked a station on the map: select its latest call in the list.</summary>
        public void Pick(ITrackItem? item)
        {
            Selected = item;
            if (item is DscTrack t)
            {
                var e = Calls.FirstOrDefault(c => c.Key == t.Mmsi);
                if (e != null) { _selectedEntry = e; OnPropertyChanged(nameof(SelectedEntry)); }
            }
        }

        public void Clear()
        {
            Calls.Clear(); _tracks.Clear(); Selected = null; SelectedEntry = null;
            Publish();
        }

        private static bool IsCoastStation(string mmsi) => mmsi.Length == 9 && mmsi.StartsWith("00");

        private DscTrack Track(string mmsi, bool station)
        {
            if (!_tracks.TryGetValue(mmsi, out var t)) _tracks[mmsi] = t = new DscTrack(mmsi, station);
            return t;
        }

        // a ship heard on the local AIS: remember where it is (memory only) and move the DSC ship of the same MMSI; a base station is kept for good
        private void OnAis(AisVessel v)
        {
            if (v.Latitude is not double la || v.Longitude is not double lo) return;
            if (v.Class == AisClass.BaseStation) { CoastStationDb.Shared.Update(v.Mmsi, la, lo, v.Name); return; }
            _aisNow[v.Mmsi] = (la, lo, DateTime.UtcNow);
            if (_aisNow.Count > 3000)
                foreach (var k in _aisNow.Where(p => DateTime.UtcNow - p.Value.At > TimeSpan.FromHours(1)).Select(p => p.Key).ToList()) _aisNow.Remove(k);
            var key = v.Mmsi.ToString("D9", CultureInfo.InvariantCulture);
            if (_tracks.TryGetValue(key, out var t) && !t.IsStation)
            {
                t.Place(la, lo, "AIS");
                Publish();
            }
        }

        private void RefreshStations()
        {
            foreach (var t in _tracks.Values.Where(t => t.IsStation).ToList()) PlaceStation(t);
            Publish();
        }

        private void PlaceStation(DscTrack t)
        {
            if (CoastStationDb.Shared.Get(t.Mmsi) is { } st) { t.StationName ??= st.Name; t.Place(st.Lat, st.Lon, "fixed"); }
        }

        private void Add(DscCall c)
        {
            var entry = new DscEntry(c);
            Calls.Insert(0, entry);
            while (Calls.Count > MaxCalls) Calls.RemoveAt(Calls.Count - 1);

            if (c.Valid && c.From.Length > 0)
            {
                // the coast station the call is from or to, as far as its AIS base station has been heard
                var stationMmsi = IsCoastStation(c.From) ? c.From : IsCoastStation(c.To) ? c.To : null;
                DscTrack? stationTrack = null;
                if (stationMmsi != null)
                {
                    stationTrack = Track(stationMmsi, true);
                    PlaceStation(stationTrack);
                    var name = stationTrack.MapLabel;
                    entry.StationText = stationTrack.MapLat is double sla && stationTrack.MapLon is double slo
                        ? Loc.T("Stazione costiera: ", "Coast station: ") + name + string.Format(CultureInfo.InvariantCulture, " ({0:0.00}, {1:0.00})", sla, slo)
                        : Loc.T("Stazione costiera ", "Coast station ") + stationMmsi + Loc.T(": posizione non ancora nota (serve che il suo AIS sia stato ricevuto)", ": position not known yet (its AIS has to be received first)");
                }

                if (!IsCoastStation(c.From))
                {
                    var ship = Track(c.From, false);
                    ship.Touch(c);
                    if (c.Lat is double la && c.Lon is double lo) ship.Place(la, lo, "DSC");
                    else if (int.TryParse(c.From, out var n) && _aisNow.TryGetValue(n, out var ais) && DateTime.UtcNow - ais.At < TimeSpan.FromMinutes(30))
                    {
                        ship.Place(ais.Lat, ais.Lon, "AIS");
                        entry.FoundPosition = "📍 " + string.Format(CultureInfo.InvariantCulture, "{0:0.000}°{1}  {2:0.000}°{3}", Math.Abs(ais.Lat), ais.Lat >= 0 ? "N" : "S", Math.Abs(ais.Lon), ais.Lon >= 0 ? "E" : "W")
                            + "  (" + Loc.T("dall'AIS ricevuto qui", "from the AIS received here") + ")";
                    }
                    if (stationTrack?.MapLat is double sa && stationTrack.MapLon is double so) ship.Counterpart = (sa, so, stationTrack.MapLabel);
                }
                else stationTrack?.Touch(c);
            }
            Publish();
            UpdateFollow();
        }

        private void Publish()
        {
            Items = _tracks.Values.Where(t => t.MapLat != null).ToList();
            Version++;
            OnPropertyChanged(nameof(Count)); OnPropertyChanged(nameof(NoCalls)); OnPropertyChanged(nameof(NoPosition));
            OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(ListTitle)); OnPropertyChanged(nameof(VhfRangeKm));
        }

        // dev aid: SDRCREW_DSC_DEMO=1 puts made-up calls in the list (screenshots and UI tests), never used in normal operation
        private void LoadDemo()
        {
            DscCall Make(bool distress, string cat, string format, string from, string kind, string country, string to, string nature, string cmd, double? lat, double? lon, int agoMin, string time = "", bool valid = true) => new()
            {
                TimeUtc = DateTime.UtcNow.AddMinutes(-agoMin), IsDistress = distress, Valid = valid, FormatText = format, CategoryText = cat, From = from, FromKind = kind,
                FromCountry = country, To = to, NatureText = nature, CommandText = cmd, Lat = lat, Lon = lon, PositionTime = time,
                PositionText = lat != null && lon != null ? $"{Math.Abs(lat.Value):0.000}°{(lat >= 0 ? "N" : "S")}  {Math.Abs(lon.Value):0.000}°{(lon >= 0 ? "E" : "W")}" : "",
            };
            var all = Loc.T("Tutte le navi", "All ships");
            // a coast station known from its AIS (demo only, nothing is saved), a ship heard on the local AIS, and calls with and without a position
            _aisNow[247123456] = (44.30, 12.60, DateTime.UtcNow);
            var demoStation = Track("002470001", true); demoStation.StationName = "Ravenna Radio"; demoStation.Place(44.42, 12.28, "fixed");
            Add(Make(false, Loc.T("Routine", "Routine"), Loc.T("Chiamata a una stazione", "Individual call"), "247123456", Loc.T("nave", "ship"), "Italy", "002470001", "", Loc.T("Prova (test)", "Test"), null, null, 42));
            Add(Make(false, Loc.T("Sicurezza", "Safety"), Loc.T("Chiamata a tutte le navi", "All ships call"), "002470001", Loc.T("stazione costiera", "coast station"), "Italy", all, "", Loc.T("Telefonia in SSB (J3E)", "SSB telephony (J3E)"), null, null, 31));
            Add(Make(false, Loc.T("Routine", "Routine"), Loc.T("Chiamata a una stazione", "Individual call"), "237654321", Loc.T("nave", "ship"), "Greece", "002370001", "", Loc.T("Aggiornamento di posizione", "Position update"), 37.95, 23.62, 11));
            Add(Make(true, Loc.T("Soccorso", "Distress"), Loc.T("Allarme di soccorso", "Distress alert"), "247555111", Loc.T("nave", "ship"), "Italy", all, Loc.T("Incendio, esplosione", "Fire, explosion"), "", 43.35, 12.95, 3, "10:32 UTC"));
            var vhf = Make(false, Loc.T("Routine", "Routine"), Loc.T("Chiamata a una stazione", "Individual call"), "247999000", Loc.T("nave", "ship"), "Italy", "002470001", "", Loc.T("Prova (test)", "Test"), null, null, 2);
            vhf.IsVhf = true; Add(vhf);
            Add(Make(false, Loc.T("Routine", "Routine"), Loc.T("Chiamata a una stazione", "Individual call"), "215000123", Loc.T("nave", "ship"), "Malta", "002150001", "", Loc.T("Aggiornamento di posizione", "Position update"), 35.9, 14.5, 1, valid: false));
        }
    }
}
