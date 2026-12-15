using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Adsb
{
    public static class AdsbColors
    {
        // Same idea as tar1090/Virtual Radar: colour by altitude, low = warm, high = cool.
        private static readonly (double Ft, Color C)[] Stops =
        {
            (0, Color.FromRgb(0xff, 0x8a, 0x3d)),
            (10000, Color.FromRgb(0xf6, 0xe0, 0x4a)),
            (20000, Color.FromRgb(0x4a, 0xde, 0x80)),
            (30000, Color.FromRgb(0x22, 0xd3, 0xee)),
            (40000, Color.FromRgb(0x8b, 0x5c, 0xf6)),
        };

        public static readonly Color Unknown = Color.FromRgb(0x84, 0x94, 0xac);

        public static Color ForAltitude(int? ft)
        {
            if (ft == null) return Unknown;
            var v = Math.Clamp(ft.Value, 0, 40000);
            for (var i = 1; i < Stops.Length; i++)
            {
                if (v > Stops[i].Ft) continue;
                var (f0, c0) = Stops[i - 1];
                var (f1, c1) = Stops[i];
                var t = (v - f0) / (f1 - f0);
                byte L(byte a, byte b) => (byte)(a + (b - a) * t);
                return Color.FromRgb(L(c0.R, c1.R), L(c0.G, c1.G), L(c0.B, c1.B));
            }
            return Stops[^1].C;
        }

        public static SolidColorBrush BrushForAltitude(int? ft)
        {
            var b = new SolidColorBrush(ForAltitude(ft));
            b.Freeze();
            return b;
        }
    }

    /// <summary>One Mode A / C code in the list under the map.</summary>
    public class ModeAcItem : ObservableObject
    {
        public ModeAcItem(ModeAcEntry e) { Entry = e; }
        public ModeAcEntry Entry { get; private set; }
        public int Squawk => Entry.Squawk;
        public string SquawkText => Entry.Squawk.ToString("0000", CultureInfo.InvariantCulture);
        public string MeaningText => ModeAcCodes.SquawkMeaning(Entry.Squawk);
        public bool IsEmergency => ModeAcCodes.IsEmergency(Entry.Squawk);
        public string AltitudeText => Entry.AltitudeFt is int a ? a.ToString("N0", CultureInfo.InvariantCulture) + " ft" : "–";
        public string CountText => Entry.Count.ToString(CultureInfo.InvariantCulture);
        public string SeenText => Math.Max(0, (int)(DateTime.UtcNow - Entry.LastSeenUtc).TotalSeconds).ToString(CultureInfo.InvariantCulture) + " s";
        public DateTime LastSeen => Entry.LastSeenUtc;
        public void Update(ModeAcEntry e) { Entry = e; OnPropertyChanged(string.Empty); }
    }

    public class AircraftItem : ObservableObject
    {
        public AircraftItem(Aircraft a) { Update(a, null, null); }

        public string Icao { get; private set; } = "";
        public string Country { get; private set; } = "";
        public string Callsign { get; private set; } = "";
        public int? AltitudeFt { get; private set; }
        public double? GroundSpeedKt { get; private set; }
        public double? TrackDeg { get; private set; }
        public int? VerticalRateFpm { get; private set; }
        public string Squawk { get; private set; } = "";
        public bool SquawkIsEmergency { get; private set; }
        public string Category { get; private set; } = "";
        public bool OnGround { get; private set; }
        public string TransponderText { get; private set; } = "";
        public bool HasTransponderText => TransponderText.Length > 0;
        public double? Lat { get; private set; }
        public double? Lon { get; private set; }
        public double? DistanceNm { get; private set; }
        public int MessageCount { get; private set; }
        public DateTime FirstSeenUtc { get; private set; }
        public DateTime LastSeenUtc { get; private set; }
        public IReadOnlyList<TrailPoint> Trail { get; private set; } = Array.Empty<TrailPoint>();
        public Brush AltitudeBrush { get; private set; } = Brushes.Gray;

        public string Title => string.IsNullOrWhiteSpace(Callsign) ? Icao : Callsign;
        public double SeenSeconds => Math.Max(0, (DateTime.UtcNow - LastSeenUtc).TotalSeconds);
        public string SeenText => SeenSeconds < 90 ? $"{SeenSeconds:0} s" : $"{SeenSeconds / 60:0} min";
        public bool IsStale => SeenSeconds > 30;

        public string PositionText => Lat is double la && Lon is double lo
            ? $"{la.ToString("0.0000", CultureInfo.InvariantCulture)}, {lo.ToString("0.0000", CultureInfo.InvariantCulture)}" : "–";
        public string FlightLevel => AltitudeFt is int ft ? $"FL{ft / 100:000}" : "";

        public void Update(Aircraft a, double? receiverLat, double? receiverLon)
        {
            Icao = a.Icao;
            Country = IcaoCountry.Lookup(a.Icao);
            Callsign = a.Callsign ?? "";
            AltitudeFt = a.AltitudeFt;
            GroundSpeedKt = a.GroundSpeedKt;
            TrackDeg = a.TrackDeg;
            VerticalRateFpm = a.VerticalRateFpm;
            Squawk = a.Squawk ?? "";
            SquawkIsEmergency = Squawk.Length == 4 && int.TryParse(Squawk, out var sq) && ModeAcCodes.IsEmergency(sq);
            Category = a.Category ?? "";
            OnGround = a.OnGround == true;
            TransponderText = BuildTransponderText(a);
            Lat = a.Lat;
            Lon = a.Lon;
            MessageCount = a.MessageCount;
            FirstSeenUtc = a.FirstSeenUtc;
            LastSeenUtc = a.LastSeenUtc;
            Trail = a.Trail;
            AltitudeBrush = AdsbColors.BrushForAltitude(a.AltitudeFt);
            UpdateDistance(receiverLat, receiverLon);
            OnPropertyChanged(string.Empty);
        }

        // What the transponder says besides the numbers in the table: where the data comes from, identity code and its meaning, category, speeds,
        // what the autopilot is set to, emergency state, messages heard by type.
        private static string BuildTransponderText(Aircraft a)
        {
            var lines = new List<string>();
            var inv = CultureInfo.InvariantCulture;
            var src = a.Source ?? "";
            if (a.AdsbVersion != null) src += (src.Length > 0 ? " · " : "") + "ADS-B v" + a.AdsbVersion;
            if (src.Length > 0) lines.Add(SDRCrew.Web.Loc.T("Origine: ", "Source: ") + src);
            if (a.Emergency != null) lines.Add("⚠ " + a.Emergency);
            if (a.Squawk != null)
            {
                var meaning = int.TryParse(a.Squawk, out var sq) ? ModeAcCodes.SquawkMeaning(sq) : "";
                lines.Add("Squawk " + a.Squawk + (meaning.Length > 0 ? " — " + meaning : ""));
            }
            if (a.Category != null) lines.Add(SDRCrew.Web.Loc.T("Categoria: ", "Category: ") + a.Category);
            var speeds = new List<string>();
            if (a.HeadingDeg is double h) speeds.Add(SDRCrew.Web.Loc.T("prua ", "heading ") + h.ToString("0", inv) + "°");
            if (a.IasKt is double ias) speeds.Add("IAS " + ias.ToString("0", inv) + " kt");
            if (a.TasKt is double tas) speeds.Add("TAS " + tas.ToString("0", inv) + " kt");
            if (a.Mach is double mach) speeds.Add("Mach " + mach.ToString("0.00", inv));
            if (a.RollDeg is double roll) speeds.Add(SDRCrew.Web.Loc.T("inclinazione ", "roll ") + roll.ToString("0", inv) + "°");
            if (speeds.Count > 0) lines.Add(string.Join(" · ", speeds));
            var sel = new List<string>();
            if (a.SelectedAltitudeFt is int sa) sel.Add(SDRCrew.Web.Loc.T("quota impostata ", "selected altitude ") + sa.ToString("N0", inv) + " ft");
            if (a.SelectedHeadingDeg is double sh) sel.Add(SDRCrew.Web.Loc.T("prua impostata ", "selected heading ") + sh.ToString("0", inv) + "°");
            if (a.BaroSettingHpa is double q) sel.Add(SDRCrew.Web.Loc.T("pressione ", "pressure ") + q.ToString("0.0", inv) + " hPa");
            if (a.AutopilotModes != null) sel.Add(a.AutopilotModes);
            if (sel.Count > 0) lines.Add(string.Join(" · ", sel));
            if (a.GnssBaroDiffFt is int d) lines.Add(SDRCrew.Web.Loc.T("GNSS − barometrica: ", "GNSS − barometric: ") + d.ToString("+0;-0;0", inv) + " ft");
            var flags = new List<string>();
            if (a.OnGround == true) flags.Add(SDRCrew.Web.Loc.T("a terra", "on the ground"));
            if (a.Alert) flags.Add(SDRCrew.Web.Loc.T("allarme", "alert"));
            if (a.Spi) flags.Add("SPI (ident)");
            if (a.Acas) flags.Add(SDRCrew.Web.Loc.T("ACAS / TCAS attivo", "ACAS / TCAS heard"));
            if (flags.Count > 0) lines.Add(string.Join(" · ", flags));
            var df = new List<string>();
            for (var i = 0; i < a.DfCounts.Length; i++) if (a.DfCounts[i] > 0) df.Add("DF" + i + " ×" + a.DfCounts[i]);
            if (df.Count > 0) lines.Add(SDRCrew.Web.Loc.T("Messaggi: ", "Messages: ") + string.Join(", ", df));
            return string.Join("\n", lines);
        }

        public void UpdateDistance(double? receiverLat, double? receiverLon)
        {
            DistanceNm = receiverLat is double rl && receiverLon is double ro && Lat is double la && Lon is double lo
                ? Geo.DistanceNm(rl, ro, la, lo) : null;
        }

        public void Tick()
        {
            OnPropertyChanged(nameof(SeenSeconds));
            OnPropertyChanged(nameof(SeenText));
            OnPropertyChanged(nameof(IsStale));
        }
    }

    public static class Geo
    {
        public static double DistanceNm(double lat1, double lon1, double lat2, double lon2)
        {
            const double R = 3440.065; // earth radius in nautical miles
            double Rad(double d) => d * Math.PI / 180;
            var dLat = Rad(lat2 - lat1);
            var dLon = Rad(lon2 - lon1);
            var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                    Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            return 2 * R * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        }
    }

    public class AdsbViewModel : ObservableObject
    {
        private readonly ModuleManager _manager;
        private readonly AdsbEngine _engine;
        private readonly Dispatcher _dispatcher;
        private readonly Dictionary<string, AircraftItem> _byIcao = new();
        private readonly DispatcherTimer _clock;
        private long _lastFrames;
        private DateTime _lastFramesAt = DateTime.UtcNow;
        private bool _wasRunning;
        private bool _plotDirty;

        private string _search = "";
        private bool _onlyWithPosition;
        private bool _showTrails = true;
        private AircraftItem? _selected;
        private double _messagesPerSecond;
        private int _plotVersion;

        private readonly DeviceEnumerator _enumerator;
        private DeviceInfo? _selectedDevice;

        public AdsbViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Adsb;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _ = LoadDevicesAsync();

            AircraftView = new ListCollectionView(Aircraft);
            AircraftView.SortDescriptions.Add(new SortDescription(nameof(AircraftItem.MessageCount), ListSortDirection.Descending));
            AircraftView.IsLiveSorting = true;
            AircraftView.LiveSortingProperties.Add(nameof(AircraftItem.MessageCount));
            AircraftView.Filter = FilterAircraft;

            StartCommand = new RelayCommand(StartAdsb, () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopAdsb(), () => _engine.IsRunning);
            SettingsCommand = new RelayCommand(OpenSettings);
            DeselectCommand = new RelayCommand(() => Selected = null);
            Details = new AircraftDetails(dispatcher);
            SyncReference();

            foreach (var a in _engine.GetAircraft()) Upsert(a.Snapshot());
            _wasRunning = _engine.IsRunning;
            _lastFrames = _engine.FramesDecoded;

            _engine.AircraftUpdated += OnAircraftUpdated;
            _engine.AircraftRemoved += OnAircraftRemoved;
            _engine.StatusChanged += OnStatusChanged;

            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();
        }

        public ObservableCollection<DeviceInfo> Devices { get; } = new();

        /// <summary>The receiver ADS-B listens on (RTL-SDR 0.., Airspy/HackRF 100..); saved as the settings' DeviceIndex.</summary>
        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set
            {
                if (!Set(ref _selectedDevice, value) || value == null) return;
                var s = Settings;
                if (s.DeviceIndex == value.Index) return;
                s.DeviceIndex = value.Index;
                _engine.SettingsStore.Save(s);
            }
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
                _selectedDevice = DevicePicker.Pick(Devices, Settings.DeviceIndex);
                OnPropertyChanged(nameof(SelectedDevice));
            });
        }

        public ObservableCollection<AircraftItem> Aircraft { get; } = new();
        public ObservableCollection<ModeAcItem> ModeAc { get; } = new();
        private long _modeAcSeen = -1;
        public string ModeAcTitle
        {
            get
            {
                var emergencies = string.Join(" ", ModeAc.Where(m => m.IsEmergency).Select(m => m.SquawkText));
                var tail = emergencies.Length > 0 ? "   ⚠ " + SDRCrew.Web.Loc.T("EMERGENZA ", "EMERGENCY ") + emergencies : "";
                return SDRCrew.Web.Loc.T($"RADAR SECONDARIO · MODE A/C ({ModeAc.Count})", $"SECONDARY RADAR · MODE A/C ({ModeAc.Count})") + tail;
            }
        }
        public bool HasEmergency => ModeAc.Any(m => m.IsEmergency);

        private void RefreshModeAc()
        {
            var v = _engine.ModeAcVersion;
            if (v == _modeAcSeen) { foreach (var m in ModeAc) m.Update(m.Entry); return; }
            _modeAcSeen = v;
            var list = _engine.GetModeAc().OrderByDescending(e => e.LastSeenUtc).ToList();
            ModeAc.Clear();
            foreach (var e in list)
            {
                ModeAc.Add(new ModeAcItem(e));
                if (ModeAcCodes.IsEmergency(e.Squawk))
                    SDRCrew.Web.Services.Events.EventHub.PublishOnce("modeac-" + e.Squawk, TimeSpan.FromMinutes(10), "adsb/emergency", "Squawk " + e.Squawk.ToString("0000", CultureInfo.InvariantCulture), ModeAcCodes.SquawkMeaning(e.Squawk),
                        new System.Text.Json.Nodes.JsonObject { ["squawk"] = e.Squawk, ["altitude_ft"] = e.AltitudeFt });
            }
            OnPropertyChanged(nameof(ModeAcTitle)); OnPropertyChanged(nameof(HasEmergency));
        }
        public ListCollectionView AircraftView { get; }

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand SettingsCommand { get; }
        public ICommand DeselectCommand { get; }
        public AircraftDetails Details { get; }

        public AdsbSettings Settings => _engine.SettingsStore.Load();
        public double? ReceiverLat => Settings.ReceiverLat;
        public double? ReceiverLon => Settings.ReceiverLon;

        public bool IsLive => _engine.IsRunning;
        public string StatusLabel => _engine.IsRunning ? Res.Strings.Common_ReceptionActive : Res.Strings.Common_NotStarted;
        public string SbsLabel => $"SBS :{Settings.SbsPort}";
        public string SbsNote => string.Format(CultureInfo.InvariantCulture, Res.Strings.Adsb_SbsNote, Settings.SbsPort);

        public int AircraftCount => Aircraft.Count;
        public int PositionedCount => Aircraft.Count(a => a.Lat != null);
        public long TotalMessages => _engine.FramesDecoded;

        // Messages heard so far by type of transmission (DF17 = ADS-B squitter, DF11 = all-call, DF4/5 = replies to radar, DF20/21 = Comm-B, DF0/16 = ACAS)
        public string DfSummaryText
        {
            get
            {
                var c = _engine.GetDfCounts();
                var parts = new List<string>();
                foreach (var df in new[] { 17, 18, 11, 4, 5, 20, 21, 0, 16 }) if (c[df] > 0) parts.Add("DF" + df + " " + c[df].ToString("N0", CultureInfo.InvariantCulture));
                return parts.Count == 0 ? "" : parts.Aggregate((x, y) => x + "  ·  " + y);
            }
        }

        private void SyncReference() { var s = Settings; _engine.ReferenceLat = s.ReceiverLat; _engine.ReferenceLon = s.ReceiverLon; }
        public double MessagesPerSecond { get => _messagesPerSecond; private set => Set(ref _messagesPerSecond, value); }
        public string MessagesPerSecondText => MessagesPerSecond.ToString("0.0", CultureInfo.InvariantCulture);
        public double? MaxRangeNm => Aircraft.Where(a => a.DistanceNm != null).Select(a => a.DistanceNm).DefaultIfEmpty(null).Max();
        public bool HasReceiver => ReceiverLat != null && ReceiverLon != null;
        public bool NoAircraft => Aircraft.Count == 0;

        public int PlotVersion { get => _plotVersion; private set => Set(ref _plotVersion, value); }

        public string Search { get => _search; set { if (Set(ref _search, value ?? "")) Refilter(); } }
        public bool OnlyWithPosition { get => _onlyWithPosition; set { if (Set(ref _onlyWithPosition, value)) Refilter(); } }
        public bool ShowTrails { get => _showTrails; set { if (Set(ref _showTrails, value)) MarkPlotDirty(); } }

        public AircraftItem? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(NoSelection));
                Details.Load(value?.Icao, value?.Callsign);
                MarkPlotDirty();
            }
        }

        public bool HasSelection => _selected != null;
        public bool NoSelection => _selected == null;

        // ----- engine events (background threads) -----
        private void OnAircraftUpdated(Aircraft a) => _dispatcher.BeginInvoke(() => Upsert(a));

        private void OnAircraftRemoved(string icao) =>
            _dispatcher.BeginInvoke(() =>
            {
                if (!_byIcao.Remove(icao, out var item)) return;
                Aircraft.Remove(item);
                if (_selected == item) Selected = null;
                RaiseCounts();
                MarkPlotDirty();
            });

        private void OnStatusChanged() =>
            _dispatcher.BeginInvoke(() =>
            {
                // The engine clears its table on a fresh start; mirror that.
                if (_engine.IsRunning && !_wasRunning)
                {
                    Aircraft.Clear();
                    _byIcao.Clear();
                    Selected = null;
                    RaiseCounts();
                }
                _wasRunning = _engine.IsRunning;
                OnPropertyChanged(nameof(IsLive));
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(SbsLabel));
                OnPropertyChanged(nameof(SbsNote));
                CommandManager.InvalidateRequerySuggested();
                MarkPlotDirty();
            });

        private void Upsert(Aircraft a)
        {
            if (_byIcao.TryGetValue(a.Icao, out var item))
            {
                item.Update(a, ReceiverLat, ReceiverLon);
            }
            else
            {
                item = new AircraftItem(a);
                item.UpdateDistance(ReceiverLat, ReceiverLon);
                _byIcao[a.Icao] = item;
                SDRCrew.Web.Services.Diary.Diary.AddOnce("adsb-" + a.Icao, SDRCrew.Web.Services.Diary.DiaryKind.Aircraft, a.Icao, item.Country);
                Aircraft.Add(item);
                RaiseCounts();
            }
            MarkPlotDirty();
        }

        private bool FilterAircraft(object o)
        {
            var a = (AircraftItem)o;
            if (_onlyWithPosition && a.Lat == null) return false;
            var q = _search.Trim();
            if (q.Length == 0) return true;
            return a.Icao.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || a.Callsign.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || a.Country.Contains(q, StringComparison.OrdinalIgnoreCase);
        }

        private void Refilter() => AircraftView.Refresh();

        private void RaiseCounts()
        {
            OnPropertyChanged(nameof(AircraftCount));
            OnPropertyChanged(nameof(PositionedCount));
            OnPropertyChanged(nameof(NoAircraft));
            OnPropertyChanged(nameof(MaxRangeNm));
        }

        private void MarkPlotDirty() => _plotDirty = true;

        private void Tick()
        {
            var now = DateTime.UtcNow;
            var frames = _engine.FramesDecoded;
            var dt = (now - _lastFramesAt).TotalSeconds;
            if (dt >= 1)
            {
                MessagesPerSecond = (frames - _lastFrames) / dt;
                _lastFrames = frames;
                _lastFramesAt = now;
                OnPropertyChanged(nameof(MessagesPerSecondText));
                OnPropertyChanged(nameof(TotalMessages));
                OnPropertyChanged(nameof(DfSummaryText));
                OnPropertyChanged(nameof(PositionedCount));
                OnPropertyChanged(nameof(MaxRangeNm));
                foreach (var a in Aircraft) a.Tick();
                RefreshModeAc();
                if (_selected != null) Details.SetCallsign(_selected.Callsign);
                _plotDirty = true;
            }

            if (_plotDirty)
            {
                _plotDirty = false;
                PlotVersion++;
            }
        }

        // ----- commands -----
        private async void StartAdsb()
        {
            try { await _manager.StartAdsbAsync(_selectedDevice?.Index ?? Settings.DeviceIndex, Settings.SbsPort); }
            catch (Exception ex) { AppMessageBox.Show(Owner, string.Format(CultureInfo.InvariantCulture, Res.Strings.Adsb_StartupErrorDialog, ex.Message), "ADS-B", MessageBoxButton.OK, MessageBoxImage.Warning); }
            OnStatusChanged();
        }

        private Window? Owner => Application.Current?.MainWindow;

        private void OpenSettings()
        {
            var dlg = new AdsbSettingsDialog(Settings) { Owner = Owner };
            if (dlg.ShowDialog() != true) return;

            if (_engine.IsRunning && dlg.Result.SbsPort != Settings.SbsPort)
                AppMessageBox.Show(Owner, Res.Strings.Adsb_SbsPortChangeNote, "ADS-B", MessageBoxButton.OK, MessageBoxImage.Information);

            _engine.SettingsStore.Save(dlg.Result);
            SyncReference();
            foreach (var a in Aircraft) a.UpdateDistance(ReceiverLat, ReceiverLon);
            OnPropertyChanged(nameof(HasReceiver));
            OnPropertyChanged(nameof(ReceiverLat));
            OnPropertyChanged(nameof(ReceiverLon));
            OnPropertyChanged(nameof(SbsLabel));
            OnPropertyChanged(nameof(SbsNote));
            OnPropertyChanged(nameof(MaxRangeNm));
            AircraftView.Refresh();
            MarkPlotDirty();
        }
    }
}
