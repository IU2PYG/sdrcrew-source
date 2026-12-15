using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Collections;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Sonde;
using System.Media;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Sonde
{
    /// <summary>A radiosonde heard (updated with every frame); also what the shared map draws.</summary>
    public class SondeItem : ObservableObject, ITrackItem
    {
        private readonly List<(double Lat, double Lon)> _trail = new();
        public SondeItem(string id) { Id = id; }

        public string Id { get; }
        public SondeFrame? Last { get; private set; }
        public int Count { get; private set; }
        public DateTime LastHeard { get; private set; }

        public string Type => Last?.Type ?? "";
        public string TimeText => LastHeard.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string AltitudeText => Last?.AltitudeM is double a ? (a / 1000).ToString("0.00", CultureInfo.InvariantCulture) + " km" : "";
        public string SpeedText => Last?.VelH is double v ? (v * 3.6).ToString("0", CultureInfo.InvariantCulture) + " km/h" : "";
        public string ClimbText => Last?.VelV is double c ? (c >= 0 ? "↑ " : "↓ ") + Math.Abs(c).ToString("0.0", CultureInfo.InvariantCulture) + " m/s" : "";
        public string PositionText => Last is { HasPosition: true } f ? $"{f.Latitude!.Value.ToString("0.0000", CultureInfo.InvariantCulture)}, {f.Longitude!.Value.ToString("0.0000", CultureInfo.InvariantCulture)}" : "—";
        public bool Falling => Last?.VelV is double c && c < -2 && (Last.AltitudeM ?? 99999) < 30000;

        /// <summary>The receiver's position (set by the view model) for the distances in the landing text.</summary>
        public static (double Lat, double Lon)? Home { get; set; }
        /// <summary>Height of the receiver above sea level, for the elevation angle (the locator gives no height: 0).</summary>
        public static double HomeAlt { get; set; }

        /// <summary>Every packet received from this sonde (up to 20000): what the charts and the exports use.</summary>
        public List<SondeFrame> History { get; } = new();

        /// <summary>Where the sonde is seen from the receiver, or null without a position or without the receiver's locator.</summary>
        public SondeFinderResult? Finder => Home is { } h && Last is { HasPosition: true } f
            ? SondeFinder.Compute(h.Lat, h.Lon, HomeAlt, f.Latitude!.Value, f.Longitude!.Value, f.AltitudeM ?? 0) : null;

        /// <summary>When it was launched, from its average climb since the first packet we heard (only while it is going up).</summary>
        public DateTime? LaunchEstimateUtc
        {
            get
            {
                var first = History.FirstOrDefault(x => x.AltitudeM.HasValue); var last = History.LastOrDefault(x => x.AltitudeM.HasValue);
                if (first == null || last == null || Last?.VelV is not double vv || vv < 1.5) return null;
                var dt = (last.TimeUtc - first.TimeUtc).TotalSeconds;
                if (dt < 30 || last.AltitudeM <= first.AltitudeM) return null;
                var rate = (last.AltitudeM!.Value - first.AltitudeM!.Value) / dt;
                if (rate < 1.5) return null;
                return first.TimeUtc.AddSeconds(-first.AltitudeM!.Value / rate);
            }
        }        public SondeLandingEstimate? Landing { get; private set; }

        /// <summary>"Estimated landing: in about 18 min (around 12:45) · 45.1234, 10.5678 · 34 km from you, bearing 120°".</summary>
        public static string DescribeLanding(SondeLandingEstimate e)
        {
            var inv = CultureInfo.InvariantCulture;
            var from = "";
            if (Home is { } h)
            {
                var (km, br) = SondeHubClient.DistanceBearing(h.Lat, h.Lon, e.Lat, e.Lon);
                from = string.Format(inv, Res.Strings.Sonde_LandingFromYou, km.ToString("0", inv), br.ToString("0", inv));
            }
            return string.Format(inv, Res.Strings.Sonde_LandingLine, Math.Max(1, e.Seconds / 60).ToString("0", inv), DateTime.Now.AddSeconds(e.Seconds).ToString("HH:mm", inv),
                e.Lat.ToString("0.0000", inv) + ", " + e.Lon.ToString("0.0000", inv), from);
        }

        public void Apply(SondeFrame f)
        {
            Last = f; Count++; LastHeard = DateTime.Now;
            History.Add(f); if (History.Count > 20000) History.RemoveRange(0, 1000);
            Landing = f.HasPosition ? SondeLanding.Estimate(f.Latitude!.Value, f.Longitude!.Value, f.AltitudeM, f.VelV, f.VelH, f.Heading) : null;
            if (f.HasPosition)
            {
                var last = _trail.Count > 0 ? _trail[^1] : default;
                if (_trail.Count == 0 || Math.Abs(last.Lat - f.Latitude!.Value) > 1e-5 || Math.Abs(last.Lon - f.Longitude!.Value) > 1e-5)
                {
                    _trail.Add((f.Latitude!.Value, f.Longitude!.Value));
                    if (_trail.Count > 600) _trail.RemoveAt(0);
                }
            }
            OnPropertyChanged(string.Empty);
        }

        // ----- map -----
        public double? MapLat => Last is { HasPosition: true } f ? f.Latitude : null;
        public double? MapLon => Last is { HasPosition: true } f ? f.Longitude : null;
        public double? MapHeading => null;
        public string MapLabel => $"{Id} · {AltitudeText}";
        public Color MapColor => Falling ? Color.FromRgb(0xef, 0x44, 0x44) : Color.FromRgb(0xe8, 0x79, 0xf9);
        public TrackShape MapShape => TrackShape.Diamond;
        public bool MapStale => DateTime.Now - LastHeard > TimeSpan.FromMinutes(5);
        public IReadOnlyList<(double Lat, double Lon)> MapTrail => _trail;

        /// <summary>The card on the map: the same facts as the detail text of the side panel, one row each.</summary>
        public IReadOnlyList<(string Label, string Value)>? MapInfo
        {
            get
            {
                if (Last == null) return null;
                var f = Last; var inv = CultureInfo.InvariantCulture; var r = new List<(string, string)>();
                r.Add((Res.Strings.Sonde_Type, $"{f.Type} · {f.FrequencyMHz.ToString("0.000", inv)} MHz"));
                r.Add((Loc.T("Ascoltata", "Heard"), $"{LastHeard.ToString("HH:mm:ss", inv)} · {Count} {Loc.T("pacchetti", "packets")}"));
                if (f.HasPosition) r.Add((Res.Strings.Aprs_Position, PositionText));
                if (f.AltitudeM is double a) r.Add((Res.Strings.Aprs_Altitude, a.ToString("N0", inv) + " m"));
                if (f.VelH is double vh) r.Add((Res.Strings.Aprs_Speed, (vh * 3.6).ToString("0", inv) + " km/h" + (f.Heading is double hd ? " · " + hd.ToString("0", inv) + "°" : "")));
                if (f.VelV is double vv) r.Add((Res.Strings.Sonde_Climb, (vv >= 0 ? "↑ " : "↓ ") + Math.Abs(vv).ToString("0.0", inv) + " m/s"));
                if (f.TempC is double t) r.Add((Res.Strings.Sonde_Temperature, t.ToString("0.0", inv) + " °C"));
                if (f.Humidity is double hu) r.Add((Loc.T("Umidità", "Humidity"), hu.ToString("0.#", inv) + " %"));
                if (f.PressureHpa is double pr) r.Add((Loc.T("Pressione", "Pressure"), pr.ToString("0.#", inv) + " hPa"));
                if (f.Battery is double b && b > 0 && b < 20) r.Add((Res.Strings.Sonde_Battery, b.ToString("0.0", inv) + " V"));
                if (f.Sats is int sats) r.Add((Res.Strings.Sonde_Satellites, sats.ToString(inv)));
                if (Finder is { } fd) r.Add((Loc.T("Da te", "From you"), $"{fd.DistanceKm:0.0} km · {fd.BearingDeg:0}° · {Loc.T("elev.", "elev.")} {fd.ElevationDeg:0.0}°"));
                if (Landing is { } l) r.Add((Loc.T("Atterraggio", "Landing"), DescribeLanding(l)));
                return r;
            }
        }

        public string DetailText
        {
            get
            {
                if (Last == null) return "";
                var f = Last; var inv = CultureInfo.InvariantCulture;
                var sb = new StringBuilder();
                sb.AppendLine($"{Res.Strings.Sonde_Type}: {f.Type}   ID: {f.Id}");
                sb.AppendLine($"{Res.Strings.Acars_Time}: {f.TimeUtc.ToString("dd/MM/yyyy HH:mm:ss", inv)} UTC   {Res.Strings.Sonde_Frame}: {f.Frame}   {f.FrequencyMHz.ToString("0.000", inv)} MHz");
                if (f.HasPosition) sb.AppendLine($"{Res.Strings.Aprs_Position}: {PositionText}");
                if (f.AltitudeM is double a) sb.AppendLine($"{Res.Strings.Aprs_Altitude}: {a.ToString("N0", inv)} m");
                if (f.VelH is double vh) sb.AppendLine($"{Res.Strings.Aprs_Speed}: {(vh * 3.6).ToString("0.0", inv)} km/h{(f.Heading is double h ? " · " + h.ToString("0", inv) + "°" : "")}");
                if (f.VelV is double vv) sb.AppendLine($"{Res.Strings.Sonde_Climb}: {vv.ToString("0.0", inv)} m/s");
                if (f.Sats is int sats) sb.AppendLine($"{Res.Strings.Sonde_Satellites}: {sats}");
                if (f.Battery is double b && b > 0 && b < 20) sb.AppendLine($"{Res.Strings.Sonde_Battery}: {b.ToString("0.0", inv)} V");
                if (f.TempC is double t) sb.AppendLine($"{Res.Strings.Sonde_Temperature}: {t.ToString("0.0", inv)} °C");
                if (f.Humidity is double hu) sb.AppendLine($"{Loc.T("Umidità", "Humidity")}: {hu.ToString("0.#", inv)} %");
                if (f.PressureHpa is double pr) sb.AppendLine($"{Loc.T("Pressione", "Pressure")}: {pr.ToString("0.#", inv)} hPa");
                if (f.BurstKillSeconds is int bk) sb.AppendLine($"{Loc.T("Timer di distacco del pallone", "Balloon cut-down timer")}: {TimeSpan.FromSeconds(bk):h\\:mm\\:ss}");
                if (LaunchEstimateUtc is DateTime ls) sb.AppendLine($"{Loc.T("Lancio stimato", "Estimated launch")}: {ls.ToString("HH:mm", inv)} UTC ({Loc.T("dalla salita media", "from the average climb")})");
                if (Finder is { } fd) sb.AppendLine(Loc.T($"Da te: {fd.DistanceKm:0.0} km · direzione {fd.BearingDeg:0}° · elevazione {fd.ElevationDeg:0.0}° · distanza obliqua {fd.SlantKm:0.0} km",
                                                          $"From you: {fd.DistanceKm:0.0} km · bearing {fd.BearingDeg:0}° · elevation {fd.ElevationDeg:0.0}° · slant range {fd.SlantKm:0.0} km"));
                if (Landing is { } l) { sb.AppendLine(DescribeLanding(l)); sb.AppendLine(Res.Strings.Sonde_LandingRough); }
                return sb.ToString().TrimEnd();
            }
        }
    }

    /// <summary>A sonde in flight near the receiver, from SondeHub (heard by somebody, not necessarily by us).</summary>
    public class OnlineSondeItem : ObservableObject, ITrackItem
    {
        public OnlineSondeItem(OnlineSonde s, double km, double bearing, bool heard)
        {
            Sonde = s; Heard = heard;
            var inv = CultureInfo.InvariantCulture;
            DistanceText = km.ToString("0", inv) + " km · " + bearing.ToString("0", inv) + "°";
            AltitudeText = s.AltitudeM is double a ? (a / 1000).ToString("0.0", inv) + " km" : "";
            ClimbText = s.VelV is double c ? (c >= 0 ? "↑ " : "↓ ") + Math.Abs(c).ToString("0.0", inv) + " m/s" : "";
            FrequencyText = s.FrequencyMHz is double f ? f.ToString("0.000", inv) + " MHz" : "";
            Falling = s.VelV is double v && v < -2;
            Landing = SondeLanding.Estimate(s.Lat, s.Lon, s.AltitudeM, s.VelV, s.VelH, s.Heading);
            if (Landing is { } l) LandingText = string.Format(inv, Res.Strings.Sonde_LandingShort, Math.Max(1, l.Seconds / 60).ToString("0", inv));
        }
        public SondeLandingEstimate? Landing { get; }
        public string LandingText { get; } = "";

        // ----- map -----
        public double? MapLat => Sonde.Lat;
        public double? MapLon => Sonde.Lon;
        public double? MapHeading => null;
        public string MapLabel => $"{Id} · {AltitudeText}";
        public Color MapColor => Falling ? Color.FromRgb(0xef, 0x44, 0x44) : Color.FromRgb(0x38, 0xbd, 0xf8);
        public TrackShape MapShape => TrackShape.Diamond;
        public bool MapStale => DateTime.UtcNow - Sonde.TimeUtc > TimeSpan.FromMinutes(10);
        public IReadOnlyList<(double Lat, double Lon)> MapTrail { get; } = Array.Empty<(double, double)>();

        /// <summary>The card on the map for a sonde that somebody else heard (SondeHub).</summary>
        public IReadOnlyList<(string Label, string Value)>? MapInfo
        {
            get
            {
                var inv = CultureInfo.InvariantCulture; var s = Sonde;
                var r = new List<(string, string)> { (Res.Strings.Sonde_Type, s.Type + (FrequencyText.Length > 0 ? " · " + FrequencyText : "")), (Loc.T("Fonte", "Source"), "SondeHub" + (Heard ? " · " + HeardText : "")) };
                r.Add((Res.Strings.Aprs_Position, s.Lat.ToString("0.0000", inv) + ", " + s.Lon.ToString("0.0000", inv)));
                if (s.AltitudeM is double a) r.Add((Res.Strings.Aprs_Altitude, a.ToString("N0", inv) + " m"));
                if (s.VelH is double vh) r.Add((Res.Strings.Aprs_Speed, (vh * 3.6).ToString("0", inv) + " km/h" + (s.Heading is double hd ? " · " + hd.ToString("0", inv) + "°" : "")));
                if (ClimbText.Length > 0) r.Add((Res.Strings.Sonde_Climb, ClimbText));
                r.Add((Loc.T("Da te", "From you"), DistanceText));
                r.Add((Loc.T("Dati del", "Data of"), s.TimeUtc.ToString("dd/MM HH:mm:ss", inv) + " UTC"));
                if (LandingText.Length > 0) r.Add((Loc.T("Atterraggio", "Landing"), LandingText));
                return r;
            }
        }
        public OnlineSonde Sonde { get; }
        public bool Heard { get; }
        public string Id => Sonde.Id;
        public string Type => Sonde.Type;
        public string DistanceText { get; }
        public string AltitudeText { get; }
        public string ClimbText { get; }
        public string FrequencyText { get; }
        public bool Falling { get; }
        public bool CanListen => Sonde.FrequencyMHz is >= 399 and <= 407;
        public string HeardText => Heard ? Res.Strings.Sonde_OnlineHeard : "";
    }

    public partial class SondeViewModel : ObservableObject
    {
        private readonly ModuleManager _manager;
        private readonly SondeEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly SondeSettings _settings;
        private readonly DispatcherTimer _clock;

        private DeviceInfo? _selectedDevice;
        private SondeItem? _selected;
        private string _frequencyText, _ppmText;
        private int _gainIndex;
        private bool _wasRunning;
        private double _level;
        private int _frameTotal;
        private readonly DispatcherTimer _onlineTimer;
        private bool _onlineBusy;
        private string _onlineStatus = "";
        private int _plotVersion;
        private bool _plotDirty;
        private string _alertText = "";
        private readonly HashSet<string> _alerted = new();
        private double? _homeLat, _homeLon;

        public SondeViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Sonde;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _settings = _engine.SettingsStore.Load();
            _frequencyText = _settings.FrequencyMHz.ToString("0.000", CultureInfo.InvariantCulture);
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_settings.GainTenthsDb);

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => { _scheduleSuppressUntil = DateTime.UtcNow.AddHours(3); _startedBySchedule = false; _manager.StopSonde(); }, () => _engine.IsRunning);
            ClearCommand = new RelayCommand(() => { Sondes.Clear(); _byId.Clear(); Selected = null; OnPropertyChanged(nameof(NoSondes)); });

            LoadHome();
            DismissAlertCommand = new RelayCommand(() => AlertText = "");
            MapItems = new LiveList(() => Sondes.Cast<ITrackItem>().Concat(Online.Where(o => !o.Heard)));
            RefreshOnlineCommand = new RelayCommand(() => _ = RefreshOnlineAsync(true), () => UseSondeHub);
            ListenCommand = new RelayCommand(p => _ = ListenAsync(p as OnlineSondeItem));
            _onlineTimer = new DispatcherTimer(TimeSpan.FromSeconds(SondeHubClient.MinIntervalSeconds + 30), DispatcherPriority.Background, (_, __) => _ = RefreshOnlineAsync(), dispatcher);
            if (_settings.UseSondeHub) { _onlineTimer.Start(); _ = RefreshOnlineAsync(); }

            _wasRunning = _engine.IsRunning;
            _engine.FrameDecoded += f => _dispatcher.BeginInvoke(() => OnFrame(f));
            _engine.StatusChanged += () => _dispatcher.BeginInvoke(OnStatusChanged);

            _ = LoadDevicesAsync();
            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, __) =>
            {
                AudioLevel = _engine.IsRunning ? _engine.AudioLevel : 0;
                if (_wasRunning && !_engine.IsRunning) OnStatusChanged();
                if (_engine.IsRunning) { OnPropertyChanged(nameof(ScanText)); OnPropertyChanged(nameof(HasScanText)); }
                if (_plotDirty) { _plotDirty = false; PlotVersion++; }
                if (_graphDirty) { _graphDirty = false; GraphVersion++; OnPropertyChanged(nameof(SelectedBearing)); OnPropertyChanged(nameof(HasBearing)); }
                if (_selected != null) OnPropertyChanged(nameof(SelectionText));
            }, dispatcher);
            _clock.Start();
            InitExtras();
        }

        private readonly Dictionary<string, SondeItem> _byId = new();
        public ObservableCollection<SondeItem> Sondes { get; } = new();
        public ObservableCollection<DeviceInfo> Devices { get; } = new();

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ClearCommand { get; }
        public ICommand RefreshOnlineCommand { get; }
        public ICommand DismissAlertCommand { get; }

        // ----- map and descent alert -----
        public IEnumerable MapItems { get; }
        public int PlotVersion { get => _plotVersion; private set => Set(ref _plotVersion, value); }
        public double? ReceiverLat => _homeLat;
        public double? ReceiverLon => _homeLon;
        public string AlertText { get => _alertText; private set { if (Set(ref _alertText, value)) OnPropertyChanged(nameof(HasAlert)); } }
        public bool HasAlert => _alertText.Length > 0;
        public bool DescentAlert
        {
            get => _settings.DescentAlert;
            set { if (_settings.DescentAlert == value) return; _settings.DescentAlert = value; OnPropertyChanged(); Save(); }
        }

        private void LoadHome()
        {
            if ((DateTime.UtcNow - _gpsFixAt).TotalSeconds < 30) return;                 // a GPS fix is better than the locator
            var loc = new AdsbSettingsStore().Load().ReceiverLocator ?? "";
            if (MaidenheadLocator.TryParse(loc, out var la, out var lo)) { _homeLat = la; _homeLon = lo; SondeItem.Home = (la, lo); }
            else { _homeLat = _homeLon = null; SondeItem.Home = null; }
            OnPropertyChanged(nameof(ReceiverLat)); OnPropertyChanged(nameof(ReceiverLon));
        }

        /// <summary>A sonde that comes down and should land within 150 km: one warning (and a sound) per serial number and session.</summary>
        private void CheckDescent(string id, SondeLandingEstimate? est)
        {
            if (est == null || !_settings.DescentAlert || _homeLat is not double hl || _homeLon is not double ho) return;
            var (km, br) = SondeHubClient.DistanceBearing(hl, ho, est.Lat, est.Lon);
            if (km > 150 || !_alerted.Add(id)) return;
            var inv = CultureInfo.InvariantCulture;
            AlertText = string.Format(inv, Res.Strings.Sonde_AlertText, id, Math.Max(1, est.Seconds / 60).ToString("0", inv), km.ToString("0", inv), br.ToString("0", inv));
            try { SystemSounds.Asterisk.Play(); } catch { }
            SDRCrew.Web.Services.Events.EventHub.Publish("sonde/descent", id + " " + Loc.T("in discesa", "coming down"), AlertText,
                new System.Text.Json.Nodes.JsonObject { ["serial"] = id, ["landing_lat"] = est.Lat, ["landing_lon"] = est.Lon, ["minutes"] = Math.Round(est.Seconds / 60, 1), ["km_from_you"] = Math.Round(km, 1), ["bearing"] = Math.Round(br, 0) });
        }

        private sealed class LiveList : IEnumerable
        {
            private readonly Func<IEnumerable<ITrackItem>> _make;
            public LiveList(Func<IEnumerable<ITrackItem>> make) { _make = make; }
            public IEnumerator GetEnumerator() => _make().ToList().GetEnumerator();
        }
        public ICommand ListenCommand { get; }

        // ----- sondes in flight near the receiver, from SondeHub -----
        public ObservableCollection<OnlineSondeItem> Online { get; } = new();
        public bool UseSondeHub
        {
            get => _settings.UseSondeHub;
            set
            {
                if (_settings.UseSondeHub == value) return;
                _settings.UseSondeHub = value; Save();
                OnPropertyChanged(); OnPropertyChanged(nameof(OnlineVisible));
                if (value) { _onlineTimer.Start(); _ = RefreshOnlineAsync(); }
                else { _onlineTimer.Stop(); Online.Clear(); OnlineStatus = ""; }
                CommandManager.InvalidateRequerySuggested();
            }
        }
        public bool OnlineVisible => _settings.UseSondeHub;
        public string OnlineStatus { get => _onlineStatus; private set { if (Set(ref _onlineStatus, value)) OnPropertyChanged(nameof(HasOnlineStatus)); } }
        public bool HasOnlineStatus => _onlineStatus.Length > 0;

        /// <param name="manual">The user pressed Update: say how it went in a message box (the automatic refresh stays silent).</param>
        private async System.Threading.Tasks.Task RefreshOnlineAsync(bool manual = false)
        {
            if (_onlineBusy || !_settings.UseSondeHub) return;
            _onlineBusy = true;
            try
            {
                var loc = new AdsbSettingsStore().Load().ReceiverLocator ?? "";
                if (!MaidenheadLocator.TryParse(loc, out var lat, out var lon)) { OnlineStatus = Res.Strings.Sonde_OnlineNeedLocator; if (manual) Notify(Res.Strings.Sonde_OnlineNeedLocator, MessageBoxImage.Warning); return; }
                LoadHome();
                var list = await SondeHubClient.FetchAsync(lat, lon, 600, 900);
                var items = list.Select(s => { var (km, br) = SondeHubClient.DistanceBearing(lat, lon, s.Lat, s.Lon); return (s, km, br); })
                    .Where(x => x.km <= 600).OrderBy(x => x.km).Take(40)
                    .Select(x => new OnlineSondeItem(x.s, x.km, x.br, _byId.ContainsKey(x.s.Id))).ToList();
                Online.Clear(); foreach (var i in items) { Online.Add(i); CheckDescent(i.Id, i.Landing); }
                _plotDirty = true;
                OnlineStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Sonde_OnlineStatus, items.Count, DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture));
                if (manual) Notify(string.Format(CultureInfo.InvariantCulture, Res.Strings.Sonde_RefreshDone, items.Count), MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                OnlineStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Sonde_OnlineError, ex.Message);
                if (manual) Notify(string.Format(CultureInfo.InvariantCulture, Res.Strings.Sonde_RefreshFailed, ex.Message), MessageBoxImage.Warning);
            }
            finally { _onlineBusy = false; }
        }

        private static void Notify(string text, MessageBoxImage icon) => AppMessageBox.Show(Application.Current?.MainWindow, text, "Radiosonde", MessageBoxButton.OK, icon);

        private async System.Threading.Tasks.Task ListenAsync(OnlineSondeItem? it)
        {
            if (it?.Sonde.FrequencyMHz is not double f || f < 399 || f > 407) return;
            if (_engine.IsRunning) _manager.StopSonde();
            AutoScan = false;
            FrequencyText = f.ToString("0.000", CultureInfo.InvariantCulture);
            await StartAsync();
        }

        public bool IsLive => _engine.IsRunning;
        public string StatusLabel => _engine.IsRunning ? Res.Strings.Common_ReceptionActive
            : _engine.LastError != null ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, _engine.LastError) : Res.Strings.Common_NotStarted;
        public double AudioLevel { get => _level; private set => Set(ref _level, value); }
        public int SondeCount => Sondes.Count;
        public int FrameCount => _frameTotal;
        public bool NoSondes => Sondes.Count == 0;

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _settings.DeviceIndex = value.Index; Save(); } }
        }

        public string FrequencyText
        {
            get => _frequencyText;
            set
            {
                if (!Set(ref _frequencyText, value ?? "")) return;
                if (double.TryParse(_frequencyText.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) && mhz is >= 399 and <= 407)
                { _settings.FrequencyMHz = mhz; Save(); }
            }
        }

        public bool TunerAgc
        {
            get => _settings.GainAuto;
            set
            {
                if (_settings.GainAuto == value) return;
                _settings.GainAuto = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GainEnabled));
                Save();
            }
        }

        public bool GainEnabled => !TunerAgc;

        public bool AutoScan
        {
            get => _settings.AutoScan;
            set
            {
                if (_settings.AutoScan == value) return;
                _settings.AutoScan = value;
                OnPropertyChanged(); OnPropertyChanged(nameof(FrequencyEnabled));
                Save();
            }
        }

        public bool FrequencyEnabled => !IsLive && !_settings.AutoScan;
        /// <summary>What the search is doing now, or the frequency being listened to.</summary>
        public string ScanText => !_engine.IsRunning ? ""
            : _engine.ScanText.Length > 0 ? _engine.ScanText
            : string.Format(CultureInfo.InvariantCulture, Res.Strings.Sonde_NowOn, _engine.CurrentMHz.ToString("0.000", CultureInfo.InvariantCulture));
        public bool HasScanText => ScanText.Length > 0;
        public int GainMax => SpectrumEngine.TunerGainStepsTenthsDb.Length - 1;

        public int GainIndex
        {
            get => _gainIndex;
            set
            {
                if (!Set(ref _gainIndex, Math.Clamp(value, 0, GainMax))) return;
                _settings.GainTenthsDb = SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex];
                OnPropertyChanged(nameof(GainLabel));
                Save();
            }
        }

        public string GainLabel => (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";

        public bool RtlAgc
        {
            get => _settings.RtlAgc;
            set { if (_settings.RtlAgc != value) { _settings.RtlAgc = value; OnPropertyChanged(); Save(); } }
        }

        private static int NearestGainIndex(int tenths)
        {
            var steps = SpectrumEngine.TunerGainStepsTenthsDb;
            var best = 0; var bestDiff = int.MaxValue;
            for (var i = 0; i < steps.Length; i++)
            {
                var diff = Math.Abs(steps[i] - tenths);
                if (diff < bestDiff) { bestDiff = diff; best = i; }
            }
            return best;
        }

        public string PpmText
        {
            get => _ppmText;
            set { if (Set(ref _ppmText, value ?? "") && int.TryParse(_ppmText.Trim(), out var p)) { _settings.PpmError = Math.Clamp(p, -200, 200); Save(); } }
        }

        public SondeItem? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                OnPropertyChanged(nameof(HasSelection)); OnPropertyChanged(nameof(SelectionTitle)); OnPropertyChanged(nameof(SelectionText));
                OnSelectedChangedExtras();
            }
        }

        public bool HasSelection => _selected != null;
        public string SelectionTitle => _selected == null ? "" : $"{_selected.Id}  ·  {_selected.Type}";
        public string SelectionText => _selected?.DetailText ?? "";

        private void Save() => _engine.SettingsStore.Save(_settings);

        public void AddFrame(SondeFrame f) => OnFrame(f);

        private void OnFrame(SondeFrame f)
        {
            if (!_byId.TryGetValue(f.Id, out var item))
            {
                item = new SondeItem(f.Id);
                _byId[f.Id] = item;
                Sondes.Insert(0, item);
                OnPropertyChanged(nameof(SondeCount)); OnPropertyChanged(nameof(NoSondes));
            }
            else
            {
                var i = Sondes.IndexOf(item);
                if (i > 0) Sondes.Move(i, 0);
            }
            item.Apply(f);
            if (ReferenceEquals(item, _selected)) { PublishSelected(item); _graphDirty = true; }
            _plotDirty = true;
            CheckDescent(item.Id, item.Landing);
            _frameTotal++;
            OnPropertyChanged(nameof(FrameCount));
            if (ReferenceEquals(item, _selected)) OnPropertyChanged(nameof(SelectionText));
        }

        private async System.Threading.Tasks.Task StartAsync()
        {
            try { await LoadDevicesAsync(); await _manager.StartSondeAsync(_selectedDevice?.Index ?? _settings.DeviceIndex); }   // fresh receiver list: it is only refilled on status changes, so a swapped dongle left the old index
            catch (Exception ex)
            {
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Sonde_StartError, ex.Message), "Radiosonde", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            OnStatusChanged();
        }

        private void OnStatusChanged()
        {
            _wasRunning = _engine.IsRunning;
            OnPropertyChanged(nameof(IsLive)); OnPropertyChanged(nameof(StatusLabel)); OnPropertyChanged(nameof(FrequencyEnabled)); OnPropertyChanged(nameof(ScanText)); OnPropertyChanged(nameof(HasScanText));
            CommandManager.InvalidateRequerySuggested();
            _ = LoadDevicesAsync();
        }

        private async System.Threading.Tasks.Task LoadDevicesAsync()
        {
            var busy = _manager.GetAssignments().Keys.ToHashSet();
            busy.UnionWith(RtlTcpHub.Instance.HeldDevices);
            var list = await _enumerator.EnumerateAsync(busy);
            _dispatcher.Invoke(() =>
            {
                Devices.Clear();
                foreach (var d in list) Devices.Add(d);
                _selectedDevice = DevicePicker.Pick(Devices, _settings.DeviceIndex);
                OnPropertyChanged(nameof(SelectedDevice));
            });
        }

        private static double GraphIsa(double h) => SDRCrew.Desktop.Controls.SondeGraph.IsaPressure(h) * (1 + 0.004 * Math.Sin(h / 3000.0));

        // ----- demo (dev aid): the sample from the decoder project's own test file (a sonde over Croatia, 2014) -----
        public void LoadDemo()
        {
            var t = DateTime.UtcNow;
            // a climb of 200 packets (one every 5 s) from the ground to 29 km with a plausible profile: what the charts and the Skew-T need
            for (var i = 0; i < 200; i++)
            {
                var alt = 300 + i * 144.0; var tC = alt < 11000 ? 15 - 0.0065 * alt : -56.5 + (alt - 11000) * 0.0010;
                var rh = alt < 9000 ? Math.Max(5, 85 - alt / 130.0 + 12 * Math.Sin(i / 9.0)) : 4;
                OnFrame(new SondeFrame { Type = "RS41-SGP", Id = "W1930308", Frame = 5000 + i, TimeUtc = t.AddSeconds(i * 5 - 1000), Latitude = 45.00 + i * 0.0011, Longitude = 10.20 + i * 0.0016 + 0.0004 * Math.Sin(i / 12.0),
                    AltitudeM = alt, VelH = 6 + alt / 2500.0, Heading = 70 + 25 * Math.Sin(i / 40.0), VelV = 5.0 + 0.4 * Math.Sin(i / 7.0), Sats = 9, Battery = 2.7, TempC = tC, Humidity = rh, PressureHpa = GraphIsa(alt),
                    BurstKillSeconds = 7200 - i * 5, FrequencyMHz = 402.5 });
            }
            OnFrame(new SondeFrame { Type = "DFM-09", Id = "DFM-19082411", Frame = 811, TimeUtc = t, Latitude = 45.15, Longitude = 10.79, AltitudeM = 21500, VelH = 12.4, Heading = 90, VelV = -9.5, Sats = 8, Battery = 2.9, FrequencyMHz = 403.7 });
            Selected = Sondes.FirstOrDefault(s => s.Id == "W1930308") ?? Sondes.FirstOrDefault();
            // dev aid: SDRCREW_SONDEGRAPH=<0-5> shows that chart (0 height/time, 1 temperature, 2 humidity, 3 wind, 4 climb, 5 Skew-T)
            if (int.TryParse(Environment.GetEnvironmentVariable("SDRCREW_SONDEGRAPH"), out var gi) && gi >= 0 && gi < GraphChoices.Count) SelectedGraph = GraphChoices[gi];
        }
    }
}
