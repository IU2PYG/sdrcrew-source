using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Lora;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Lora
{
    public class LoraPresetOption
    {
        public LoraPresetOption(LoraPreset preset, string label) { Preset = preset; Label = label; }
        public LoraPreset Preset { get; }
        public string Label { get; }
    }

    /// <summary>One row of the frame table.</summary>
    public class LoraFrameItem
    {
        public LoraFrameItem(LoraFrame frame) { Frame = frame; }
        public LoraFrame Frame { get; }

        public string TimeText => Frame.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        public string ChannelText
        {
            get
            {
                var inv = CultureInfo.InvariantCulture;
                var freq = Frame.FrequencyMHz.HasValue ? Frame.FrequencyMHz.Value.ToString("0.000", inv) + " MHz" : "-";
                var sf = Frame.SpreadingFactor.HasValue ? $"SF{Frame.SpreadingFactor}" : "";
                var bw = Frame.BandwidthHz.HasValue ? $"/{(Frame.BandwidthHz.Value / 1000.0).ToString("0.#", inv)}k" : "";
                return string.IsNullOrEmpty(sf) ? freq : $"{freq}  {sf}{bw}";
            }
        }

        public string SnrText => Frame.SnrDb.HasValue ? Frame.SnrDb.Value.ToString("0.0", CultureInfo.InvariantCulture) + " dB" : "-";

        public string KindText => Frame.Kind switch
        {
            LoraKind.LoRaWan => Res.Strings.Lora_KindLoRaWan,
            LoraKind.LoRaAprs => Res.Strings.Lora_KindAprs,
            LoraKind.Meshtastic => Res.Strings.Lora_KindMeshtastic,
            LoraKind.Text => Res.Strings.Lora_KindText,
            _ => Res.Strings.Lora_KindBinary,
        };

        public string DetailsText => Frame.CrcValid ? Frame.Summary : $"{Frame.Summary}  ({Res.Strings.Lora_NoCrc})";
        public string HexText => Frame.PayloadHex;
    }

    public class LoraViewModel : ObservableObject
    {
        private const int MaxFrames = 500;
        private const int MaxLogLines = 300;

        private readonly ModuleManager _manager;
        private readonly LoraEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly HashSet<string> _sources = new();
        private readonly LoraSettings _settings;

        private LoraPresetOption _selectedPreset;
        private LoraFrameItem? _selectedFrame;
        private bool _logOpen;
        private int _frameCount;

        public LoraViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Lora;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _settings = _engine.SettingsStore.Load();
            _gainText = ((_settings.GainTenthsDb > 0 ? _settings.GainTenthsDb : 490) / 10.0).ToString("0.#", CultureInfo.InvariantCulture);
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);

            Presets =new[] { new LoraPresetOption(LoraPreset.AutoScan, Res.Strings.Lora_PresetAutoScan) }
                .Concat(LoraBandPlan.All.Select(p => new LoraPresetOption(p.Preset, p.Label)))
                .Append(new LoraPresetOption(LoraPreset.Custom, Res.Strings.Lora_PresetCustom)).ToList();
            _selectedPreset = Presets.First(p => p.Preset == _settings.Preset);

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopLora(), () => _engine.IsRunning);
            ClearCommand = new RelayCommand(Clear);

            _engine.FrameReceived += f => _dispatcher.BeginInvoke(() => OnFrame(f));
            _engine.LogLine += l => _dispatcher.BeginInvoke(() => OnLog(l));
            _engine.StatusChanged += () => _dispatcher.BeginInvoke(OnStatusChanged);

            _ = LoadDevicesAsync();
        }

        public IReadOnlyList<LoraPresetOption> Presets { get; }
        public ObservableCollection<LoraFrameItem> Frames { get; } = new();
        public ObservableCollection<string> LogLines { get; } = new();

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ClearCommand { get; }

        public bool IsLive => _engine.IsRunning;

        public string StatusLabel => _engine.IsRunning ? (_engine.StatusText.Length > 0 ? _engine.StatusText : Res.Strings.Common_ReceptionActive)
            : _engine.LastError != null ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, _engine.LastError) : Res.Strings.Common_NotStarted;

        public LoraPresetOption SelectedPreset
        {
            get => _selectedPreset;
            set
            {
                if (value == null || !Set(ref _selectedPreset, value)) return;
                _settings.Preset = value.Preset;
                Persist();
                OnPropertyChanged(nameof(IsCustom));
                OnPropertyChanged(nameof(IsAutoScan));
            }
        }

        public bool IsCustom => _settings.Preset == LoraPreset.Custom;
        public bool IsAutoScan => _settings.Preset == LoraPreset.AutoScan;

        // Minutes spent on each band by the automatic scan (1-120); an invalid entry goes back to the saved value.
        // A running scan keeps the dwell it started with: the new value applies from the next start.
        public string ScanMinutes
        {
            get => _settings.ScanMinutes.ToString(CultureInfo.InvariantCulture);
            set
            {
                if (int.TryParse((value ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var m))
                {
                    _settings.ScanMinutes = Math.Clamp(m, 1, 120);
                    Persist();
                }
                OnPropertyChanged();
            }
        }

        public string CustomFrequencies
        {
            get => _settings.CustomFrequenciesMHz;
            set { _settings.CustomFrequenciesMHz = value ?? ""; Persist(); OnPropertyChanged(); }
        }

        public string CustomSpreadingFactors
        {
            get => _settings.CustomSpreadingFactors;
            set { _settings.CustomSpreadingFactors = value ?? ""; Persist(); OnPropertyChanged(); }
        }

        public string CustomBandwidths
        {
            get => _settings.CustomBandwidthsKHz;
            set { _settings.CustomBandwidthsKHz = value ?? ""; Persist(); OnPropertyChanged(); }
        }

        public string CustomSync
        {
            get => _settings.CustomSyncWordHex;
            set { _settings.CustomSyncWordHex = value ?? ""; Persist(); OnPropertyChanged(); }
        }

        public int FrameCount { get => _frameCount; private set => Set(ref _frameCount, value); }
        public int SourceCount => _sources.Count;
        public bool HasFrames => Frames.Count > 0;

        public LoraFrameItem? SelectedFrame
        {
            get => _selectedFrame;
            set { if (Set(ref _selectedFrame, value)) OnPropertyChanged(nameof(HasSelection)); }
        }

        public bool HasSelection => _selectedFrame != null;

        public bool LogOpen
        {
            get => _logOpen;
            set => Set(ref _logOpen, value);
        }

        private void Persist() => _engine.SettingsStore.Save(_settings);

        private static Window? Owner => Application.Current?.MainWindow;

        private async System.Threading.Tasks.Task StartAsync()
        {
            if (!LoraEngine.IsAvailable)
            {
                AppMessageBox.Show(Owner, Res.Strings.Lora_NotBundled, Res.Strings.Tab_Lora, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try { await LoadDevicesAsync(); await _manager.StartLoraAsync(_selectedDevice?.Index ?? _settings.DeviceIndex); }   // fresh receiver list: it is only refilled on status changes, so a swapped dongle left the old index
            catch (Exception ex)
            {
                AppMessageBox.Show(Owner, string.Format(CultureInfo.CurrentUICulture, Res.Strings.Lora_StartError, ex.Message),
                    Res.Strings.Tab_Lora, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            OnStatusChanged();
        }

        private void OnStatusChanged()
        {
            OnPropertyChanged(nameof(IsLive));
            OnPropertyChanged(nameof(StatusLabel));
            CommandManager.InvalidateRequerySuggested();
            _ = LoadDevicesAsync();
        }

        private DeviceInfo? _selectedDevice;
        public ObservableCollection<DeviceInfo> Devices { get; } = new();

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _settings.DeviceIndex = value.Index; Persist(); } }
        }

        // The LoRa engine always forces manual gain and RTL AGC off (see LoraEngine.StartAsync) -
        // there's no "auto" mode to expose here, only the gain value itself and ppm correction,
        // same as the SDR tab's own SORGENTE card offers for this receiver.
        private string _gainText = "";
        private string _ppmText = "";

        public string GainText
        {
            get => _gainText;
            set
            {
                if (Set(ref _gainText, value ?? "") && double.TryParse(_gainText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var db))
                {
                    _settings.GainTenthsDb = Math.Clamp((int)Math.Round(db * 10), 0, 490);
                    Persist();
                }
            }
        }

        public string PpmText
        {
            get => _ppmText;
            set
            {
                if (Set(ref _ppmText, value ?? "") && int.TryParse(_ppmText.Trim(), out var p))
                {
                    _settings.PpmError = p;
                    Persist();
                }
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
                _selectedDevice = DevicePicker.Pick(Devices, _settings.DeviceIndex);
                OnPropertyChanged(nameof(SelectedDevice));
            });
        }

        private void Clear()
        {
            Frames.Clear();
            _sources.Clear();
            FrameCount = 0;
            SelectedFrame = null;
            OnPropertyChanged(nameof(SourceCount));
            OnPropertyChanged(nameof(HasFrames));
        }

        /// <summary>Developer aid (SDRCREW_DEMO=1): fills the table with sample frames to check the layout.</summary>
        public void LoadDemo()
        {
            LoraFrame Make(byte[] p, int sync, double mhz, int sf, int bw, double snr, bool crc = true)
            {
                var f = new LoraFrame { Payload = p, SyncWord = sync, FrequencyMHz = mhz, SpreadingFactor = sf, BandwidthHz = bw, SnrDb = snr, CrcValid = crc };
                LoraClassifier.Classify(f);
                return f;
            }
            var aprs = new byte[] { 0x3C, 0xFF, 0x01 }.Concat(System.Text.Encoding.ASCII.GetBytes("IU2PYG-7>APLRT1,WIDE1-1:!4500.00N/00900.00E>test")).ToArray();
            OnFrame(Make(aprs, 0x12, 433.775, 12, 125000, -11.5));
            OnFrame(Make(new byte[] { 0x40, 0xDA, 0x1B, 0x01, 0x26, 0x00, 0x02, 0x01, 0x01, 0xAA, 0xBB, 0xCC, 1, 2, 3, 4 }, 0x34, 868.1, 7, 125000, 4.2));
            OnFrame(Make(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x44, 0x33, 0x22, 0x11, 0x78, 0x56, 0x34, 0x12, 0x63, 0x08, 0x00, 0x00, 1, 2, 3, 4, 5 }, 0x2B, 869.525, 11, 250000, -6.8));
            OnFrame(Make(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, 0x34, 868.1, 7, 125000, -3.8));
            SelectedFrame = Frames[1];
        }

        private void OnFrame(LoraFrame frame)
        {
            Frames.Insert(0, new LoraFrameItem(frame));
            while (Frames.Count > MaxFrames) Frames.RemoveAt(Frames.Count - 1);
            FrameCount++;
            if (frame.SourceId != null && _sources.Add(frame.SourceId)) OnPropertyChanged(nameof(SourceCount));
            OnPropertyChanged(nameof(HasFrames));
        }

        private void OnLog(string line)
        {
            LogLines.Add(line);
            while (LogLines.Count > MaxLogLines) LogLines.RemoveAt(0);
        }
    }
}
