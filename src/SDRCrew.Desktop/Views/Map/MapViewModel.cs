using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Desktop.Views.Adsb;
using SDRCrew.Desktop.Views.Aprs;
using SDRCrew.Desktop.Views.Ais;
using SDRCrew.Desktop.Views.Sonde;
using SDRCrew.Web.Services.Sonde;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Ais;
using SDRCrew.Web.Services.Aprs;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Map
{
    /// <summary>An aircraft (ADS-B) as the shared map draws it.</summary>
    public sealed class MapAircraft : ITrackItem
    {
        private Aircraft _a;
        public MapAircraft(Aircraft a) { _a = a; }
        public void Update(Aircraft a) => _a = a;
        public Aircraft Aircraft => _a;
        public string Title => string.IsNullOrWhiteSpace(_a.Callsign) ? _a.Icao : _a.Callsign!.Trim();

        public double? MapLat => _a.Lat;
        public double? MapLon => _a.Lon;
        public double? MapHeading => _a.TrackDeg;
        public string MapLabel => Title;
        public Color MapColor => AdsbColors.ForAltitude(_a.AltitudeFt);
        public TrackShape MapShape => _a.TrackDeg != null ? TrackShape.Plane : TrackShape.Dot;
        public bool MapStale => DateTime.UtcNow - _a.LastSeenUtc > TimeSpan.FromSeconds(60);
        public IReadOnlyList<(double Lat, double Lon)> MapTrail => _a.Trail.Select(t => (t.Lat, t.Lon)).ToList();
    }

    /// <summary>
    /// The shared map: aircraft (ADS-B), vessels (AIS) and APRS stations on one OpenStreetMap, fed by the three receivers.
    /// Created at start-up so APRS stations heard before the tab is opened are not lost.
    /// </summary>
    public class MapViewModel : ObservableObject
    {
        /// <summary>The one instance, created at start-up by the main window.</summary>
        public static MapViewModel? Shared { get; set; }

        private readonly ModuleManager _manager;
        private readonly Dispatcher _dispatcher;
        private readonly Dictionary<string, MapAircraft> _aircraft = new();
        private readonly Dictionary<int, AisVesselItem> _vessels = new();
        private readonly Dictionary<string, SondeItem> _sondes = new();
        private readonly Dictionary<string, AprsStation> _stations = new(StringComparer.OrdinalIgnoreCase);
        private readonly DispatcherTimer _clock;
        private readonly double? _homeLat, _homeLon;
        private readonly AirPlotHub _hub;
        private int _hubVersion;

        private bool _showAircraft = true, _showShips = true, _showStations = true, _showSondes = true, _showHfdl = true, _showAcarsVdl = true, _showDsc = true, _showTetra = true, _showTrails = true;
        private int _dscVersion, _tetraVersion;
        private bool _showPlaces = true;
        private IReadOnlyList<ITrackItem> _placeItems = Array.Empty<ITrackItem>();
        private PlaceItem? _pinned;
        private (double S, double W, double N, double E, int Z)? _view;
        private string _searchText = "", _placesStatus = "";
        private bool _placesBusy, _searchOpen;
        private SDRCrew.Web.Services.Places.Place? _selectedResult;
        private IReadOnlyList<ITrackItem> _items = Array.Empty<ITrackItem>();
        private int _version;
        private ITrackItem? _selected;
        private bool _dirty = true;

        public MapViewModel(ModuleManager manager, Dispatcher dispatcher)
        {
            _manager = manager;
            _dispatcher = dispatcher;
            var adsb = new SDRCrew.Web.Services.AdsbSettingsStore().Load();
            _homeLat = adsb.ReceiverLat; _homeLon = adsb.ReceiverLon;
            _hub = AirPlotHub.Shared ?? throw new InvalidOperationException("AirPlotHub must be created before the map");

            manager.Adsb.AircraftUpdated += a => _dispatcher.BeginInvoke(() => OnAircraft(a));
            manager.Adsb.AircraftRemoved += icao => _dispatcher.BeginInvoke(() => { if (_aircraft.Remove(icao)) _dirty = true; });
            manager.Ais.VesselUpdated += v => _dispatcher.BeginInvoke(() => OnVessel(v));
            manager.Aprs.PacketReceived += p => _dispatcher.BeginInvoke(() => OnPacket(p));
            manager.Sonde.FrameDecoded += f => _dispatcher.BeginInvoke(() => OnSonde(f));

            FitCommand = new RelayCommand(() => FitRequested?.Invoke());
            MovePlaceCommand = new RelayCommand(() => { if (_selected is PlaceItem) { MovingPlace = true; } });
            CancelMoveCommand = new RelayCommand(() => MovingPlace = false);
            ResetPlaceCommand = new RelayCommand(() => { if (_selected is PlaceItem pi) { SDRCrew.Web.Services.Places.PlaceDb.ClearUserPosition(pi.Place.Code); AfterPlaceMoved(pi.Place.Code); } });
            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(1000), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();
        }

        public event Action? FitRequested;
        public ICommand FitCommand { get; }
        public ICommand MovePlaceCommand { get; }
        public ICommand CancelMoveCommand { get; }
        public ICommand ResetPlaceCommand { get; }
        private bool _movingPlace;
        /// <summary>True while the user is choosing the new position of the selected port: the next click on the map sets it.</summary>
        public bool MovingPlace { get => _movingPlace; set { if (Set(ref _movingPlace, value)) { OnPropertyChanged(nameof(MoveHint)); PickModeChanged?.Invoke(value); } } }
        public event Action<bool>? PickModeChanged;
        public string MoveHint => SDRCrew.Web.Loc.T("Clicca sulla mappa dove si trova davvero il porto.", "Click on the map where the port really is.");
        public bool SelectedIsPlace => _selected is PlaceItem;
        public bool SelectedPlaceMoved => _selected is PlaceItem pi && SDRCrew.Web.Services.Places.PlaceDb.IsMovedByUser(pi.Place.Code);
        public string MovePlaceLabel => SDRCrew.Web.Loc.T("Sposta questo porto", "Move this port");
        public string ResetPlaceLabel => SDRCrew.Web.Loc.T("Ripristina la posizione originale", "Restore the original position");
        public string CancelMoveLabel => SDRCrew.Web.Loc.T("Annulla", "Cancel");

        public void PlacePicked(double lat, double lon)
        {
            if (!_movingPlace || _selected is not PlaceItem pi) { MovingPlace = false; return; }
            SDRCrew.Web.Services.Places.PlaceDb.SetUserPosition(pi.Place.Code, lat, lon);
            MovingPlace = false;
            AfterPlaceMoved(pi.Place.Code);
        }

        private void AfterPlaceMoved(string code)
        {
            RefreshPlaces();
            var moved = SDRCrew.Web.Services.Places.PlaceDb.ByCode(code);
            if (moved != null) { _pinned = new PlaceItem(moved); _selected = _pinned; }
            _dirty = true; Tick();
            OnPropertyChanged(nameof(SelectedIsPlace)); OnPropertyChanged(nameof(SelectedPlaceMoved)); OnPropertyChanged(nameof(SelectionText));
        }

        public IReadOnlyList<ITrackItem> Items { get => _items; private set => Set(ref _items, value); }
        public int Version { get => _version; private set => Set(ref _version, value); }
        public double? ReceiverLat => _homeLat;
        public double? ReceiverLon => _homeLon;

        public bool ShowAircraft { get => _showAircraft; set { if (Set(ref _showAircraft, value)) { _dirty = true; Tick(); } } }
        public bool ShowShips { get => _showShips; set { if (Set(ref _showShips, value)) { _dirty = true; Tick(); } } }
        public bool ShowStations { get => _showStations; set { if (Set(ref _showStations, value)) { _dirty = true; Tick(); } } }
        public bool ShowSondes { get => _showSondes; set { if (Set(ref _showSondes, value)) { _dirty = true; Tick(); } } }
        public bool ShowHfdl { get => _showHfdl; set { if (Set(ref _showHfdl, value)) { _dirty = true; Tick(); } } }
        public bool ShowAcarsVdl { get => _showAcarsVdl; set { if (Set(ref _showAcarsVdl, value)) { _dirty = true; Tick(); } } }
        public bool ShowPlaces { get => _showPlaces; set { if (Set(ref _showPlaces, value)) { RefreshPlaces(); _dirty = true; Tick(); } } }
        public string PlacesText => SDRCrew.Web.Services.Places.PlaceDb.Exists
            ? SDRCrew.Web.Loc.T("Porti", "Ports") + " · " + SDRCrew.Web.Services.Places.PlaceDb.Count.ToString("N0", CultureInfo.CurrentCulture)
            : SDRCrew.Web.Loc.T("Porti · archivio non scaricato", "Ports · archive not downloaded");
        public bool PlacesMissing => !SDRCrew.Web.Services.Places.PlaceDb.Exists;
        public bool PlacesBusy { get => _placesBusy; private set { if (Set(ref _placesBusy, value)) OnPropertyChanged(nameof(CanDownloadPlaces)); } }
        public bool CanDownloadPlaces => !_placesBusy;
        public string PlacesStatus { get => _placesStatus; private set => Set(ref _placesStatus, value); }
        public string DownloadPlacesLabel => PlacesMissing ? SDRCrew.Web.Loc.T("Scarica l'archivio dei porti", "Download the ports archive") : SDRCrew.Web.Loc.T("Aggiorna l'archivio dei porti", "Update the ports archive");
        public string PlacesNotice => SDRCrew.Web.Loc.T("I porti arrivano da banche dati internazionali (World Port Index, anagrafica MIT, OpenStreetMap): la posizione può non essere esattamente nel punto giusto.", "Ports come from international databases (World Port Index, Italian ministry register, OpenStreetMap): a position may not be exactly in the right place.");
        public string PlacesTip => SDRCrew.Web.Loc.T(
            "Porti del World Port Index (NGA), dell'anagrafica del Ministero delle Infrastrutture e di OpenStreetMap, inclusi nel programma: funziona senza Internet. Le posizioni possono non essere esattissime.",
            "Ports from the World Port Index (NGA), the Italian ministry register and OpenStreetMap, built into the program: works without Internet. Positions may not be exact.");
        public string SearchHint => SDRCrew.Web.Loc.T("Cerca un porto o luogo…", "Search a port or place…");
        public System.Collections.ObjectModel.ObservableCollection<SDRCrew.Web.Services.Places.Place> SearchResults { get; } = new();
        public bool SearchOpen { get => _searchOpen; set => Set(ref _searchOpen, value); }
        public string SearchText
        {
            get => _searchText;
            set
            {
                if (!Set(ref _searchText, value ?? "")) return;
                SearchResults.Clear();
                if (_searchText.Trim().Length >= 2 && SDRCrew.Web.Services.Places.PlaceDb.Exists)
                    foreach (var p in SDRCrew.Web.Services.Places.PlaceDb.Search(_searchText, 30)) SearchResults.Add(p);
                SearchOpen = SearchResults.Count > 0;
            }
        }
        public SDRCrew.Web.Services.Places.Place? SelectedResult
        {
            get => _selectedResult;
            set
            {
                if (!Set(ref _selectedResult, value) || value == null) return;
                _pinned = new PlaceItem(value);
                _dirty = true;
                Tick();
                Selected = _pinned;
                SearchOpen = false;
                CenterRequested?.Invoke(value.Lat, value.Lon);
            }
        }
        public event Action<double, double>? CenterRequested;

        public async void DownloadPlaces()
        {
            if (_placesBusy) return;
            PlacesBusy = true; PlacesStatus = SDRCrew.Web.Loc.T("Scarico l'archivio…", "Downloading the archive…");
            try
            {
                var n = await SDRCrew.Web.Services.Places.PlaceDb.UpdateAsync();
                PlacesStatus = string.Format(CultureInfo.CurrentCulture, SDRCrew.Web.Loc.T("{0:N0} luoghi salvati", "{0:N0} places saved"), n);
            }
            catch (Exception ex) { PlacesStatus = SDRCrew.Web.Loc.T("Non riuscito: ", "Failed: ") + ex.Message; }
            finally { PlacesBusy = false; }
            OnPropertyChanged(nameof(PlacesText)); OnPropertyChanged(nameof(PlacesMissing)); OnPropertyChanged(nameof(DownloadPlacesLabel));
            RefreshPlaces(); _dirty = true; Tick();
        }

        /// <summary>The map tells which part of the world is on screen: the ports in view (up to a few hundred) are the layer.</summary>
        public void SetView(double south, double west, double north, double east, int zoom)
        {
            var v = (south, west, north, east, zoom);
            if (_view is { } o && Math.Abs(o.S - south) < 1e-6 && Math.Abs(o.W - west) < 1e-6 && Math.Abs(o.N - north) < 1e-6 && Math.Abs(o.E - east) < 1e-6 && o.Z == zoom) return;
            _view = v;
            RefreshPlaces();
        }

        private void RefreshPlaces()
        {
            if (!_showPlaces || _view is not { } vw || vw.Z < 6 || !SDRCrew.Web.Services.Places.PlaceDb.Exists)
            {
                if (_placeItems.Count > 0) { _placeItems = Array.Empty<ITrackItem>(); _dirty = true; }
                return;
            }
            _placeItems = SDRCrew.Web.Services.Places.PlaceDb.InBox(vw.S, vw.W, vw.N, vw.E, vw.Z >= 9 ? 400 : 150).Select(p => (ITrackItem)new PlaceItem(p)).ToList();
            _dirty = true;
        }

        public bool ShowDsc { get => _showDsc; set { if (Set(ref _showDsc, value)) { _dirty = true; Tick(); } } }
        public bool ShowTetra { get => _showTetra; set { if (Set(ref _showTetra, value)) { _dirty = true; Tick(); } } }
        public string TetraText => $"TETRA · {SDRCrew.Desktop.Views.Tetra.TetraMapHub.Count}";
        public bool ShowTrails { get => _showTrails; set => Set(ref _showTrails, value); }

        public string AircraftText => Layer(Res.Strings.Map_Aircraft, _aircraft.Values.Count(a => a.MapLat != null), _manager.Adsb.IsRunning);
        public string ShipsText => Layer(Res.Strings.Map_Ships, _vessels.Values.Count(v => v.MapLat != null), _manager.Ais.IsRunning);
        public string StationsText => Layer(Res.Strings.Map_Stations, _stations.Values.Count(s => s.HasPosition), _manager.Aprs.IsRunning);
        public string SondesText => Layer(Res.Strings.Map_Sondes, _sondes.Values.Count(x => x.MapLat != null), _manager.Sonde.IsRunning);
        public string HfdlText => Layer("HFDL", _hub.Hfdl.Count, _manager.Hfdl.IsRunning);
        public string AcarsVdlText => Layer("ACARS/VDL2", _hub.Acars.Count + _hub.Vdl.Count, _manager.Acars.IsRunning || _manager.Vdl.IsRunning);
        public string DscText => $"GMDSS DSC · {DscHub.Shared?.Count ?? 0}";
        public bool AircraftLive => _manager.Adsb.IsRunning;
        public bool ShipsLive => _manager.Ais.IsRunning;
        public bool StationsLive => _manager.Aprs.IsRunning;
        public bool NoData => Items.Count == 0;

        private static string Layer(string name, int count, bool running) => $"{name} · {count}{(running ? "" : " · " + Res.Strings.Map_Stopped)}";

        public ITrackItem? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectedIsPlace)); OnPropertyChanged(nameof(SelectedPlaceMoved));
                if (_movingPlace) MovingPlace = false;
                OnPropertyChanged(nameof(SelectionTitle));
                OnPropertyChanged(nameof(SelectionText));
                _ = LoadPhotoAsync(value);
            }
        }

        // ----- photo of the selected aircraft (Planespotters, by ICAO hex; online only, cached on disk) -----
        private ImageSource? _photo; private string _photoCredit = "", _photoLink = ""; private ITrackItem? _photoFor;
        public ImageSource? PhotoSource { get => _photo; private set { if (Set(ref _photo, value)) OnPropertyChanged(nameof(HasPhoto)); } }
        public bool HasPhoto => _photo != null;
        public string PhotoCredit { get => _photoCredit; private set => Set(ref _photoCredit, value); }
        public ICommand OpenPhotoCommand => new RelayCommand(() => { if (_photoLink.StartsWith("https://", StringComparison.Ordinal)) try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_photoLink) { UseShellExecute = true }); } catch { } });

        private static string? HexOf(ITrackItem? item) => item switch
        {
            MapAircraft m => m.Aircraft.Icao,
            PlotAircraft p when p.Key.Length == 6 && p.Key.All(Uri.IsHexDigit) => p.Key,
            _ => null,
        };

        private async System.Threading.Tasks.Task LoadPhotoAsync(ITrackItem? item)
        {
            _photoFor = item; PhotoSource = null; PhotoCredit = ""; _photoLink = "";
            var hex = HexOf(item);
            if (hex == null) return;
            try
            {
                var photo = await AircraftPhotoService.GetAsync(hex);
                if (photo == null || !ReferenceEquals(_photoFor, item)) return;      // another aircraft was clicked meanwhile
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit(); bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bmp.UriSource = new Uri(photo.File); bmp.EndInit(); bmp.Freeze();
                _photoLink = photo.Link;
                PhotoCredit = "📷 " + (photo.Photographer.Length > 0 ? photo.Photographer + " · " : "") + "Planespotters.net";
                PhotoSource = bmp;
            }
            catch { /* no network or no photo: the card simply has none */ }
        }

        public bool HasSelection => _selected != null;

        public string SelectionTitle => _selected switch
        {
            MapAircraft a => a.Title,
            AisVesselItem v => v.Title,
            AprsStation s => s.Name,
            SondeItem so => so.Id,
            PlotAircraft p => p.MapLabel,
            DscTrack d => d.MapLabel,
            SDRCrew.Desktop.Views.Tetra.TetraMapItem te => te.MapLabel,
            PlaceItem pl => pl.Place.Name,
            _ => "",
        };

        public string SelectionText
        {
            get
            {
                var inv = CultureInfo.InvariantCulture;
                var sb = new StringBuilder();
                switch (_selected)
                {
                    case MapAircraft m:
                        var a = m.Aircraft;
                        sb.AppendLine(Res.Strings.Map_KindAircraft);
                        sb.AppendLine($"ICAO {a.Icao}");
                        if (a.AltitudeFt is int ft) sb.AppendLine($"{ft.ToString("N0", inv)} ft · FL{ft / 100:000}");
                        if (a.GroundSpeedKt is double gs) sb.AppendLine($"{gs.ToString("0", inv)} kt{(a.TrackDeg is double tr ? "  " + tr.ToString("0", inv) + "°" : "")}");
                        if (a.Lat is double la && a.Lon is double lo) sb.AppendLine($"{la.ToString("0.0000", inv)}, {lo.ToString("0.0000", inv)}");
                        break;
                    case AisVesselItem v:
                        sb.AppendLine(Res.Strings.Map_KindShip);
                        sb.AppendLine(v.SubTitle);
                        sb.AppendLine($"MMSI {v.Mmsi}");
                        if (v.MotionText.Length > 0) sb.AppendLine(v.MotionText);
                        if (v.DistanceText.Length > 0) sb.AppendLine(v.DistanceText);
                        break;
                    case SondeItem so:
                        sb.AppendLine(Res.Strings.Map_KindSonde);
                        sb.AppendLine(so.DetailText);
                        break;
                    case SDRCrew.Desktop.Views.Tetra.TetraMapItem tt:
                        sb.AppendLine("TETRA");
                        sb.AppendLine(tt.Title);
                        sb.AppendLine(tt.Details);
                        break;
                    case PlotAircraft pa:
                        sb.AppendLine(SDRCrew.Web.Loc.T("Aereo (" + pa.Source + ")", "Aircraft (" + pa.Source + ")"));
                        sb.AppendLine(pa.DetailText);
                        break;
                    case PlaceItem pi:
                        sb.AppendLine(SDRCrew.Web.Loc.T("Porto o luogo", "Port or place"));
                        sb.AppendLine(pi.DetailText);
                        break;
                    case DscTrack dt:
                        sb.AppendLine(SDRCrew.Web.Loc.T("Chiamata GMDSS DSC", "GMDSS DSC call"));
                        sb.AppendLine(dt.DetailText);
                        break;
                    case AprsStation s:
                        sb.AppendLine(Res.Strings.Map_KindStation);
                        if (s.SymbolName.Length > 0) sb.AppendLine(s.SymbolName);
                        if (s.HasPosition) sb.AppendLine(s.PositionText);
                        if (s.Details.Length > 0) sb.AppendLine(s.Details);
                        break;
                }
                return sb.ToString().TrimEnd();
            }
        }

        private void OnAircraft(Aircraft a)
        {
            if (_aircraft.TryGetValue(a.Icao, out var m)) m.Update(a); else _aircraft[a.Icao] = new MapAircraft(a);
            _dirty = true;
        }

        private void OnVessel(AisVessel v)
        {
            if (_vessels.TryGetValue(v.Mmsi, out var item)) item.Update(v); else _vessels[v.Mmsi] = new AisVesselItem(v, _homeLat, _homeLon);
            _dirty = true;
        }

        private void OnSonde(SondeFrame f)
        {
            if (!_sondes.TryGetValue(f.Id, out var item)) _sondes[f.Id] = item = new SondeItem(f.Id);
            item.Apply(f);
            _dirty = true;
        }

        private void OnPacket(AprsPacket p)
        {
            var kind = AprsViewModel.KindText(p.Kind);
            var details = AprsViewModel.DetailsOf(p);
            var isObject = p.Kind is AprsKind.Object or AprsKind.Item && !string.Equals(p.Name, p.Source, StringComparison.OrdinalIgnoreCase);
            Touch(p.Source, false, p, kind, isObject ? "" : details, !isObject);
            if (isObject) Touch(p.Name, true, p, kind, details, true);
            _dirty = true;
        }

        private void Touch(string name, bool isObject, AprsPacket p, string kind, string details, bool usePosition)
        {
            if (!_stations.TryGetValue(name, out var st)) _stations[name] = st = new AprsStation(name, isObject);
            st.Apply(p, kind, details, usePosition, weakDetails: p.Kind == AprsKind.Message);
        }

        private void Tick()
        {
            // aircraft that stopped being heard drop off the engine's list; keep the map in step even without a removal event
            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(5);
            foreach (var key in _aircraft.Where(k => k.Value.Aircraft.LastSeenUtc < cutoff).Select(k => k.Key).ToList()) { _aircraft.Remove(key); _dirty = true; }

            var hubVersion = _hub.Acars.Version + _hub.Vdl.Version + _hub.Hfdl.Version;
            if (hubVersion != _hubVersion) { _hubVersion = hubVersion; _dirty = true; }
            var dscVersion = DscHub.Shared?.Version ?? 0;
            if (dscVersion != _dscVersion) { _dscVersion = dscVersion; _dirty = true; }
            var tetraVersion = SDRCrew.Desktop.Views.Tetra.TetraMapHub.Version;
            if (tetraVersion != _tetraVersion) { _tetraVersion = tetraVersion; _dirty = true; }

            if (_dirty)
            {
                _dirty = false;
                var list = new List<ITrackItem>();
                if (_showAircraft) list.AddRange(_aircraft.Values.Where(a => a.MapLat != null));
                if (_showShips) list.AddRange(_vessels.Values.Where(v => v.MapLat != null));
                if (_showStations) list.AddRange(_stations.Values.Where(s => s.HasPosition));
                if (_showSondes) list.AddRange(_sondes.Values.Where(x => x.MapLat != null));
                if (_showHfdl) list.AddRange(_hub.Hfdl.Items);
                if (_showAcarsVdl) { list.AddRange(_hub.Acars.Items); list.AddRange(_hub.Vdl.Items); }
                if (_showDsc && DscHub.Shared is { } dsc) list.AddRange(dsc.Items);
                if (_showTetra) list.AddRange(SDRCrew.Desktop.Views.Tetra.TetraMapHub.Items);
                if (_showPlaces) list.AddRange(_placeItems.Where(p => _pinned == null || ((PlaceItem)p).Place.Code != _pinned.Place.Code));
                if (_pinned != null) list.Add(_pinned);
                Items = list;
                Version++;
                OnPropertyChanged(nameof(NoData));
                if (_selected != null && !list.Contains(_selected)) Selected = null;
                else OnPropertyChanged(nameof(SelectionText));
            }
            OnPropertyChanged(nameof(AircraftText)); OnPropertyChanged(nameof(ShipsText)); OnPropertyChanged(nameof(StationsText)); OnPropertyChanged(nameof(SondesText)); OnPropertyChanged(nameof(HfdlText)); OnPropertyChanged(nameof(AcarsVdlText)); OnPropertyChanged(nameof(DscText)); OnPropertyChanged(nameof(TetraText));
            OnPropertyChanged(nameof(AircraftLive)); OnPropertyChanged(nameof(ShipsLive)); OnPropertyChanged(nameof(StationsLive));
        }

        // ----- demo (dev aid) -----
        public void LoadDemo()
        {
            OnAircraft(new Aircraft { Icao = "4840D6", Callsign = "KLM1234", Lat = 45.62, Lon = 9.30, AltitudeFt = 36000, GroundSpeedKt = 450, TrackDeg = 120, LastSeenUtc = DateTime.UtcNow });
            OnAircraft(new Aircraft { Icao = "3C6525", Callsign = "DLH5BK", Lat = 45.40, Lon = 8.90, AltitudeFt = 9000, GroundSpeedKt = 280, TrackDeg = 300, LastSeenUtc = DateTime.UtcNow });
            OnVessel(new AisVessel { Mmsi = 247123456, Name = "DEMO FERRY", Class = AisClass.ClassA, Latitude = 45.69, Longitude = 9.27, SpeedKnots = 11, CourseDeg = 200, LastSeen = DateTime.Now, LastPositionAt = DateTime.Now });
            var frame = new Ax25Frame
            {
                Source = "IZ2XYZ", Destination = "APRS", Digipeaters = new List<string>(),
                Info = System.Text.Encoding.Latin1.GetBytes("!4541.00N/00916.00E-Demo QTH"),
            };
            var pkt = AprsParser.Parse(frame, DateTime.Now);
            OnPacket(pkt);
            OnSonde(new SondeFrame { Type = "RS41-SG", Id = "K1930308", Frame = 1, TimeUtc = DateTime.UtcNow, Latitude = 45.05, Longitude = 10.55, AltitudeM = 18400, VelH = 11, VelV = 5.2, FrequencyMHz = 403.0 });
            _dirty = true;
            Tick();
        }
    }
}
