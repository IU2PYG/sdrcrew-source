using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Rtl433;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Rtl433
{
    public static class Rtl433Text
    {
        public static readonly Dictionary<string, string> CategoryLabel = new()
        {
            ["temp-humidity"] = Res.Strings.Rtl433_CategoryTempHumidity,
            ["rain"] = Res.Strings.Rtl433_CategoryRain,
            ["motion"] = Res.Strings.Rtl433_CategoryMotion,
            ["door"] = Res.Strings.Rtl433_CategoryDoor,
            ["leak"] = Res.Strings.Rtl433_CategoryLeak,
            ["air"] = Res.Strings.Rtl433_CategoryAir,
            ["tpms"] = Res.Strings.Rtl433_CategoryTpms,
            ["remote"] = Res.Strings.Rtl433_CategoryRemote,
            ["energy"] = Res.Strings.Rtl433_CategoryEnergy,
            ["water"] = Res.Strings.Rtl433_CategoryWater,
            ["safety"] = Res.Strings.Rtl433_CategorySafety,
            ["tank"] = Res.Strings.Rtl433_CategoryTank,
            ["scale"] = Res.Strings.Rtl433_CategoryScale,
            ["pool"] = Res.Strings.Rtl433_CategoryPool,
            ["generic"] = Res.Strings.Rtl433_CategoryGeneric,
        };

        public static string Label(string category) => CategoryLabel.TryGetValue(category, out var l) ? l : category;

        public static string Relative(DateTime t)
        {
            var mins = (int)Math.Floor((DateTime.Now - t).TotalMinutes);
            if (mins < 1) return Res.Strings.Rtl433_RelativeNow;
            if (mins < 60) return string.Format(CultureInfo.InvariantCulture, Res.Strings.Rtl433_RelativeMinutesAgo, mins);
            var hours = mins / 60;
            if (hours < 24) return string.Format(CultureInfo.InvariantCulture, Res.Strings.Rtl433_RelativeHoursAgo, hours);
            return string.Format(CultureInfo.InvariantCulture, Res.Strings.Rtl433_RelativeDaysAgo, hours / 24);
        }

        public static string Stamp(DateTime t) => t.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.GetCultureInfo("it-IT"));

        public static string Summary(Rtl433Reading? r)
        {
            if (r == null) return "";
            if (r.Model == SDRCrew.Web.Services.Rtl433.WmbusInfo.Model) return SDRCrew.Web.Services.Rtl433.WmbusInfo.Summary(r);
            var parts = new List<string>();
            var inv = CultureInfo.InvariantCulture;
            if (r.TemperatureC.HasValue) parts.Add($"{r.TemperatureC.Value.ToString("0.0", inv)} °C");
            if (r.Humidity.HasValue) parts.Add($"{r.Humidity.Value.ToString("0", inv)}{Res.Strings.Rtl433_SummaryHumiditySuffix}");
            if (r.PressureKPa.HasValue) parts.Add($"{r.PressureKPa.Value.ToString("0.0", inv)} kPa");
            if (r.PressureHPa.HasValue) parts.Add($"{r.PressureHPa.Value.ToString("0.0", inv)} hPa");
            if (r.WindAvgKmH.HasValue) parts.Add(string.Format(inv, Res.Strings.Rtl433_SummaryWindPrefix, r.WindAvgKmH.Value.ToString("0.0", inv)));
            if (r.RainMm.HasValue) parts.Add(string.Format(inv, Res.Strings.Rtl433_SummaryRainPrefix, r.RainMm.Value.ToString("0.0", inv)));
            if (r.BatteryOk.HasValue) parts.Add(r.BatteryOk.Value >= 1 ? Res.Strings.Rtl433_SummaryBatteryOk : Res.Strings.Rtl433_SummaryBatteryLow);
            return parts.Count > 0 ? string.Join("  ·  ", parts) : Res.Strings.Rtl433_SummaryEmpty;
        }
    }

    public class DeviceItem : ObservableObject
    {
        public Rtl433DeviceState State { get; }
        public DrawingImage Icon { get; private set; }

        public DeviceItem(Rtl433DeviceState state)
        {
            State = state;
            Icon = MakeIcon();
        }

        public string Key => State.DeviceKey;
        public string Category => Rtl433Catalog.Lookup(State.Model).Category;
        public string Name => State.DisplayName;
        public string Meta => !string.IsNullOrWhiteSpace(State.Location) ? State.Location! : Rtl433Text.Summary(State.LastReading) is { Length: > 0 } s ? s : State.Model;
        public string RelativeTime => Rtl433Text.Relative(State.LastSeen);
        public DateTime LastSeen => State.LastSeen;

        private DrawingImage MakeIcon() => CategoryIcons.ForCategory(Category, (Brush)Application.Current.FindResource("Accent2Brush"));

        public void Refresh()
        {
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(Meta));
            OnPropertyChanged(nameof(RelativeTime));
            OnPropertyChanged(nameof(LastSeen));
        }

        public void RefreshTime() => OnPropertyChanged(nameof(RelativeTime));
    }

    public class CategoryOption : ObservableObject
    {
        private string _label;
        public CategoryOption(string key, string label) { Key = key; _label = label; }
        public string Key { get; }
        public string Label { get => _label; set => Set(ref _label, value); }
    }

    public record MetricTile(DrawingImage Icon, Brush BadgeBackground, string Label, string Value, Brush ValueBrush, string? Sub);

    public record RecentRow(string Time, string Temp, string Hum, string Rain, string Rssi);

    public class DeviceDetail
    {
        public string Id { get; init; } = "-";
        public string LastAgo { get; init; } = "";
        public string FirstAgo { get; init; } = "";
        public string LastType { get; init; } = "-";
        public string Rssi { get; init; } = "-";
        public string Freq { get; init; } = "-";
        public string LastTime { get; init; } = "-";
        public string FirstType { get; init; } = "-";
        public string Model { get; init; } = "-";
        public string Manufacturer { get; init; } = "-";
        public string SearchUrl { get; init; } = "";
        public DrawingImage CatalogIcon { get; init; } = null!;
        public string CatalogTitle { get; init; } = "-";
        public string CatalogDescription { get; init; } = "";
        public string? Modulation { get; init; }
        public IReadOnlyList<string> DataFields { get; init; } = Array.Empty<string>();
        public IReadOnlyList<MetricTile> Metrics { get; init; } = Array.Empty<MetricTile>();
        public string MetricsEmptyText { get; init; } = "";
        public IReadOnlyList<HistoryPoint> History { get; init; } = Array.Empty<HistoryPoint>();
        public IReadOnlyList<RecentRow> Recent { get; init; } = Array.Empty<RecentRow>();
        public string RawJson { get; init; } = "";
        public bool HasModulation => !string.IsNullOrEmpty(Modulation);
        public bool HasDataFields => DataFields.Count > 0;
        public bool HasMetrics => Metrics.Count > 0;
    }

    public class UnknownSignalItem : ObservableObject
    {
        private readonly Action<UnknownSignalItem> _persist;
        private string _label;

        public UnknownSignalItem(Rtl433UnknownSignal signal, string label, Action<UnknownSignalItem> persist)
        {
            Signal = signal;
            _label = label;
            _persist = persist;
        }

        public Rtl433UnknownSignal Signal { get; }
        public string TimeText => Signal.Time.ToString("HH:mm:ss", CultureInfo.GetCultureInfo("it-IT"));
        public string ModulationGuess => Signal.ModulationGuess ?? "";
        public string Key => Signal.Time.Ticks.ToString(CultureInfo.InvariantCulture);

        public string Label
        {
            get => _label;
            set { if (Set(ref _label, value ?? "")) _persist(this); }
        }
    }

    public class Rtl433ViewModel : ObservableObject
    {
        private const int MaxUnknownSignals = 50;
        private const int MaxLogLines = 500;

        private readonly ModuleManager _manager;
        private readonly Rtl433Engine _engine;
        private readonly Dispatcher _dispatcher;
        private readonly ObservableCollection<DeviceItem> _devices = new();
        private readonly Dictionary<string, DeviceItem> _byKey = new();
        private readonly string _labelsPath = Path.Combine(Rtl433SettingsStore.AppDataDir, "rtl433_unknown_labels.json");
        private readonly Dictionary<string, string> _labels;
        private readonly DispatcherTimer _clock;

        private string _search = "";
        private CategoryOption _selectedCategory;
        private DeviceItem? _selectedDevice;
        private DeviceDetail? _detail;
        private double _rangeHours = 24;
        private bool _logOpen;
        private readonly Rtl433Settings _settings;
        private readonly DeviceEnumerator _enumerator;
        private string _frequencyText, _extraArgumentsText, _recordingFolderText, _signalFilter, _ppmText;
        private DeviceInfo? _selectedDongle;
        private int _gainIndex;

        public Rtl433ViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Rtl433;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _settings = _engine.SettingsStore.Load();
            _frequencyText = _settings.Frequency;
            _gainIndex = NearestGainIndex(_settings.Gain);
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);
            _extraArgumentsText = _settings.ExtraArguments;
            _recordingFolderText = _settings.RecordingFolder;
            _signalFilter = string.IsNullOrWhiteSpace(_settings.RecordingSignalFilter) ? "unknown" : _settings.RecordingSignalFilter;

            _labels = LoadLabels();
            AllCategories = new CategoryOption("", Res.Strings.Rtl433_AllCategories);
            _selectedCategory = AllCategories;
            Categories.Add(AllCategories);

            DevicesView = new ListCollectionView(_devices);
            DevicesView.SortDescriptions.Add(new SortDescription(nameof(DeviceItem.LastSeen), ListSortDirection.Descending));
            DevicesView.IsLiveSorting = true;
            DevicesView.LiveSortingProperties.Add(nameof(DeviceItem.LastSeen));
            DevicesView.Filter = FilterDevice;

            StartCommand = new RelayCommand(StartMonitor, () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopRtl433(), () => _engine.IsRunning);
            StartIqRecordingCommand = new RelayCommand(() =>
            {
                if (_engine.IsRunning)
                    AppMessageBox.Show(Owner, Res.Strings.Rtl433_StopMonitorFirstDialog,
                        "433/868 MHz", MessageBoxButton.OK, MessageBoxImage.Information);
                else StartRecording();
            });
            UnknownSignalsCommand = new RelayCommand(OpenUnknownSignals);
            RenameCommand = new RelayCommand(Rename, () => SelectedDevice != null);
            ExportCsvCommand = new RelayCommand(() => Export(csv: true), () => SelectedDevice != null);
            ExportJsonCommand = new RelayCommand(() => Export(csv: false), () => SelectedDevice != null);
            RawJsonCommand = new RelayCommand(ShowRawJson, () => Detail != null && !string.IsNullOrEmpty(Detail.RawJson));
            ToggleLogCommand = new RelayCommand(() => LogOpen = !LogOpen);
            OpenSearchCommand = new RelayCommand(() =>
            {
                if (Detail is { SearchUrl.Length: > 0 })
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Detail.SearchUrl) { UseShellExecute = true }); } catch { }
            });

            // Devices seen before this view was created (e.g. the app kept running while another
            // tab was in front) are shown straight away.
            foreach (var state in _engine.Devices.GetAll()) AddOrUpdate(state);
            RebuildCategories();

            _engine.ReadingReceived += OnReadingReceived;
            _engine.LogLine += OnLogLine;
            _engine.UnknownSignalDetected += OnUnknownSignal;
            _engine.StatusChanged += OnStatusChanged;

            _ = LoadDongleDevicesAsync();

            _clock = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, __) => TickClock(), dispatcher);
            _clock.Start();
        }

        private async System.Threading.Tasks.Task LoadDongleDevicesAsync()
        {
            var busy = _manager.GetAssignments().Keys.ToHashSet();
            busy.UnionWith(RtlTcpHub.Instance.HeldDevices);
            var list = await _enumerator.EnumerateAsync(busy);
            _dispatcher.Invoke(() =>
            {
                Dongles.Clear();
                foreach (var d in list) Dongles.Add(d);
                _selectedDongle = DevicePicker.Pick(Dongles, _settings.DeviceIndex);
                OnPropertyChanged(nameof(SelectedDongle));
            });
        }

        // ----- bindable state -----
        public ObservableCollection<DeviceInfo> Dongles { get; } = new();
        public ListCollectionView DevicesView { get; }
        public CategoryOption AllCategories { get; }
        public ObservableCollection<CategoryOption> Categories { get; } = new();
        public ObservableCollection<string> LogLines { get; } = new();
        public ObservableCollection<UnknownSignalItem> UnknownSignals { get; } = new();

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand StartIqRecordingCommand { get; }
        public ICommand UnknownSignalsCommand { get; }
        public ICommand RenameCommand { get; }
        public ICommand ExportCsvCommand { get; }
        public ICommand ExportJsonCommand { get; }
        public ICommand RawJsonCommand { get; }
        public ICommand ToggleLogCommand { get; }
        public ICommand OpenSearchCommand { get; }

        public int DeviceCount => _devices.Count;
        public bool HasDevices => _devices.Count > 0;
        public string EmptyHint => _devices.Count == 0
            ? Res.Strings.Rtl433_EmptyNoSensorsYet
            : Res.Strings.Rtl433_EmptyNoMatch;
        public bool ShowEmptyHint => DevicesView.IsEmpty;

        public bool IsLive => _engine.IsRunning;
        // _engine.StatusText comes straight from the SDRCrew.Web engine layer, which has no access
        // to Desktop's resx strings (see Voce digitale's OnSweepStatus for the same situation) - it
        // stays Italian-only for now when the scanner itself isn't running.
        public string StatusLabel => _engine.IsRunning
            ? (_engine.CurrentMode == Rtl433CaptureMode.RawRecording ? Res.Strings.Rtl433_StatusRecordingActive : Res.Strings.Common_ReceptionActive)
            : _engine.StatusText;
        public string FrequencyLabel
        {
            get
            {
                var f = (_engine.SettingsStore.Load().Frequency ?? "").Split('@')[0];
                return double.TryParse(f.TrimEnd('M', 'm'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
                    ? $"{n.ToString("0.000", CultureInfo.InvariantCulture)} MHz" : f;
            }
        }

        public string FrequencyText
        {
            get => _frequencyText;
            set
            {
                if (!Set(ref _frequencyText, value ?? "")) return;
                _settings.Frequency = string.IsNullOrWhiteSpace(_frequencyText) ? "433.92M" : _frequencyText.Trim();
                Save();
                OnPropertyChanged(nameof(FrequencyLabel));
            }
        }

        // "frequency@sample rate": 868.95M@1200k and 868.3M@1000k are the Wireless M-Bus (utility meters) modes T/C and S
        public string[] FrequencyPresets { get; } = { "433.92M", "868.3M", "868.95M@1200k", "868.3M@1000k", "315M" };

        public DeviceInfo? SelectedDongle
        {
            get => _selectedDongle;
            set { if (Set(ref _selectedDongle, value) && value != null) { _settings.DeviceIndex = value.Index; Save(); } }
        }

        public bool TunerAgc
        {
            get => _settings.Gain.Equals("auto", StringComparison.OrdinalIgnoreCase);
            set
            {
                if (TunerAgc == value) return;
                _settings.Gain = value ? "auto" : (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture);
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
                _settings.Gain = (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture);
                OnPropertyChanged(nameof(GainLabel));
                Save();
            }
        }

        public string GainLabel => (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";

        public string PpmText
        {
            get => _ppmText;
            set { if (Set(ref _ppmText, value ?? "") && int.TryParse(_ppmText.Trim(), out var p)) { _settings.PpmError = Math.Clamp(p, -200, 200); Save(); } }
        }

        private static int NearestGainIndex(string gain)
        {
            var steps = SpectrumEngine.TunerGainStepsTenthsDb;
            if (!double.TryParse(gain?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var db))
                return 0;
            var tenths = (int)Math.Round(db * 10);
            var best = 0; var bestDiff = int.MaxValue;
            for (var i = 0; i < steps.Length; i++)
            {
                var diff = Math.Abs(steps[i] - tenths);
                if (diff < bestDiff) { bestDiff = diff; best = i; }
            }
            return best;
        }

        public bool EnablePulseAnalyzer
        {
            get => _settings.EnablePulseAnalyzer;
            set { if (_settings.EnablePulseAnalyzer != value) { _settings.EnablePulseAnalyzer = value; OnPropertyChanged(); Save(); } }
        }

        public bool NativeAllDecoders
        {
            get => _settings.NativeAllDecoders;
            set { if (_settings.NativeAllDecoders != value) { _settings.NativeAllDecoders = value; OnPropertyChanged(); Save(); } }
        }
        public bool NativeLora
        {
            get => _settings.NativeLora;
            set { if (_settings.NativeLora != value) { _settings.NativeLora = value; OnPropertyChanged(); Save(); } }
        }
        public string NativeLoraLabel => SDRCrew.Web.Loc.T("Ascolta anche i pacchetti LoRa (Cotech 36-9231, LoRaWAN)", "Also listen for LoRa packets (Cotech 36-9231, LoRaWAN)");
        public string NativeLoraHelp => SDRCrew.Web.Loc.T("Richiede almeno 1 MS/s e impegna molto il processore: usalo solo se serve. Centra la frequenza sul canale (es. 868.35M per la stazione Cotech).", "Needs at least 1 MS/s and keeps the processor busy: use it only when needed. Centre the frequency on the channel (e.g. 868.35M for the Cotech station).");
        public string NativeAllLabel => SDRCrew.Web.Loc.T("Attiva anche i decoder spenti di serie (generici e quelli che si sovrappongono)", "Also switch on the decoders that are off by default (generic ones and those that overlap)");
        public string NativeAllHelp => SDRCrew.Web.Loc.T("Come in rtl_433 sono spenti perche' danno piu' falsi allarmi: attivali per vedere ogni dispositivo che il programma conosce (circa 80 telecomandi, campanelli e sensori generici in piu').", "Like in rtl_433 they are off because they give more false alarms: switch them on to see every device the program knows (about 80 more remotes, doorbells and generic sensors).");

        public string LoraWanKeysText
        {
            get => _settings.LoraWanKeys ?? "";
            set { var v = (value ?? "").Trim(); if (_settings.LoraWanKeys != v) { _settings.LoraWanKeys = v; OnPropertyChanged(); Save(); } }
        }
        public string LoraWanKeysLabel => SDRCrew.Web.Loc.T("Chiavi LoRaWAN (facoltative)", "LoRaWAN keys (optional)");
        public string LoraWanKeysHelp => SDRCrew.Web.Loc.T("Per verificare il MIC e decifrare i dati dei tuoi dispositivi LoRaWAN, e per i sensori ELSYS ERS: nwkskey=…,appskey=…,devaddr=… (32 cifre esadecimali per le chiavi; appkey=… per i messaggi di join; port=5 per ELSYS). Un dispositivo per ogni ';'. Serve la ricezione LoRa attiva.", "To check the MIC and decrypt the data of your LoRaWAN devices, and for the ELSYS ERS sensors: nwkskey=…,appskey=…,devaddr=… (32 hex digits for the keys; appkey=… for join messages; port=5 for ELSYS). One device per ';'. Needs LoRa reception on.");
        public string VivintSeedsText
        {
            get => _settings.VivintSeeds ?? "";
            set { var v = (value ?? "").Trim(); if (_settings.VivintSeeds != v) { _settings.VivintSeeds = v; OnPropertyChanged(); Save(); } }
        }
        public string VivintSeedsLabel => SDRCrew.Web.Loc.T("Codici dei sensori Vivint (porta/finestra)", "Vivint door/window sensor codes");
        public string VivintSeedsHelp => SDRCrew.Web.Loc.T("Facoltativo. Senza codice si vede ogni sensore ma non se e' aperto o chiuso. Formato: 0019-0507610=05c9, 0019-0507743=dda9 (il numero stampato sul sensore e il suo codice segreto a 16 bit, fino a 8).", "Optional. Without a code every sensor is seen but not whether it is open or closed. Format: 0019-0507610=05c9, 0019-0507743=dda9 (the number printed on the sensor and its 16-bit secret code, up to 8).");
        public bool HighSensitivity
        {
            get => _settings.HighSensitivity;
            set { if (_settings.HighSensitivity != value) { _settings.HighSensitivity = value; OnPropertyChanged(); Save(); } }
        }

        public string ExtraArgumentsText
        {
            get => _extraArgumentsText;
            set { if (Set(ref _extraArgumentsText, value ?? "")) { _settings.ExtraArguments = _extraArgumentsText.Trim(); Save(); } }
        }

        public string RecordingFolderText
        {
            get => _recordingFolderText;
            set { if (Set(ref _recordingFolderText, value ?? "")) { _settings.RecordingFolder = _recordingFolderText.Trim(); Save(); } }
        }

        public string[] SignalFilterOptions { get; } = { "unknown", "all", "known" };

        public string SignalFilter
        {
            get => _signalFilter;
            set
            {
                if (!Set(ref _signalFilter, string.IsNullOrWhiteSpace(value) ? "unknown" : value)) return;
                _settings.RecordingSignalFilter = _signalFilter;
                Save();
            }
        }

        private void Save() => _engine.SettingsStore.Save(_settings);

        public int UnknownCount => UnknownSignals.Count;
        public string UnknownBadge => UnknownSignals.Count > 99 ? "99+" : UnknownSignals.Count.ToString();
        public bool HasUnknownSignals => UnknownSignals.Count > 0;

        public string Search
        {
            get => _search;
            set { if (Set(ref _search, value ?? "")) RefreshFilter(); }
        }

        public CategoryOption SelectedCategory
        {
            get => _selectedCategory;
            set { if (value != null && Set(ref _selectedCategory, value)) RefreshFilter(); }
        }

        public DeviceItem? SelectedDevice
        {
            get => _selectedDevice;
            set
            {
                if (!Set(ref _selectedDevice, value)) return;
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(NoSelection));
                RebuildDetail();
            }
        }

        public bool HasSelection => _selectedDevice != null;
        public bool NoSelection => _selectedDevice == null;

        public DeviceDetail? Detail
        {
            get => _detail;
            private set => Set(ref _detail, value);
        }

        public double RangeHours
        {
            get => _rangeHours;
            set
            {
                if (Set(ref _rangeHours, value))
                {
                    OnPropertyChanged(nameof(IsRange24));
                    OnPropertyChanged(nameof(IsRange7d));
                    OnPropertyChanged(nameof(IsRange30d));
                }
            }
        }

        public bool IsRange24 { get => _rangeHours == 24; set { if (value) RangeHours = 24; } }
        public bool IsRange7d { get => _rangeHours == 168; set { if (value) RangeHours = 168; } }
        public bool IsRange30d { get => _rangeHours == 720; set { if (value) RangeHours = 720; } }

        public bool LogOpen
        {
            get => _logOpen;
            set { if (Set(ref _logOpen, value)) OnPropertyChanged(nameof(LogToggleGlyph)); }
        }

        public string LogToggleGlyph => _logOpen ? "▾" : "▴";

        // ----- engine events (arrive on background threads) -----
        private void OnReadingReceived(Rtl433DeviceState state) =>
            _dispatcher.BeginInvoke(() =>
            {
                var isNew = !_byKey.ContainsKey(state.DeviceKey);
                var item = AddOrUpdate(state);
                if (isNew) RebuildCategories();
                else if (_selectedDevice == item) RebuildDetail();
                else item.Refresh();
                if (isNew && _selectedDevice == item) RebuildDetail();
                RaiseListChanged();
            });

        private void OnLogLine(string line) =>
            _dispatcher.BeginInvoke(() =>
            {
                LogLines.Add(line);
                while (LogLines.Count > MaxLogLines) LogLines.RemoveAt(0);
            });

        private void OnUnknownSignal(Rtl433UnknownSignal signal) =>
            _dispatcher.BeginInvoke(() =>
            {
                var item = new UnknownSignalItem(signal, "", PersistLabel);
                UnknownSignals.Insert(0, item);
                while (UnknownSignals.Count > MaxUnknownSignals) UnknownSignals.RemoveAt(UnknownSignals.Count - 1);
                RaiseUnknownChanged();
            });

        private void OnStatusChanged() =>
            _dispatcher.BeginInvoke(() =>
            {
                OnPropertyChanged(nameof(IsLive));
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(FrequencyLabel));
                CommandManager.InvalidateRequerySuggested();
            });

        // ----- list / detail -----
        private DeviceItem AddOrUpdate(Rtl433DeviceState state)
        {
            if (_byKey.TryGetValue(state.DeviceKey, out var existing)) return existing;
            var item = new DeviceItem(state);
            _byKey[state.DeviceKey] = item;
            _devices.Add(item);
            return item;
        }

        private bool FilterDevice(object o)
        {
            var d = (DeviceItem)o;
            if (!string.IsNullOrEmpty(_selectedCategory.Key) && d.Category != _selectedCategory.Key) return false;
            var q = _search.Trim();
            if (q.Length == 0) return true;
            bool Has(string? s) => s != null && s.Contains(q, StringComparison.OrdinalIgnoreCase);
            return Has(d.Name) || Has(d.State.Model) || Has(d.State.Id) || Has(d.State.Location);
        }

        private void RefreshFilter()
        {
            DevicesView.Refresh();
            OnPropertyChanged(nameof(ShowEmptyHint));
            OnPropertyChanged(nameof(EmptyHint));
        }

        private void RaiseListChanged()
        {
            OnPropertyChanged(nameof(DeviceCount));
            OnPropertyChanged(nameof(HasDevices));
            OnPropertyChanged(nameof(ShowEmptyHint));
            OnPropertyChanged(nameof(EmptyHint));
        }

        // Updated in place (never cleared): re-creating the list made the ComboBox lose its selection.
        private void RebuildCategories()
        {
            var counts = _devices.GroupBy(d => d.Category).ToDictionary(g => g.Key, g => g.Count());

            foreach (var opt in Categories.Where(c => c.Key != "").ToList())
            {
                if (counts.TryGetValue(opt.Key, out var n)) opt.Label = $"{Rtl433Text.Label(opt.Key)} ({n})";
            }
            foreach (var kv in counts.OrderByDescending(k => k.Value))
            {
                if (Categories.All(c => c.Key != kv.Key))
                    Categories.Add(new CategoryOption(kv.Key, $"{Rtl433Text.Label(kv.Key)} ({kv.Value})"));
            }
            RefreshFilter();
            RaiseListChanged();
        }

        private void TickClock()
        {
            foreach (var d in _devices) d.RefreshTime();
            if (_selectedDevice != null) RebuildDetail();
        }

        private void RebuildDetail()
        {
            var item = _selectedDevice;
            if (item == null)
            {
                Detail = null;
                CommandManager.InvalidateRequerySuggested();
                return;
            }

            var state = item.State;
            var (recent, history) = _engine.Devices.Snapshot(state);
            var catalog = Rtl433Catalog.Lookup(state.Model);
            var last = state.LastReading;
            var inv = CultureInfo.InvariantCulture;
            string F(double? v, string fmt, string unit) => v.HasValue ? v.Value.ToString(fmt, inv) + unit : "-";

            var accent2 = (Brush)Application.Current.FindResource("Accent2Brush");
            var tiles = new List<MetricTile>();
            if (last != null)
            {
                if (last.TemperatureC is double t)
                    tiles.Add(Tile("temperature", "OrangeBrush", Res.Strings.Rtl433_MetricTemperature, $"{t.ToString("0.0", inv)} °C", "OrangeBrush", $"{(t * 9 / 5 + 32).ToString("0.0", inv)} °F"));
                if (last.Humidity is double hum)
                    tiles.Add(Tile("humidity", "BlueBrush", Res.Strings.Rtl433_MetricHumidity, $"{hum.ToString("0", inv)} %", "BlueBrush", null));
                if (last.PressureKPa is double kpa)
                    tiles.Add(Tile("pressure", "PurpleBrush", Res.Strings.Rtl433_MetricPressure, $"{kpa.ToString("0.0", inv)} kPa", null, $"{(kpa / 100).ToString("0.00", inv)} bar"));
                if (last.PressureHPa is double hpa)
                    tiles.Add(Tile("pressure", "PurpleBrush", Res.Strings.Rtl433_MetricPressureAtm, $"{hpa.ToString("0.0", inv)} hPa", null, $"{(hpa / 1000).ToString("0.000", inv)} bar"));
                if (last.WindAvgKmH is double wind)
                    tiles.Add(Tile("wind", "Accent2Brush", Res.Strings.Rtl433_MetricWind, $"{wind.ToString("0.0", inv)} km/h", null, null));
                if (last.RainMm is double rain)
                    tiles.Add(Tile("rain", "BlueBrush", Res.Strings.Rtl433_MetricRain, $"{rain.ToString("0.0", inv)} mm", "BlueBrush", null));
                if (last.BatteryOk is double bat)
                {
                    var ok = bat >= 1;
                    tiles.Add(Tile("battery", ok ? "GreenBrush" : "RedBrush", Res.Strings.Rtl433_MetricBattery, ok ? "OK" : Res.Strings.Rtl433_MetricBatteryLow, ok ? null : "OrangeBrush", null));
                }
            }

            Detail = new DeviceDetail
            {
                Id = string.IsNullOrEmpty(state.Id) ? "-" : state.Id,
                LastAgo = last != null ? Rtl433Text.Relative(last.ReceivedAt) : "",
                FirstAgo = Rtl433Text.Relative(state.FirstSeen),
                LastType = catalog.DisplayName,
                Rssi = F(last?.Rssi, "0.0", " dB"),
                Freq = F(last?.FreqMHz, "0.000", " MHz"),
                LastTime = last != null ? Rtl433Text.Stamp(last.ReceivedAt) : "-",
                FirstType = Rtl433Text.Label(catalog.Category),
                Model = state.Model,
                Manufacturer = catalog.Manufacturer,
                SearchUrl = "https://www.google.com/search?q=" + Uri.EscapeDataString(state.Model + " rtl_433 sensor"),
                CatalogIcon = CategoryIcons.ForCategory(catalog.Category, accent2),
                CatalogTitle = catalog.DisplayName,
                CatalogDescription = catalog.Description,
                Modulation = catalog.Modulation,
                DataFields = catalog.DataFields,
                Metrics = tiles,
                MetricsEmptyText = Res.Strings.Rtl433_MetricsEmptyText,
                History = history,
                Recent = recent.AsEnumerable().Reverse().Take(50).Select(r => new RecentRow(
                    Rtl433Text.Stamp(r.ReceivedAt), F(r.TemperatureC, "0.0", " °C"), F(r.Humidity, "0", " %"),
                    F(r.RainMm, "0.0", " mm"), F(r.Rssi, "0.0", " dB"))).ToList(),
                RawJson = last?.RawJson ?? "",
            };
            CommandManager.InvalidateRequerySuggested();
        }

        private static MetricTile Tile(string metric, string badgeBrush, string label, string value, string? valueBrush, string? sub)
        {
            var fg = (Brush)Application.Current.FindResource(badgeBrush);
            var bg = fg is SolidColorBrush s
                ? new SolidColorBrush(Color.FromArgb(0x26, s.Color.R, s.Color.G, s.Color.B))
                : Brushes.Transparent;
            bg.Freeze();
            return new MetricTile(
                CategoryIcons.ForMetric(metric, fg), bg, label, value,
                (Brush)Application.Current.FindResource(valueBrush ?? "TextBrush"), sub);
        }

        // ----- commands -----
        private async void StartMonitor()
        {
            try { await _manager.StartRtl433Async(SelectedDongle?.Index ?? _engine.SettingsStore.Load().DeviceIndex, Rtl433CaptureMode.Monitor); }
            catch (Exception ex) { AppMessageBox.Show(Owner, string.Format(CultureInfo.CurrentUICulture, Res.Strings.Rtl433_StartErrorDialog, ex.Message), "433/868 MHz", MessageBoxButton.OK, MessageBoxImage.Warning); }
            OnStatusChanged();
        }

        private async void StartRecording()
        {
            try { await _manager.StartRtl433Async(SelectedDongle?.Index ?? _engine.SettingsStore.Load().DeviceIndex, Rtl433CaptureMode.RawRecording); }
            catch (Exception ex) { AppMessageBox.Show(Owner, string.Format(CultureInfo.CurrentUICulture, Res.Strings.Rtl433_RecordingStartErrorDialog, ex.Message), "433/868 MHz", MessageBoxButton.OK, MessageBoxImage.Warning); }
            OnStatusChanged();
        }

        private Window? Owner => Application.Current?.MainWindow;

        private void OpenUnknownSignals()
        {
            var dlg = new UnknownSignalsDialog(this, _engine.SettingsStore.Load().EnablePulseAnalyzer) { Owner = Owner };
            dlg.ShowDialog();
        }

        public void ClearUnknownSignals()
        {
            UnknownSignals.Clear();
            RaiseUnknownChanged();
        }

        private void RaiseUnknownChanged()
        {
            OnPropertyChanged(nameof(UnknownCount));
            OnPropertyChanged(nameof(UnknownBadge));
            OnPropertyChanged(nameof(HasUnknownSignals));
        }

        private void Rename()
        {
            var item = _selectedDevice;
            if (item == null) return;
            var dlg = new RenameDialog(item.State.CustomName ?? "", item.State.Location ?? "") { Owner = Owner };
            if (dlg.ShowDialog() != true) return;
            _engine.Devices.SetMetadata(item.Key, dlg.DeviceName, dlg.Location);
            item.Refresh();
            RebuildDetail();
        }

        private void ShowRawJson()
        {
            var raw = Detail?.RawJson ?? "";
            string text;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                text = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
            }
            catch { text = raw; }
            new RawJsonDialog(text) { Owner = Owner }.ShowDialog();
        }

        private void Export(bool csv)
        {
            var item = _selectedDevice;
            if (item == null) return;
            var (recent, _) = _engine.Devices.Snapshot(item.State);
            var safeName = string.Join("_", item.State.Model.Split(Path.GetInvalidFileNameChars()));
            var dlg = new SaveFileDialog
            {
                FileName = safeName + (csv ? ".csv" : ".json"),
                Filter = csv ? "CSV (*.csv)|*.csv" : "JSON (*.json)|*.json",
            };
            if (dlg.ShowDialog(Owner) != true) return;

            try
            {
                if (csv)
                {
                    var sb = new StringBuilder("time,temperature_C,humidity,rain_mm,rssi\r\n");
                    string C(double? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "";
                    foreach (var r in recent)
                        sb.Append(string.Join(",", r.Time ?? r.ReceivedAt.ToString("s"), C(r.TemperatureC), C(r.Humidity), C(r.RainMm), C(r.Rssi))).Append("\r\n");
                    File.WriteAllText(dlg.FileName, sb.ToString(), Encoding.UTF8);
                }
                else
                {
                    var items = recent.Select(r => JsonSerializer.Deserialize<JsonElement>(r.RawJson)).ToList();
                    File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
                }
            }
            catch (Exception ex)
            {
                AppMessageBox.Show(Owner, string.Format(CultureInfo.InvariantCulture, Res.Strings.Rtl433_ExportFailedMsg, ex.Message), "433/868 MHz", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // ----- unknown-signal labels (persisted per signal timestamp) -----
        private Dictionary<string, string> LoadLabels()
        {
            try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_labelsPath)) ?? new(); }
            catch { return new(); }
        }

        private void PersistLabel(UnknownSignalItem item)
        {
            if (string.IsNullOrWhiteSpace(item.Label)) _labels.Remove(item.Key); else _labels[item.Key] = item.Label.Trim();
            try { File.WriteAllText(_labelsPath, JsonSerializer.Serialize(_labels)); } catch { }
        }
    }
}
