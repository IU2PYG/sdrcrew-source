using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Ais;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Ais
{
    /// <summary>One row of the vessel list, also the thing the map draws.</summary>
    public class AisVesselItem : ObservableObject, ITrackItem
    {
        private AisVessel _v;
        private readonly double? _homeLat, _homeLon;

        public AisVesselItem(AisVessel v, double? homeLat, double? homeLon) { _v = v; _homeLat = homeLat; _homeLon = homeLon; }

        public void Update(AisVessel v) { _v = v; OnPropertyChanged(string.Empty); }

        public int Mmsi => _v.Mmsi;
        public AisVessel Vessel => _v;
        public string Title => string.IsNullOrWhiteSpace(_v.Name) ? $"MMSI {_v.Mmsi}" : _v.Name!;
        public string Country => AisDecoder.Country(_v.Mmsi) ?? "";

        public string SubTitle
        {
            get
            {
                var parts = new List<string>();
                var type = AisTexts.ShipType(_v.ShipType);
                parts.Add(type.Length > 0 ? type : AisTexts.Class(_v.Class));
                if (Country.Length > 0) parts.Add(Country);
                return string.Join(" · ", parts.Where(p => p.Length > 0));
            }
        }

        public string MotionText
        {
            get
            {
                var inv = CultureInfo.InvariantCulture;
                if (_v.SpeedKnots is not double sog) return _v.HasPosition ? "" : "—";
                var text = $"{sog.ToString("0.0", inv)} kn";
                if (_v.CourseDeg is double cog && sog > 0.3) text += $"  {cog.ToString("0", inv)}°";
                return text;
            }
        }

        public string DistanceText
        {
            get
            {
                if (_homeLat is not double la || _homeLon is not double lo || !_v.HasPosition) return "";
                return (DistanceNm(la, lo, _v.Latitude!.Value, _v.Longitude!.Value)).ToString("0.0", CultureInfo.InvariantCulture) + " nm";
            }
        }

        public string LastSeenText
        {
            get
            {
                var age = DateTime.Now - _v.LastSeen;
                return age.TotalSeconds < 60 ? $"{(int)age.TotalSeconds} s" : age.TotalMinutes < 60 ? $"{(int)age.TotalMinutes} min" : $"{(int)age.TotalHours} h";
            }
        }

        public DateTime LastSeen => _v.LastSeen;
        public int MessageCount => _v.MessageCount;

        public void Tick() => OnPropertyChanged(nameof(LastSeenText));

        private static double DistanceNm(double lat1, double lon1, double lat2, double lon2)
        {
            const double R = 3440.065;
            double Rad(double d) => d * Math.PI / 180;
            var a = Math.Sin(Rad(lat2 - lat1) / 2) * Math.Sin(Rad(lat2 - lat1) / 2) +
                    Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(Rad(lon2 - lon1) / 2) * Math.Sin(Rad(lon2 - lon1) / 2);
            return 2 * R * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        }

        // ----- map -----
        public double? MapLat => _v.Latitude;
        public double? MapLon => _v.Longitude;
        public double? MapHeading => _v.HeadingDeg ?? (_v.SpeedKnots > 0.5 ? _v.CourseDeg : null);
        public string MapLabel => Title;
        public bool MapStale => _v.LastPositionAt is DateTime t && DateTime.Now - t > TimeSpan.FromMinutes(10);
        public IReadOnlyList<(double Lat, double Lon)> MapTrail => _v.Trail;

        public string Icon => AisTexts.Icon(_v);
        public string MapGlyph => Icon;
        public Brush IconBrush { get { var b = new SolidColorBrush(MapColor) { Opacity = MapStale ? 0.5 : 1 }; b.Freeze(); return b; } }

        public TrackShape MapShape => _v.Class switch
        {
            AisClass.BaseStation => TrackShape.Square,
            AisClass.AidToNavigation => TrackShape.Diamond,
            _ => MapHeading != null ? TrackShape.Ship : TrackShape.Dot,
        };

        public Color MapColor => _v.Class switch
        {
            AisClass.ClassA => Color.FromRgb(0x3b, 0x9e, 0xff),
            AisClass.ClassB => Color.FromRgb(0xf5, 0xa6, 0x23),
            AisClass.BaseStation => Color.FromRgb(0x2e, 0xcc, 0x71),
            AisClass.AidToNavigation => Color.FromRgb(0xa7, 0x8b, 0xfa),
            AisClass.SarAircraft => Color.FromRgb(0xef, 0x44, 0x44),
            _ => Color.FromRgb(0x84, 0x94, 0xac),
        };
    }

    public class AisViewModel : ObservableObject
    {
        private readonly ModuleManager _manager;
        private readonly AisEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly AisSettings _settings;
        private readonly Dictionary<int, AisVesselItem> _byMmsi = new();
        private readonly DispatcherTimer _clock;
        private readonly double? _homeLat, _homeLon;
        private long _lastFrames;
        private DateTime _lastFramesAt = DateTime.UtcNow;
        private bool _plotDirty;
        private bool _wasRunning;

        private DeviceInfo? _selectedDevice;
        private string _search = "";
        private bool _showTrails = true;
        private AisVesselItem? _selected;
        private string _ppmText;
        private double _perSecond;
        private int _plotVersion;
        private int _gainIndex;

        public AisViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Ais;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _settings = _engine.SettingsStore.Load();
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_settings.GainTenthsDb);

            // the receiver position the ADS-B tab already knows (Maidenhead locator in its settings), for distances
            var adsb = new AdsbSettingsStore().Load();
            _homeLat = adsb.ReceiverLat; _homeLon = adsb.ReceiverLon;
            _engine.SetReceiverPosition(_homeLat, _homeLon);

            VesselsView = new ListCollectionView(Vessels);
            VesselsView.SortDescriptions.Add(new SortDescription(nameof(AisVesselItem.LastSeen), ListSortDirection.Descending));
            VesselsView.IsLiveSorting = true;
            VesselsView.LiveSortingProperties.Add(nameof(AisVesselItem.LastSeen));
            VesselsView.Filter = o =>
            {
                var q = _search.Trim();
                if (q.Length == 0) return true;
                var v = (AisVesselItem)o;
                return v.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || v.Mmsi.ToString(CultureInfo.InvariantCulture).Contains(q)
                       || (v.Vessel.CallSign ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                       || (v.Vessel.Destination ?? "").Contains(q, StringComparison.OrdinalIgnoreCase);
            };

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopAis(), () => _engine.IsRunning);
            ClearCommand = new RelayCommand(Clear);
            SelfTestCommand = new RelayCommand(() => _ = SelfTestAsync(), () => !_selfTesting);
            CopyNmeaCommand = new RelayCommand(() => { try { System.Windows.Clipboard.SetText(string.Join("\r\n", NmeaLines.Reverse())); } catch { } });
            foreach (var l in _engine.GetNmeaLines()) NmeaLines.Insert(0, l);
            _engine.NmeaProduced += l => _dispatcher.BeginInvoke(() => OnNmea(l));
            RefreshDevicesCommand = new RelayCommand(() => _ = LoadDevicesAsync());
            LookupCommand = new RelayCommand(p => OpenLookup(p as string));

            foreach (var v in _engine.GetVessels()) Upsert(v);
            _wasRunning = _engine.IsRunning;
            _lastFrames = _engine.FramesDecoded;
            _engine.VesselUpdated += v => _dispatcher.BeginInvoke(() => Upsert(v));
            _engine.StatusChanged += () => _dispatcher.BeginInvoke(OnStatusChanged);

            _ = LoadDevicesAsync();
            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();
        }

        public ObservableCollection<AisVesselItem> Vessels { get; } = new();
        public ListCollectionView VesselsView { get; }
        public ObservableCollection<DeviceInfo> Devices { get; } = new();

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ClearCommand { get; }
        public ICommand SelfTestCommand { get; }

        private bool _selfTesting;
        private string _selfTestText = "";
        public string SelfTestText { get => _selfTestText; private set => Set(ref _selfTestText, value); }

        // a made-up recording through the real receive chain: shows that the receiver works even with no ships around
        private async Task SelfTestAsync()
        {
            _selfTesting = true;
            SelfTestText = SDRCrew.Web.Loc.T("Prova in corso (qualche secondo)…", "Test running (a few seconds)…");
            try
            {
                var n = await _engine.RunSelfTestAsync(_homeLat ?? 44.40, _homeLon ?? 8.93);
                SelfTestText = n > 0
                    ? SDRCrew.Web.Loc.T($"Prova riuscita: {n} messaggi decodificati da 4 navi finte «PROVA». Il ricevitore funziona; se in antenna non arriva nulla, mancano le navi a portata (o l'antenna).",
                                        $"Test passed: {n} messages decoded from 4 made-up ships \"PROVA\". The receiver works; if nothing arrives from the antenna, there are no ships in range (or the antenna is the problem).")
                    : SDRCrew.Web.Loc.T("Prova fallita: nessun messaggio decodificato.", "Test failed: no message decoded.");
            }
            catch (Exception ex) { SelfTestText = ex.Message; }
            finally { _selfTesting = false; System.Windows.Input.CommandManager.InvalidateRequerySuggested(); }
        }
        public ICommand RefreshDevicesCommand { get; }
        public ICommand LookupCommand { get; }

        public bool IsLive => _engine.IsRunning;
        public string StatusLabel => _engine.IsRunning ? Res.Strings.Common_ReceptionActive : _engine.LastError != null ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, _engine.LastError) : Res.Strings.Common_NotStarted;
        public double? ReceiverLat => _homeLat;
        public double? ReceiverLon => _homeLon;

        public int VesselCount => Vessels.Count;
        public int PositionedCount => Vessels.Count(v => v.MapLat != null);
        public long TotalMessages => _engine.FramesDecoded;
        public long RejectedCount => _engine.RejectedCount;
        public long BurstsDetected => _engine.BurstsDetected;

        // ---- NMEA out
        public ObservableCollection<string> NmeaLines { get; } = new();
        public ICommand CopyNmeaCommand { get; private set; } = null!;

        public bool NmeaUdpEnabled
        {
            get => _settings.NmeaUdpEnabled;
            set { if (_settings.NmeaUdpEnabled != value) { _settings.NmeaUdpEnabled = value; OnPropertyChanged(); Save(); } }
        }

        public string NmeaHost
        {
            get => _settings.NmeaUdpHost;
            set { if (_settings.NmeaUdpHost != value) { _settings.NmeaUdpHost = (value ?? "").Trim(); OnPropertyChanged(); Save(); } }
        }

        public string NmeaPortText
        {
            get => _settings.NmeaUdpPort.ToString(CultureInfo.InvariantCulture);
            set { if (int.TryParse(value?.Trim(), out var p) && p is > 0 and < 65536 && p != _settings.NmeaUdpPort) { _settings.NmeaUdpPort = p; OnPropertyChanged(); Save(); } }
        }

        private void OnNmea(string line)
        {
            NmeaLines.Insert(0, line);
            while (NmeaLines.Count > 40) NmeaLines.RemoveAt(NmeaLines.Count - 1);
        }
        public string FrequencyErrorText => _engine.FrequencyCorrectionHz == 0 ? "-" : $"{_engine.FrequencyCorrectionHz:+0;-0} Hz";
        public string PerSecondText => _perSecond.ToString("0.0", CultureInfo.InvariantCulture);
        public bool NoVessels => Vessels.Count == 0;
        public int PlotVersion { get => _plotVersion; private set => Set(ref _plotVersion, value); }

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _settings.DeviceIndex = value.Index; Save(); } }
        }

        public string Search { get => _search; set { if (Set(ref _search, value ?? "")) VesselsView.Refresh(); } }
        public bool ShowTrails { get => _showTrails; set { if (Set(ref _showTrails, value)) _plotDirty = true; } }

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

        public AisVesselItem? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectionTitle));
                OnPropertyChanged(nameof(SelectionText));
                _plotDirty = true;
            }
        }

        public bool HasSelection => _selected != null;
        public string SelectionTitle => _selected?.Title ?? "";
        public string SelectionText => _selected == null ? "" : Describe(_selected);

        private string Describe(AisVesselItem item)
        {
            var v = item.Vessel;
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            void Line(string label, string? value) { if (!string.IsNullOrWhiteSpace(value)) sb.AppendLine($"{label}: {value}"); }
            Line("MMSI", v.Mmsi.ToString(inv));
            Line(Res.Strings.Ais_Flag, item.Country);
            Line(Res.Strings.Ais_Class, AisTexts.Class(v.Class));
            Line(Res.Strings.Ais_Type, v.Class == AisClass.AidToNavigation ? AisTexts.AidType(v.AidType) : AisTexts.ShipType(v.ShipType));
            if (v.FromArchive) Line(SDRCrew.Web.Loc.T("Dati", "Data"), SDRCrew.Web.Loc.T("dall'archivio delle navi (non ricevuti in questa sessione)", "from the saved ship table (not received in this session)"));
            Line(Res.Strings.Ais_NavStatus, AisTexts.NavStatus(v.NavStatus));
            Line(Res.Strings.Ais_CallSign, v.CallSign);
            if (v.Imo is > 0) Line("IMO", v.Imo.Value.ToString(inv));
            if (v.Length is > 0) Line(Res.Strings.Ais_Size, $"{v.Length} × {v.Beam?.ToString(inv) ?? "?"} m");
            if (v.DraughtM is > 0) Line(Res.Strings.Ais_Draught, $"{v.DraughtM.Value.ToString("0.0", inv)} m");
            Line(Res.Strings.Ais_Destination, v.Destination);
            if (SDRCrew.Web.Services.Places.PlaceDb.Exists)
            {
                // the offline places archive: the destination written by the ship as a real place, and the port nearest to it now
                var inv2 = CultureInfo.InvariantCulture;
                if (SDRCrew.Web.Services.Places.PlaceDb.Resolve(v.Destination, v.Latitude, v.Longitude) is { } dest)
                    Line(SDRCrew.Web.Loc.T("Destinazione (archivio)", "Destination (archive)"), $"{dest.Name}, {dest.CountryName} · {dest.Code} · {dest.Lat.ToString("0.00", inv2)}, {dest.Lon.ToString("0.00", inv2)}");
                if (v.HasPosition && SDRCrew.Web.Services.Places.PlaceDb.Nearest(v.Latitude!.Value, v.Longitude!.Value) is { } near)
                    Line(SDRCrew.Web.Loc.T("Porto più vicino", "Nearest port"), $"{near.Place.Name}, {near.Place.CountryName} · {near.Km.ToString("0", inv2)} km");
            }
            if (v.EtaMonth is int em && v.EtaDay is int ed)
                Line("ETA", $"{ed:00}/{em:00}" + (v.EtaHour is int eh ? $" {eh:00}:{(v.EtaMinute ?? 0):00} UTC" : ""));
            if (v.HasPosition)
                Line(Res.Strings.Ais_Position, $"{Math.Abs(v.Latitude!.Value).ToString("0.0000", inv)}°{(v.Latitude >= 0 ? "N" : "S")} {Math.Abs(v.Longitude!.Value).ToString("0.0000", inv)}°{(v.Longitude >= 0 ? "E" : "W")}");
            Line(Res.Strings.Ais_Motion, item.MotionText);
            if (v.HeadingDeg is int hd) Line(Res.Strings.Ais_Heading, hd.ToString(inv) + "°");
            if (v.RotDegMin is double rot && Math.Abs(rot) >= 0.5)
                Line(SDRCrew.Web.Loc.T("Velocità di virata", "Rate of turn"), $"{Math.Abs(rot).ToString("0", inv)}°/min " + (rot > 0 ? SDRCrew.Web.Loc.T("a dritta", "to starboard") : SDRCrew.Web.Loc.T("a sinistra", "to port")));
            if (v.AltitudeM is int alt) Line(SDRCrew.Web.Loc.T("Quota", "Altitude"), alt.ToString(inv) + " m");
            Line(Res.Strings.Ais_Distance, item.DistanceText);
            Line(Res.Strings.Ais_Messages, v.MessageCount.ToString(inv));
            Line(Res.Strings.Ais_Channel, v.Channel.ToString());
            Line(Res.Strings.Ais_FirstSeen, v.FirstSeen.ToString("dd/MM HH:mm:ss", inv));
            return sb.ToString().TrimEnd();
        }

        // The AIS message carries name, type, size and destination; owner, photos and history live on public ship-tracking
        // sites (all of their data APIs need a key), so the selected vessel can be looked up there in the browser.
        private void OpenLookup(string? site)
        {
            if (_selected == null) return;
            var v = _selected.Vessel;
            var name = Uri.EscapeDataString(string.IsNullOrWhiteSpace(v.Name) ? v.Mmsi.ToString(CultureInfo.InvariantCulture) : v.Name!);
            var url = site switch
            {
                "marinetraffic" => $"https://www.marinetraffic.com/en/ais/details/ships/mmsi:{v.Mmsi}",
                "vesselfinder" => v.Imo is > 0 ? $"https://www.vesselfinder.com/vessels/details/{v.Imo}" : $"https://www.vesselfinder.com/vessels?name={name}",
                "shipspotting" => v.Imo is > 0 ? $"https://www.shipspotting.com/photos/gallery?imo={v.Imo}" : $"https://www.shipspotting.com/photos/gallery?shipName={name}",
                _ => null,
            };
            if (url == null) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { /* no browser */ }
        }

        private void Save() => _engine.SettingsStore.Save(_settings);

        private async System.Threading.Tasks.Task StartAsync()
        {
            try
            {
                await LoadDevicesAsync();
                await _manager.StartAisAsync(_selectedDevice?.Index ?? _settings.DeviceIndex);
            }
            catch (Exception ex)
            {
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Ais_StartError, ex.Message), "AIS", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            OnStatusChanged();
            _ = LoadDevicesAsync();
        }

        private void OnStatusChanged()
        {
            _wasRunning = _engine.IsRunning;
            OnPropertyChanged(nameof(IsLive));
            OnPropertyChanged(nameof(StatusLabel));
            CommandManager.InvalidateRequerySuggested();
            _ = LoadDevicesAsync();
        }

        private void Clear()
        {
            _engine.ClearVessels();
            Vessels.Clear();
            _byMmsi.Clear();
            Selected = null;
            RaiseCounts();
            _plotDirty = true;
        }

        public void AddVessel(AisVessel v) => Upsert(v);

        private void Upsert(AisVessel v)
        {
            if (_byMmsi.TryGetValue(v.Mmsi, out var item)) item.Update(v);
            else
            {
                item = new AisVesselItem(v, _homeLat, _homeLon);
                _byMmsi[v.Mmsi] = item;
                SDRCrew.Web.Services.Diary.Diary.AddOnce("ais-" + v.Mmsi, SDRCrew.Web.Services.Diary.DiaryKind.Ship, "MMSI " + v.Mmsi, item.Country);
                Vessels.Add(item);
                RaiseCounts();
            }
            if (ReferenceEquals(item, _selected)) OnPropertyChanged(nameof(SelectionText));
            _plotDirty = true;
        }

        private void RaiseCounts()
        {
            OnPropertyChanged(nameof(VesselCount));
            OnPropertyChanged(nameof(PositionedCount));
            OnPropertyChanged(nameof(NoVessels));
        }

        private void Tick()
        {
            var now = DateTime.UtcNow;
            var frames = _engine.FramesDecoded;
            var dt = (now - _lastFramesAt).TotalSeconds;
            if (dt >= 2)
            {
                _perSecond = (frames - _lastFrames) / dt;
                _lastFrames = frames; _lastFramesAt = now;
                OnPropertyChanged(nameof(PerSecondText));
                OnPropertyChanged(nameof(TotalMessages));
                OnPropertyChanged(nameof(RejectedCount));
                OnPropertyChanged(nameof(BurstsDetected));
                OnPropertyChanged(nameof(FrequencyErrorText));
                OnPropertyChanged(nameof(PositionedCount));
                foreach (var v in Vessels) v.Tick();
                _plotDirty = true;
            }
            if (_wasRunning && !_engine.IsRunning) OnStatusChanged();
            if (_plotDirty) { _plotDirty = false; PlotVersion++; }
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
    }
}
