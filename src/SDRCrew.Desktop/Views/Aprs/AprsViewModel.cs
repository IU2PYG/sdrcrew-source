using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Aprs;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Aprs
{
    public class AprsFrequencyOption
    {
        public AprsFrequencyOption(string label, double mhz) { Label = label; FrequencyMHz = mhz; }
        public string Label { get; }
        public double FrequencyMHz { get; }
    }

    /// <summary>A station (or object) heard on APRS, updated as new packets arrive; also what the map draws.</summary>
    public class AprsStation : ObservableObject, ITrackItem
    {
        private DateTime _lastHeard;
        private int _count;
        private string _symbolName = "", _details = "", _via = "", _kindText = "", _raw = "";
        private double? _lat, _lon, _course, _speed, _alt;
        private AprsWeather? _weather;
        private readonly List<(double Lat, double Lon)> _trail = new();

        public AprsStation(string name, bool isObject) { Name = name; IsObject = isObject; }

        public string Name { get; }
        public bool IsObject { get; }
        public char SymbolTable { get; private set; } = '/';
        public char SymbolCode { get; private set; } = ' ';
        public AprsCategory Category { get; private set; } = AprsCategory.Other;
        public string SymbolName { get => _symbolName; private set => Set(ref _symbolName, value); }
        public string Icon => AprsSymbols.Icon(SymbolTable, SymbolCode, Category);
        public Brush IconBrush { get { var b = new SolidColorBrush(MapColor) { Opacity = MapStale ? 0.5 : 1 }; b.Freeze(); return b; } }
        public string MapGlyph => Icon;
        public DateTime LastHeard { get => _lastHeard; private set { Set(ref _lastHeard, value); OnPropertyChanged(nameof(LastHeardText)); } }
        public int Count { get => _count; private set => Set(ref _count, value); }
        public string Details { get => _details; private set => Set(ref _details, value); }
        public string Via { get => _via; private set => Set(ref _via, value); }
        public string KindText { get => _kindText; private set => Set(ref _kindText, value); }
        public string Raw { get => _raw; private set => Set(ref _raw, value); }
        public double? Latitude { get => _lat; private set => Set(ref _lat, value); }
        public double? Longitude { get => _lon; private set => Set(ref _lon, value); }
        public double? CourseDeg => _course;
        public double? SpeedKmh => _speed;
        public double? AltitudeM => _alt;
        public AprsWeather? Weather => _weather;
        public bool HasPosition => _lat.HasValue && _lon.HasValue;

        public string LastHeardText => LastHeard.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        public string PositionText
        {
            get
            {
                if (!HasPosition) return "-";
                var inv = CultureInfo.InvariantCulture;
                return $"{Math.Abs(_lat!.Value).ToString("0.0000", inv)}°{(_lat >= 0 ? "N" : "S")} {Math.Abs(_lon!.Value).ToString("0.0000", inv)}°{(_lon >= 0 ? "E" : "W")}";
            }
        }

        public void Apply(AprsPacket p, string kindText, string details, bool usePosition = true, bool weakDetails = false)
        {
            Count++;
            LastHeard = p.Time;
            Via = p.Path;
            KindText = kindText;
            Raw = p.Raw;
            // a message says little about the station: it only fills the summary while nothing better is known
            if (details.Length > 0 && (!weakDetails || Details.Length == 0)) Details = details;
            if (usePosition && p.HasPosition)
            {
                Latitude = p.Latitude;
                Longitude = p.Longitude;
                _course = p.CourseDeg; _speed = p.SpeedKmh;
                if (p.AltitudeM.HasValue) _alt = p.AltitudeM;
                SymbolTable = p.SymbolTable;
                SymbolCode = p.SymbolCode;
                Category = IsObject && p.SymbolCode == ' ' ? AprsCategory.Object : AprsSymbols.Category(p.SymbolTable, p.SymbolCode);
                SymbolName = AprsSymbols.Name(p.SymbolTable, p.SymbolCode);
                OnPropertyChanged(nameof(Icon)); OnPropertyChanged(nameof(IconBrush)); OnPropertyChanged(nameof(MapGlyph));
                var last = _trail.Count > 0 ? _trail[^1] : default;
                if (_trail.Count == 0 || Math.Abs(last.Lat - p.Latitude!.Value) > 1e-4 || Math.Abs(last.Lon - p.Longitude!.Value) > 1e-4)
                {
                    _trail.Add((p.Latitude!.Value, p.Longitude!.Value));
                    if (_trail.Count > 40) _trail.RemoveAt(0);
                }
                OnPropertyChanged(nameof(PositionText));
                OnPropertyChanged(nameof(HasPosition));
                OnPropertyChanged(nameof(CourseDeg)); OnPropertyChanged(nameof(SpeedKmh)); OnPropertyChanged(nameof(AltitudeM));
            }
            if (usePosition && p.Weather != null) { _weather = p.Weather; OnPropertyChanged(nameof(Weather)); }
            if (IsObject && Category != AprsCategory.Weather) Category = AprsCategory.Object;
        }

        // ----- map -----
        public double? MapLat => _lat;
        public double? MapLon => _lon;
        public double? MapHeading => null;
        public string MapLabel => Name;
        public bool MapStale => DateTime.Now - _lastHeard > TimeSpan.FromMinutes(45);
        public IReadOnlyList<(double Lat, double Lon)> MapTrail => _trail;

        public TrackShape MapShape => Category switch
        {
            AprsCategory.Infrastructure => TrackShape.Square,
            AprsCategory.Object => TrackShape.Diamond,
            _ => TrackShape.Dot,
        };

        public Color MapColor => Category switch
        {
            AprsCategory.Fixed => Color.FromRgb(0x3b, 0x9e, 0xff),
            AprsCategory.Mobile => Color.FromRgb(0xf5, 0xa6, 0x23),
            AprsCategory.Infrastructure => Color.FromRgb(0x2e, 0xcc, 0x71),
            AprsCategory.Weather => Color.FromRgb(0x22, 0xd3, 0xee),
            AprsCategory.Object => Color.FromRgb(0xa7, 0x8b, 0xfa),
            _ => Color.FromRgb(0x84, 0x94, 0xac),
        };
    }

    public class AprsPacketRow
    {
        public AprsPacketRow(AprsPacket packet, string kindText, string details) { Packet = packet; KindText = kindText; DetailsText = details; }
        public AprsPacket Packet { get; }
        public string KindText { get; }
        public string DetailsText { get; }
        public string TimeText => Packet.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string FromText => Packet.Source;
    }

    public class AprsViewModel : ObservableObject
    {
        private const int MaxPackets = 500;
        private const int MaxStations = 1000;

        private readonly ModuleManager _manager;
        private readonly AprsEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly AprsSettings _settings;
        private readonly Dictionary<string, AprsStation> _byName = new(StringComparer.OrdinalIgnoreCase);
        private readonly DispatcherTimer _clock;
        private bool _plotDirty, _wasRunning, _centeredOnce;

        private DeviceInfo? _selectedDevice;
        private AprsFrequencyOption _selectedFrequency;
        private string _frequencyText, _ppmText;
        private int _gainIndex;
        private AprsStation? _selected;
        private double _audioLevel;
        private int _plotVersion;
        private int _packetCount;

        public event Action<AprsStation>? CenterRequested;

        public AprsViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Aprs;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _settings = _engine.SettingsStore.Load();

            Frequencies = new List<AprsFrequencyOption>
            {
                new(Res.Strings.Aprs_FreqEurope, 144.800),
                new(Res.Strings.Aprs_FreqNorthAmerica, 144.390),
                new(Res.Strings.Aprs_FreqAustralia, 145.175),
                new(Res.Strings.Aprs_FreqJapan, 144.640),
                new(Res.Strings.Aprs_FreqBrazil, 145.570),
                new(Res.Strings.Aprs_FreqNewZealand, 144.575),
                new(Res.Strings.Aprs_FreqIss, 145.825),
                new(Res.Strings.Aprs_FreqCustom, 0),
            };
            _frequencyText = _settings.FrequencyMHz.ToString("0.000", CultureInfo.InvariantCulture);
            _selectedFrequency = Frequencies.FirstOrDefault(f => Math.Abs(f.FrequencyMHz - _settings.FrequencyMHz) < 0.0005) ?? Frequencies[^1];
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_settings.GainTenthsDb);

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopAprs(), () => _engine.IsRunning);
            ClearCommand = new RelayCommand(Clear);

            _wasRunning = _engine.IsRunning;
            _engine.PacketReceived += p => _dispatcher.BeginInvoke(() => OnPacket(p));
            _engine.StatusChanged += () => _dispatcher.BeginInvoke(OnStatusChanged);

            _ = LoadDevicesAsync();
            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();
        }

        public IReadOnlyList<AprsFrequencyOption> Frequencies { get; }
        public ObservableCollection<AprsStation> Stations { get; } = new();
        public ObservableCollection<AprsPacketRow> Packets { get; } = new();
        public ObservableCollection<DeviceInfo> Devices { get; } = new();

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ClearCommand { get; }

        public bool IsLive => _engine.IsRunning;
        public string StatusLabel => _engine.IsRunning ? Res.Strings.Common_ReceptionActive
            : _engine.LastError != null ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, _engine.LastError) : Res.Strings.Common_NotStarted;
        public double AudioLevel { get => _audioLevel; private set => Set(ref _audioLevel, value); }
        public int PacketCount { get => _packetCount; private set => Set(ref _packetCount, value); }
        public int StationCount => Stations.Count;
        public bool HasStations => Stations.Count > 0;
        public int PlotVersion { get => _plotVersion; private set => Set(ref _plotVersion, value); }
        public bool IsCustomFrequency => _selectedFrequency.FrequencyMHz == 0;

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _settings.DeviceIndex = value.Index; Save(); } }
        }

        public AprsFrequencyOption SelectedFrequency
        {
            get => _selectedFrequency;
            set
            {
                if (value == null || !Set(ref _selectedFrequency, value)) return;
                if (value.FrequencyMHz > 0) FrequencyText = value.FrequencyMHz.ToString("0.000", CultureInfo.InvariantCulture);
                OnPropertyChanged(nameof(IsCustomFrequency));
            }
        }

        public string FrequencyText
        {
            get => _frequencyText;
            set
            {
                if (!Set(ref _frequencyText, value ?? "")) return;
                if (double.TryParse(_frequencyText.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) && mhz is >= 30 and <= 1700)
                {
                    _settings.FrequencyMHz = mhz;
                    Save();
                    var match = Frequencies.FirstOrDefault(f => Math.Abs(f.FrequencyMHz - mhz) < 0.0005) ?? Frequencies[^1];
                    if (!ReferenceEquals(match, _selectedFrequency)) { _selectedFrequency = match; OnPropertyChanged(nameof(SelectedFrequency)); OnPropertyChanged(nameof(IsCustomFrequency)); }
                }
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

        public AprsStation? SelectedStation
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectionTitle));
                OnPropertyChanged(nameof(SelectionText));
                if (value != null && value.HasPosition) CenterRequested?.Invoke(value);
                _plotDirty = true;
            }
        }

        public bool HasSelection => _selected != null;
        public string SelectionTitle => _selected == null ? "" : _selected.IsObject ? $"{_selected.Name}  ({Res.Strings.Aprs_Object})" : _selected.Name;
        public string SelectionText => _selected == null ? "" : Describe(_selected);

        private void Save() => _engine.SettingsStore.Save(_settings);

        // ----- commands -----
        private async System.Threading.Tasks.Task StartAsync()
        {
            try
            {
                // re-read the receivers just before starting: the list is only refilled when the status changes, so after swapping the
                // RTL dongle for an SDRplay it would still hold the old index 0 ("no RTL-SDR plugged in", seen with an RSP1A user)
                await LoadDevicesAsync();
                await _manager.StartAprsAsync(_selectedDevice?.Index ?? _settings.DeviceIndex);
            }
            catch (Exception ex)
            {
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Aprs_StartError, ex.Message), "APRS", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            OnStatusChanged();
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
            Stations.Clear();
            Packets.Clear();
            _byName.Clear();
            PacketCount = 0;
            SelectedStation = null;
            OnPropertyChanged(nameof(StationCount));
            OnPropertyChanged(nameof(HasStations));
            _plotDirty = true;
        }

        private void Tick()
        {
            AudioLevel = _engine.IsRunning ? Math.Min(1.0, _engine.AudioLevel) : 0;
            if (_wasRunning && !_engine.IsRunning) OnStatusChanged();
            if (_plotDirty) { _plotDirty = false; PlotVersion++; }
        }

        // ----- packets -----
        public void AddPacket(AprsPacket p) => OnPacket(p);

        private void OnPacket(AprsPacket p)
        {
            var kind = KindText(p.Kind);
            var details = DetailsOf(p);
            Packets.Insert(0, new AprsPacketRow(p, kind, details));
            while (Packets.Count > MaxPackets) Packets.RemoveAt(Packets.Count - 1);
            PacketCount++;

            // the sender is a station; an object or item is its own entry (it has its own position and symbol)
            var isObject = p.Kind is AprsKind.Object or AprsKind.Item && !string.Equals(p.Name, p.Source, StringComparison.OrdinalIgnoreCase);
            Touch(p.Source, false, p, kind, isObject ? "" : details, usePosition: !isObject);
            if (isObject) Touch(p.Name, true, p, kind, details, usePosition: true);
            _plotDirty = true;
        }

        private void Touch(string name, bool isObject, AprsPacket p, string kind, string details, bool usePosition)
        {
            if (!_byName.TryGetValue(name, out var st))
            {
                if (Stations.Count >= MaxStations) { var oldest = Stations[^1]; Stations.RemoveAt(Stations.Count - 1); _byName.Remove(oldest.Name); }
                st = new AprsStation(name, isObject);
                _byName[name] = st;
                SDRCrew.Web.Services.Diary.Diary.AddOnce("aprs-" + name, SDRCrew.Web.Services.Diary.DiaryKind.Station, name, kind);
                Stations.Insert(0, st);
                OnPropertyChanged(nameof(StationCount));
                OnPropertyChanged(nameof(HasStations));
            }
            else
            {
                var i = Stations.IndexOf(st);
                if (i > 0) Stations.Move(i, 0);
            }
            st.Apply(p, kind, details, usePosition, weakDetails: p.Kind == AprsKind.Message);
            if (!_centeredOnce && st.HasPosition) { _centeredOnce = true; CenterRequested?.Invoke(st); }
            if (ReferenceEquals(st, _selected)) OnPropertyChanged(nameof(SelectionText));
        }

        public static string KindText(AprsKind k) => k switch
        {
            AprsKind.Position => Res.Strings.Aprs_KindPosition,
            AprsKind.MicE => Res.Strings.Aprs_KindMicE,
            AprsKind.Message => Res.Strings.Aprs_KindMessage,
            AprsKind.Object => Res.Strings.Aprs_KindObject,
            AprsKind.Item => Res.Strings.Aprs_KindItem,
            AprsKind.Weather => Res.Strings.Aprs_KindWeather,
            AprsKind.Status => Res.Strings.Aprs_KindStatus,
            AprsKind.Telemetry => Res.Strings.Aprs_KindTelemetry,
            AprsKind.ThirdParty => Res.Strings.Aprs_KindThirdParty,
            _ => Res.Strings.Aprs_KindOther,
        };

        public static string DetailsOf(AprsPacket p)
        {
            var inv = CultureInfo.InvariantCulture;
            var parts = new List<string>();
            switch (p.Kind)
            {
                case AprsKind.Message:
                    parts.Add($"→ {p.MessageTo}: {p.MessageText}");
                    break;
                case AprsKind.Weather when p.Weather is { } w:
                    parts.Add(WeatherText(w));
                    if (p.HasPosition) parts.Add(Position(p));
                    break;
                default:
                    if (p.HasPosition) parts.Add(Position(p));
                    if (p.SpeedKmh is > 0.5 && p.CourseDeg.HasValue) parts.Add($"{p.SpeedKmh.Value.ToString("0", inv)} km/h {p.CourseDeg.Value.ToString("0", inv)}°");
                    if (p.AltitudeM.HasValue) parts.Add($"{p.AltitudeM.Value.ToString("0", inv)} m");
                    if (p.Comment.Length > 0) parts.Add(p.Comment);
                    break;
            }
            return string.Join(" · ", parts);
        }

        private static string Position(AprsPacket p) =>
            $"{p.Latitude!.Value.ToString("0.0000", CultureInfo.InvariantCulture)}, {p.Longitude!.Value.ToString("0.0000", CultureInfo.InvariantCulture)}";

        public static string WeatherText(AprsWeather w)
        {
            var inv = CultureInfo.InvariantCulture;
            var parts = new List<string>();
            if (w.TempC.HasValue) parts.Add($"{w.TempC.Value.ToString("0.0", inv)} °C");
            if (w.HumidityPct.HasValue) parts.Add($"{w.HumidityPct.Value.ToString("0", inv)} %");
            if (w.PressureHpa.HasValue) parts.Add($"{w.PressureHpa.Value.ToString("0.0", inv)} hPa");
            if (w.WindSpeedMs.HasValue)
                parts.Add($"{Res.Strings.Aprs_Wind} {w.WindSpeedMs.Value.ToString("0.0", inv)} m/s{(w.WindDirDeg.HasValue ? " " + w.WindDirDeg.Value.ToString("0", inv) + "°" : "")}");
            if (w.GustMs.HasValue) parts.Add($"{Res.Strings.Aprs_Gust} {w.GustMs.Value.ToString("0.0", inv)} m/s");
            if (w.RainLastHourMm is > 0) parts.Add($"{Res.Strings.Aprs_Rain} {w.RainLastHourMm.Value.ToString("0.0", inv)} mm/h");
            return string.Join(" · ", parts);
        }

        private static string Describe(AprsStation s)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            void Line(string label, string value) { if (value.Length > 0) sb.AppendLine($"{label}: {value}"); }
            Line(Res.Strings.Aprs_Symbol, s.SymbolName);
            Line(Res.Strings.Aprs_Position, s.HasPosition ? s.PositionText : "");
            if (s.SpeedKmh is > 0.5) Line(Res.Strings.Aprs_Speed, $"{s.SpeedKmh.Value.ToString("0", inv)} km/h" + (s.CourseDeg.HasValue ? $", {s.CourseDeg.Value.ToString("0", inv)}°" : ""));
            if (s.AltitudeM.HasValue) Line(Res.Strings.Aprs_Altitude, $"{s.AltitudeM.Value.ToString("0", inv)} m");
            if (s.Weather != null) Line(Res.Strings.Aprs_KindWeather, WeatherText(s.Weather));
            Line(Res.Strings.Aprs_Path, s.Via);
            Line(Res.Strings.Aprs_Packets, s.Count.ToString(inv));
            if (s.Details.Length > 0) sb.AppendLine(s.Details);
            sb.AppendLine();
            sb.Append(s.Raw);
            return sb.ToString();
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

        // ----- demo (dev aid) -----
        public void LoadDemo()
        {
            var samples = new[]
            {
                "IZ4ABC-9>APRS,WIDE1-1*,WIDE2-1:!4451.32N/01051.11E>123/045/A=000312Test mobile",
                "IW2XYZ>APRS,TCPIP*:=4530.50N/00912.25E-Casa QTH",
                "IK1AAA-10>APDW16,WIDE2-1:@092345z4403.30N/00747.10E#Digipeater",
                "IQ3WX-1>APRS:!4600.00N/01100.00E_220/004g005t077r000p000h50b10132Meteo",
                "IZ4ABC-9>APRS::IU2PYG   :Ciao dal mobile{12",
                "IR4X>APRS,WIDE1-1:;LEADER   *092345z4403.50N/01201.75E>088/036",
                "IQ1BOAT>APRS:!4420.10N/00855.20Es090/005Barca",
                "IW4HELI>APRS:!4430.00N/01120.50EX Elicottero",
                "IR2REP>APRS:!4530.80N/01010.80Er145.600 ripetitore",
                "IU4BALL>APRS:!4510.00N/01150.00EO pallone sonda",
                "IZ2AMB>APRS:!4535.10N/00915.10Ea ambulanza",
                "IK2BIKE>APRS:!4525.50N/00920.20Eb bicicletta",
                "IN3PLANE>APRS:!4600.10N/01120.20E'Aereo",
                "IW1HOTEL>APRS:!4400.20N/00805.30EH Hotel",
            };
            foreach (var s in samples)
            {
                var colon = s.IndexOf(':');
                var head = s[..colon].Split('>', ',');
                var frame = new Ax25Frame
                {
                    Source = head[0], Destination = head[1], Digipeaters = head.Skip(2).ToList(),
                    Info = Encoding.Latin1.GetBytes(s[(colon + 1)..]),
                };
                OnPacket(AprsParser.Parse(frame, DateTime.Now));
            }
        }
    }
}
