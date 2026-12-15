using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Radio
{
    public class RadioViewModel : ObservableObject, INowPlayingSource
    {
        private readonly ModuleManager _manager;
        private readonly AudioEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly RadioSettingsStore _store = new();
        private readonly RadioSettings _s;
        private readonly DispatcherTimer _clock;

        private PcmAudioPlayer? _player;
        private Guid _subscription;
        private bool _running;
        private string _statusText = Res.Strings.Common_NotStarted;
        private DeviceInfo? _selectedDevice;
        private long _frequencyHz;
        private DemodMode _mode;
        private int _gainIndex;
        private string _ppmText;

        public RadioViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Radio;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _s = _store.Load();

            // Radio FM: broadcast band only, wide-band FM, tuner (quadrature) sampling
            _frequencyHz = Math.Clamp(_s.FrequencyHz, MinFrequencyHz, MaxFrequencyHz);
            _mode = DemodMode.Wfm;
            _s.DirectSamplingMode = 0;
            _gainIndex = NearestGainIndex(_s.ManualGainTenthsDb);
            _ppmText = _s.FrequencyCorrectionPpm.ToString(CultureInfo.InvariantCulture);
            _running = _engine.IsRunning;

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_running);
            StopCommand = new RelayCommand(Stop, () => _running);
            RefreshDevicesCommand = new RelayCommand(() => _ = LoadDevicesAsync());

            PushSourceSettings();
            _ = LoadDevicesAsync();
            NowPlaying.Register(this);

            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();
        }

        public const long MinFrequencyHz = 87_500_000, MaxFrequencyHz = 108_000_000;

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand RefreshDevicesCommand { get; }

        public ObservableCollection<DeviceInfo> Devices { get; } = new();
        // Unused by RadioView.xaml (FM broadcast is always tuner/quadrature - see DirectSamplingMode
        // forced to 0 in the constructor above); kept in sync with the resx strings anyway in case
        // this ever gets wired up like Spectrum's/Shortwave's equivalent combo.
        public string[] SamplingModes { get; } =
        {
            Res.Strings.SamplingMode_Quadrature,
            Res.Strings.SamplingMode_DirectI,
            Res.Strings.SamplingMode_DirectQ,
        };

        public PcmAudioPlayer? Player { get => _player; private set => Set(ref _player, value); }

        public RadioSettings Settings => _s;

        public bool IsRunning => _running;
        public string StatusLabel => _running ? Res.Strings.Common_ReceptionActive : _statusText;

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _s.DeviceIndex = value.Index; Save(); } }
        }

        public long FrequencyHz
        {
            get => _frequencyHz;
            set { if (Set(ref _frequencyHz, value)) { OnPropertyChanged(nameof(FrequencyLabel)); } }
        }

        public DemodMode Mode
        {
            get => _mode;
            set { if (Set(ref _mode, value)) OnPropertyChanged(nameof(FrequencyLabel)); }
        }

        public string FrequencyLabel => $"{(_frequencyHz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture)} MHz · {_mode.ToString().ToUpperInvariant()}";

        // ----- source settings -----
        public int DirectSamplingIndex
        {
            get => _s.DirectSamplingMode;
            set { if (_s.DirectSamplingMode != value) { _s.DirectSamplingMode = value; OnPropertyChanged(); SourceChanged(); } }
        }

        public bool OffsetTuning
        {
            get => _s.OffsetTuning;
            set { if (_s.OffsetTuning != value) { _s.OffsetTuning = value; OnPropertyChanged(); SourceChanged(); } }
        }

        public bool RtlAgc
        {
            get => _s.RtlAgc;
            set { if (_s.RtlAgc != value) { _s.RtlAgc = value; OnPropertyChanged(); SourceChanged(); } }
        }

        public bool TunerAgc
        {
            get => _s.TunerAgc;
            set
            {
                if (_s.TunerAgc == value) return;
                _s.TunerAgc = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GainEnabled));
                SourceChanged();
            }
        }

        public bool GainEnabled => !_s.TunerAgc;
        public int GainMax => SpectrumEngine.TunerGainStepsTenthsDb.Length - 1;

        public int GainIndex
        {
            get => _gainIndex;
            set
            {
                if (!Set(ref _gainIndex, Math.Clamp(value, 0, GainMax))) return;
                _s.ManualGainTenthsDb = SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex];
                OnPropertyChanged(nameof(GainLabel));
                SourceChanged();
            }
        }

        public string GainLabel => (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";

        public string PpmText
        {
            get => _ppmText;
            set
            {
                if (!Set(ref _ppmText, value ?? "")) return;
                if (int.TryParse(_ppmText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ppm))
                {
                    _s.FrequencyCorrectionPpm = ppm;
                    SourceChanged();
                }
            }
        }

        // ----- audio -----
        public int Volume
        {
            get => _s.VolumePercent;
            set
            {
                if (_s.VolumePercent == value) return;
                _s.VolumePercent = Math.Clamp(value, 0, 100);
                OnPropertyChanged();
                if (_player != null) _player.Volume = _s.VolumePercent / 100f;
                Save();
            }
        }

        public bool Muted
        {
            get => _s.Muted;
            set
            {
                if (_s.Muted == value) return;
                _s.Muted = value;
                OnPropertyChanged();
                if (_player != null) _player.Muted = value;
                Save();
            }
        }

        public string AudioInfo => _player == null
            ? "—"
            : $"{_player.SampleRate / 1000.0:0.#} kHz · buffer {_player.BufferedMilliseconds:0} ms";

        // ----- RDS (station name, programme id, RadioText) -----
        private string _rdsStation = "", _rdsPi = "", _rdsText = "";
        public string RdsStation => _rdsStation.Trim().Length > 0 ? _rdsStation : (_running ? SDRCrew.Web.Loc.T("(in ricerca…)", "(searching…)") : "–");
        public string RdsPi => _rdsPi.Length > 0 ? "PI " + _rdsPi : "";
        public string RdsText => _rdsText;
        public string RdsStatus
        {
            get
            {
                if (!_running) return "";
                var total = _engine.Rds.BlocksOk + _engine.Rds.BlocksFailed;
                // temporary: pilota/bit appended for live diagnosis, remove once RDS decodes again
                var diag = $" (pilota {_engine.Rds.PilotLevel:0.00000}, bit {_engine.Rds.BestCandidateEnergy:0.00})";
                if (!_engine.Rds.IsBitSynced) return SDRCrew.Web.Loc.T("RDS: ricerca del segnale…", "RDS: searching for the signal…") + diag;
                return (total > 0 ? SDRCrew.Web.Loc.T($"RDS agganciato · {100 * _engine.Rds.BlocksOk / total} % blocchi validi", $"RDS locked · {100 * _engine.Rds.BlocksOk / total} % valid blocks") : SDRCrew.Web.Loc.T("RDS agganciato", "RDS locked")) + diag;
            }
        }

        private void UpdateRds()
        {
            var rds = _engine.Rds;
            _rdsStation = _running ? rds.StationName ?? "" : "";
            _rdsPi = _running ? rds.PiCode ?? "" : "";
            _rdsText = _running ? rds.RadioText ?? "" : "";
            OnPropertyChanged(nameof(RdsStation)); OnPropertyChanged(nameof(RdsPi)); OnPropertyChanged(nameof(RdsText)); OnPropertyChanged(nameof(RdsStatus));
        }

        // ----- Hi-Fi tab -----
        public DateTime PlayingSince { get; private set; }
        public bool IsPlaying => _running && _player != null;
        public void StopPlayback() => Stop();
        public bool? SquelchGate => null;
        public NowPlayingInfo Describe()
        {
            var mode = _mode.ToString().ToUpperInvariant();
            var mhz = (_frequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);
            var ps = _rdsStation.Trim();
            var rt = _rdsText.Trim();
            return new NowPlayingInfo(ps.Length > 0 ? ps : mhz + " MHz",
                rt.Length > 0 ? rt : Res.Strings.Radio_RdsWaiting,
                string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_SourceLabel, Res.Strings.Radio_Title),
                mode + (_rdsPi.Length > 0 ? " · PI " + _rdsPi : ""), mhz + " MHz", mode, null, true, null);
        }

        // ----- VFO -----
        public void OnVfoChanged(long slotA, long slotB, string activeSlot)
        {
            _s.SlotAHz = slotA;
            _s.SlotBHz = slotB;
            _s.ActiveSlot = activeSlot;
            _s.FrequencyHz = _frequencyHz;
            _s.Mode = _mode;
            Save();

            if (!_running) return;
            try
            {
                _manager.RetuneRadio(_mode, _frequencyHz);
                EnsurePlayerRate();
            }
            catch (Exception ex) { _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_RetuneErrorPrefix, ex.Message); OnPropertyChanged(nameof(StatusLabel)); }
        }

        // ----- lifecycle -----
        private async Task StartAsync()
        {
            if (_running) return;
            try
            {
                await LoadDevicesAsync();   // fresh receiver list (only refilled on status changes: a swapped dongle left the old index)
                var device = _selectedDevice?.Index ?? _s.DeviceIndex;
                _s.DeviceIndex = device;
                _s.FrequencyHz = _frequencyHz;
                _s.Mode = _mode;
                Save();
                PushSourceSettings();

                await _manager.StartRadioAsync(device, _mode, _frequencyHz);

                CreatePlayer();
                var (id, reader) = _engine.Subscribe();
                _subscription = id;
                _ = Task.Run(() => PumpAsync(reader));

                _running = true;
                PlayingSince = DateTime.UtcNow;
                _statusText = Res.Strings.Common_ReceptionActive;
            }
            catch (Exception ex)
            {
                _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message);
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Radio_StartupErrorDialog, ex.Message), Res.Strings.Radio_Title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                try { _manager.StopRadio(); } catch { }
                DisposePlayer();
            }
            RaiseRunning();
            _ = LoadDevicesAsync();
        }

        private void Stop()
        {
            try { _manager.StopRadio(); } catch { }
            _engine.Unsubscribe(_subscription);
            DisposePlayer();
            _running = false;
            _statusText = Res.Strings.Common_Stopped;
            RaiseRunning();
            _ = LoadDevicesAsync();
        }

        private async Task PumpAsync(ChannelReader<byte[]> reader)
        {
            try
            {
                await foreach (var chunk in reader.ReadAllAsync())
                {
                    var p = _player;
                    p?.Write(chunk, chunk.Length);
                }
            }
            catch { /* stream closed */ }
        }

        private void CreatePlayer()
        {
            DisposePlayer();
            var player = new PcmAudioPlayer(_engine.SampleRateHz)
            {
                Volume = _s.VolumePercent / 100f,
                Muted = _s.Muted,
            };
            Player = player;
        }

        // The demodulator's output rate depends on the mode (WFM 32 kHz, the others 8 kHz): follow it.
        private void EnsurePlayerRate()
        {
            if (_player == null || _player.SampleRate == _engine.SampleRateHz) return;
            CreatePlayer();
        }

        private void DisposePlayer()
        {
            var p = _player;
            Player = null;
            p?.Dispose();
        }

        private void RaiseRunning()
        {
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(StatusLabel));
            CommandManager.InvalidateRequerySuggested();
        }

        private void Tick()
        {
            // the engine can stop on its own (dongle unplugged, stream lost)
            if (_running && !_engine.IsRunning)
            {
                _engine.Unsubscribe(_subscription);
                DisposePlayer();
                _running = false;
                _statusText = Res.Strings.Common_StreamLost;
                RaiseRunning();
            }
            OnPropertyChanged(nameof(AudioInfo));
            UpdateRds();
        }

        // ----- source settings -----
        private void SourceChanged()
        {
            PushSourceSettings();
            Save();
        }

        private void PushSourceSettings() =>
            _engine.SetSourceSettings(_s.TunerAgc, _s.ManualGainTenthsDb, _s.RtlAgc, _s.OffsetTuning, _s.DirectSamplingMode, _s.FrequencyCorrectionPpm);

        private static int NearestGainIndex(int tenths) =>
            Array.IndexOf(SpectrumEngine.TunerGainStepsTenthsDb,
                SpectrumEngine.TunerGainStepsTenthsDb.OrderBy(g => Math.Abs(g - tenths)).First());

        private void Save() => _store.Save(_s);

        private async Task LoadDevicesAsync()
        {
            var busy = _manager.GetAssignments().Keys.ToHashSet();
            busy.UnionWith(RtlTcpHub.Instance.HeldDevices);
            var list = await _enumerator.EnumerateAsync(busy);
            _dispatcher.Invoke(() =>
            {
                Devices.Clear();
                foreach (var d in list) Devices.Add(d);
                _selectedDevice = DevicePicker.Pick(Devices, _s.DeviceIndex);
                OnPropertyChanged(nameof(SelectedDevice));
            });
        }
    }
}
