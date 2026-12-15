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

namespace SDRCrew.Desktop.Views.CitizenBand
{
    // A button's model with a "lit" state (the selected channel / band / step).
    public class CbChoice : ObservableObject
    {
        private bool _selected;
        public CbChoice(object value) { Value = value; }
        public object Value { get; }
        public bool IsSelected { get => _selected; set => Set(ref _selected, value); }
    }

    public class CitizenBandViewModel : ObservableObject, INowPlayingSource
    {
        private readonly ModuleManager _manager;
        private readonly SpectrumEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly CitizenBandSettingsStore _store = new();
        private readonly CitizenBandSettings _s;
        private readonly DispatcherTimer _clock;
        private readonly DispatcherTimer _scanTimer;
        private bool _scanning;
        private int _scanDwellTicks;

        private PcmAudioPlayer? _player;
        private Guid _subscription;
        private bool _running;
        private bool _busy;
        private string _statusText = Res.Strings.Common_NotStarted;
        private DeviceInfo? _selectedDevice;
        private long _frequencyHz;
        private DemodMode _mode;
        private int _gainIndex;
        private string _ppmText;

        public Spectrum.TranscriptPanel Transcript { get; }
        public bool NeuralAvailable => _engine.NeuralAvailable;
        public string NeuralTip => SDRCrew.Web.Loc.T("Riduzione del rumore con rete neurale (RNNoise): toglie il fruscio e lascia la voce. A 10 usa solo l'audio pulito, più basso ne mescola una parte con l'originale.", "Neural noise suppression (RNNoise): removes the hiss and keeps the voice. At 10 only the cleaned audio is used, lower values mix part of it with the original.");
        public int NeuralLevel
        {
            get => _s.NeuralLevel;
            set
            {
                var v = Math.Clamp(value, 0, 10);
                if (_s.NeuralLevel == v) return;
                _s.NeuralLevel = v;
                OnPropertyChanged(); OnPropertyChanged(nameof(NeuralLabel));
                _engine.SetNeural(v);
                Save();
            }
        }
        public string NeuralLabel => _s.NeuralLevel == 0 ? "off" : _s.NeuralLevel.ToString();

        public CitizenBandViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.CitizenBand;
            Transcript = new Spectrum.TranscriptPanel(() => new SDRCrew.Web.Services.Whisper.SpeechTranscriber(_engine, () => _frequencyHz), dispatcher);
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _s = _store.Load();

            _frequencyHz = _s.FrequencyHz;
            _mode = _s.Mode;
            _gainIndex = NearestGainIndex(_s.ManualGainTenthsDb);
            _ppmText = _s.FrequencyCorrectionPpm.ToString(CultureInfo.InvariantCulture);
            _running = _engine.IsRunning;

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_running && !_busy);
            StopCommand = new RelayCommand(Stop, () => _running);
            SMeterCalUpCommand = new RelayCommand(() => SMeterCalDb += 1);
            SMeterCalDownCommand = new RelayCommand(() => SMeterCalDb -= 1);
            GoToChannelCommand = new RelayCommand(p => { if (p is int ch) GoToChannel(ch); });
            PrevChannelCommand = new RelayCommand(() => StepChannel(-1));
            NextChannelCommand = new RelayCommand(() => StepChannel(+1));
            SetBandCommand = new RelayCommand(p => { if (p is char c) SetBand(c); });
            SetStepCommand = new RelayCommand(p => { if (long.TryParse(p?.ToString(), out var k)) SetStep(k * 1000); });
            StepDownCommand = new RelayCommand(() => NudgeFrequency(-1));
            StepUpCommand = new RelayCommand(() => NudgeFrequency(+1));
            ToggleScanCommand = new RelayCommand(() => Scanning = !Scanning);

            _engine.SetSquelch(_s.SquelchPercent);
            PushSourceSettings();
            NowPlaying.Register(this);
            _ = LoadDevicesAsync();

            _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();
            _scanTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, __) => ScanTick(), dispatcher);
            _scanTimer.Stop();   // this constructor overload starts the timer: it must stay stopped until the user presses Scan
            RefreshLit(); // scan is never persisted nor auto-started: _scanning stays false until the user presses the button
        }

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand GoToChannelCommand { get; }
        public ICommand PrevChannelCommand { get; }
        public ICommand NextChannelCommand { get; }
        public ICommand ToggleScanCommand { get; }
        public ICommand SMeterCalUpCommand { get; }
        public ICommand SMeterCalDownCommand { get; }

        // ----- tuning step (the VFO's +/-, ++/-- and +++/--- buttons) -----
        public long VfoSmallStepHz => _s.StepHz;
        public long VfoMedStepHz => _s.StepHz * 10;
        public long VfoBigStepHz => _s.StepHz * 100;

        public int SquelchPercent
        {
            get => _s.SquelchPercent;
            set
            {
                var v = Math.Clamp(value, 0, 100);
                if (_s.SquelchPercent == v) return;
                _s.SquelchPercent = v;
                OnPropertyChanged(); OnPropertyChanged(nameof(SquelchLabel));
                _engine.SetSquelch(v);
                Save();
            }
        }

        public string SquelchLabel => _s.SquelchPercent == 0 ? "off" : $"{_s.SquelchPercent * 0.30:0} dB";

        // ----- S-meter (same estimate as the SDR tab - see SpectrumViewModel for the reasoning) -----
        private const double FullScaleDbmAtZeroGain = -45, AssumedAgcGainDb = 30;
        private double _signalDbm = -150;

        public double SignalDbm
        {
            get => _signalDbm;
            private set { if (Set(ref _signalDbm, value)) { OnPropertyChanged(nameof(SMeterReadingText)); OnPropertyChanged(nameof(SMeterDbmText)); } }
        }
        public double SMeterS9Dbm => -73; // CB is below 30 MHz
        public bool SMeterActive => _running;
        public bool SMeterApprox => _s.TunerAgc && _s.DirectSamplingMode == 0;
        // Same segmented-bar S-meter as KiwiSDR/SDR - see SpectrumViewModel for why the readout is built here.
        public string SMeterReadingText => SMeterActive ? (SMeterApprox ? "≈" : "") + SMeter.SText(_signalDbm, SMeterS9Dbm) : "–";
        public string SMeterDbmText => SMeterActive ? _signalDbm.ToString("0", CultureInfo.InvariantCulture).Replace('-', '−') + " dBm" : "";
        public int SMeterCalDb
        {
            get => _s.SMeterCalDb;
            set
            {
                var v = Math.Clamp(value, -60, 60);
                if (_s.SMeterCalDb == v) return;
                _s.SMeterCalDb = v;
                OnPropertyChanged(); OnPropertyChanged(nameof(SMeterCalText));
                Save();
            }
        }
        public string SMeterCalText => _s.SMeterCalDb == 0 ? "Taratura: 0 dB" : $"Taratura: {_s.SMeterCalDb:+0;-0} dB";

        private void UpdateSignal()
        {
            var gain = SDRCrew.Desktop.Infrastructure.SignalGain.Effective(_selectedDevice?.Index ?? _s.DeviceIndex, _s.DirectSamplingMode, _s.TunerAgc, _engine.ManualGainTenthsDb / 10.0);
            SignalDbm = SDRCrew.Desktop.Infrastructure.SignalGain.Dbm(_selectedDevice?.Index ?? _s.DeviceIndex, _engine.ChannelPowerDbfs, _engine.ChannelBandwidthHz, _engine.ChannelSampleRateHz, gain, out var atLimit) + _s.SMeterCalDb;
        }

        public ObservableCollection<DeviceInfo> Devices { get; } = new();
        public string[] SamplingModes { get; } =
        {
            Res.Strings.SamplingMode_Quadrature,
            Res.Strings.SamplingMode_DirectI,
            Res.Strings.SamplingMode_DirectQ,
        };

        private System.Windows.Input.ICommand? _identify;
        public System.Windows.Input.ICommand IdentifyCommand => _identify ??= new RelayCommand(() => _ = Infrastructure.IdentifyAction.RunAsync(_engine, FrequencyHz, _running, 0));
        public string IdentifyText => SDRCrew.Web.Loc.T("🔎 Identifica", "🔎 Identify");
        public string IdentifyTip => SDRCrew.Web.Loc.T("Misura il segnale sintonizzato e lo cerca nell'archivio dei segnali (Signal Identification Wiki)", "Measure the tuned signal and look it up in the signal database (Signal Identification Wiki)");
        public bool IsRunning => _running;
        public string StatusLabel => _running ? Res.Strings.CitizenBand_Listening : _statusText;

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _s.DeviceIndex = value.Index; Save(); } }
        }

        public long FrequencyHz
        {
            get => _frequencyHz;
            set { if (Set(ref _frequencyHz, value)) { OnPropertyChanged(nameof(FrequencyLabel)); OnPropertyChanged(nameof(CurrentChannel)); OnPropertyChanged(nameof(ChannelText)); OnPropertyChanged(nameof(ChannelNote)); OnPropertyChanged(nameof(BandText)); OnPropertyChanged(nameof(ChannelNumberText)); RefreshLit(); } }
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
            set { if (_s.DirectSamplingMode != value) { _s.DirectSamplingMode = value; OnPropertyChanged(); OnPropertyChanged(nameof(SMeterApprox)); _engine.SetDirectSampling(value); Save(); } }
        }

        public bool OffsetTuning
        {
            get => _s.OffsetTuning;
            set { if (_s.OffsetTuning != value) { _s.OffsetTuning = value; OnPropertyChanged(); _engine.SetOffsetTuning(value); Save(); } }
        }

        public bool RtlAgc
        {
            get => _s.RtlAgc;
            set { if (_s.RtlAgc != value) { _s.RtlAgc = value; OnPropertyChanged(); _engine.SetRtlAgc(value); Save(); } }
        }

        public bool TunerAgc
        {
            get => _s.TunerAgc;
            set
            {
                if (_s.TunerAgc == value) return;
                _s.TunerAgc = value;
                OnPropertyChanged(); OnPropertyChanged(nameof(GainEnabled)); OnPropertyChanged(nameof(SMeterApprox));
                _engine.SetGain(value, _s.ManualGainTenthsDb);
                Save();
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
                _engine.SetGain(_s.TunerAgc, _s.ManualGainTenthsDb);
                Save();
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
                    _engine.SetFrequencyCorrection(ppm);
                    Save();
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

        public string AudioInfo => _player == null ? "—" : $"{_player.SampleRate / 1000.0:0.#} kHz · buffer {_player.BufferedMilliseconds:0} ms";

        // ----- channels (bands A-F, see CitizenBandChannels) -----
        private CitizenBandChannels.Position? Here => CitizenBandChannels.Identify(_frequencyHz);
        public int CurrentChannel => Here is { } h ? h.Number : 0;
        public string ChannelText => Here is { } h
            ? string.Format(CultureInfo.CurrentCulture, Res.Strings.CitizenBand_ChannelN, h.Label)
            : Res.Strings.CitizenBand_BetweenChannels;
        public string ChannelNumberText => Here is { } h ? h.Label : "–";
        public string BandText => Here is { } h
            ? string.Format(CultureInfo.CurrentCulture, Res.Strings.CitizenBand_BandInfo, h.Band,
                CitizenBandChannels.IsPositive(h.Band) ? Res.Strings.CitizenBand_Positive
                : CitizenBandChannels.IsNegative(h.Band) ? Res.Strings.CitizenBand_Negative : Res.Strings.CitizenBand_Official)
            : "";
        public string ChannelNote => Here is { } h
            ? h.Alpha ? string.Format(CultureInfo.CurrentCulture, Res.Strings.CitizenBand_NoteAlpha, h.Label, h.Number)
            : h.Number == CitizenBandChannels.EmergencyChannel ? Res.Strings.CitizenBand_NoteEmergency
            : h.Number == CitizenBandChannels.RoadChannel ? Res.Strings.CitizenBand_NoteRoad : ""
            : "";
        public CbChoice[] ChannelChoices { get; } = Enumerable.Range(1, CitizenBandChannels.Count).Select(n => new CbChoice(n)).ToArray();
        public CbChoice[] BandChoices { get; } = CitizenBandChannels.Bands.Select(c => new CbChoice(c)).ToArray();
        public CbChoice[] StepChoices { get; } = new[] { 1, 5, 10 }.Select(k => new CbChoice(k)).ToArray();

        // Lights the buttons matching where the receiver actually is (VFO typing, +/-10 kHz steps, scan...).
        // An alpha slot (19A) lights no channel button: it is not one of the 40.
        private void RefreshLit()
        {
            var h = Here;
            foreach (var c in ChannelChoices) c.IsSelected = h is { Alpha: false } p && p.Number == (int)c.Value;
            foreach (var b in BandChoices) b.IsSelected = h is { } q && q.Band == (char)b.Value;
            foreach (var k in StepChoices) k.IsSelected = (int)k.Value * 1000L == _s.StepHz;
        }
        public ICommand SetBandCommand { get; }
        public ICommand SetStepCommand { get; }
        public ICommand StepDownCommand { get; }
        public ICommand StepUpCommand { get; }

        private char CurrentBand => Here?.Band ?? CitizenBandChannels.OfficialBand;

        private void GoToChannel(int ch)
        {
            if (ch < 1 || ch > CitizenBandChannels.Count) return;
            TuneTo(CitizenBandChannels.FrequencyHz(ch, CurrentBand));
        }

        // Prev/next follow the channel NUMBER within the current band. From an alpha slot, "previous" lands on its
        // own base channel and "next" on the following number.
        private void StepChannel(int dir)
        {
            var h = Here;
            int next;
            if (h is not { } p) next = dir > 0 ? 1 : CitizenBandChannels.Count;
            else if (p.Alpha && dir < 0) next = p.Number;
            else next = ((p.Number - 1 + dir + CitizenBandChannels.Count) % CitizenBandChannels.Count) + 1;
            GoToChannel(next);
        }

        private void SetBand(char band)
        {
            var h = Here;
            TuneTo(CitizenBandChannels.FrequencyHz(h?.Number ?? CitizenBandChannels.RoadChannel, band, h?.Alpha ?? false));
        }

        // ----- tuning step: 1 / 5 / 10 kHz on the VFO's small buttons (medium and big are x10 and x100) -----
        public string StepText => string.Format(CultureInfo.CurrentCulture, Res.Strings.CitizenBand_StepN, _s.StepHz / 1000);
        private void SetStep(long hz)
        {
            _s.StepHz = hz; Save();
            OnPropertyChanged(nameof(StepText)); RefreshLit();
            OnPropertyChanged(nameof(VfoSmallStepHz)); OnPropertyChanged(nameof(VfoMedStepHz)); OnPropertyChanged(nameof(VfoBigStepHz));
        }
        private void NudgeFrequency(int dir) => TuneTo(_frequencyHz + dir * _s.StepHz);

        private void TuneTo(long hz)
        {
            FrequencyHz = hz;
            OnVfoChanged(hz, hz, "A");
        }

        // Scan: hop through channels 1..40 while the squelch is closed and stop on the first one that opens it
        // (the scan does not restart when the signal ends: press the button again). Needs the squelch above 0 (with it off the gate is always "open").
        public bool Scanning
        {
            get => _scanning;
            private set
            {
                if (!Set(ref _scanning, value)) return;
                _scanDwellTicks = 0;
                if (value) { if (_s.SquelchPercent == 0) SquelchPercent = 30; _scanTimer.Start(); }
                else _scanTimer.Stop();
                OnPropertyChanged(nameof(ScanButtonText));
            }
        }

        public string ScanButtonText => _scanning ? Res.Strings.CitizenBand_ScanStop : Res.Strings.CitizenBand_ScanStart;

        private void ScanTick()
        {
            if (!_scanning || !_running) return;   // the DispatcherTimer constructor used above starts the timer at once, so the tick itself must check that the user really pressed Scan
            if (_engine.SquelchIsOpen) { Scanning = false; return; }   // first channel that opens the squelch: stop there and stay, never resume by itself
            if (++_scanDwellTicks < 2) return; // let the squelch settle after a retune (~500 ms per channel)
            _scanDwellTicks = 0;
            StepChannel(+1);
        }

        // ----- VFO -----
        public void OnVfoChanged(long slotA, long slotB, string activeSlot)
        {
            _s.FrequencyHz = _frequencyHz;
            _s.Mode = _mode;
            Save();

            if (!_running) return;
            try
            {
                _manager.RetuneCitizenBand(_frequencyHz);
                _manager.SetCitizenBandAudioMode(_mode);
                EnsurePlayerRate();
            }
            catch (Exception ex) { _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_RetuneErrorPrefix, ex.Message); OnPropertyChanged(nameof(StatusLabel)); }
        }

        // ----- lifecycle -----
        private async Task StartAsync()
        {
            if (_running || _busy) return;
            _busy = true;
            RaiseRunning();
            try
            {
                await LoadDevicesAsync();   // fresh receiver list (only refilled on status changes: a swapped dongle left the old index)
                var device = _selectedDevice?.Index ?? _s.DeviceIndex;
                _s.DeviceIndex = device;
                _s.FrequencyHz = _frequencyHz;
                _s.Mode = _mode;
                Save();
                PushSourceSettings();

                await _manager.StartCitizenBandAsync(device, _frequencyHz, _mode);

                CreatePlayer();
                var (id, reader) = _engine.SubscribeAudio();
                _subscription = id;
                _ = Task.Run(() => PumpAsync(reader));

                _running = true;
                PlayingSince = DateTime.UtcNow;
                _statusText = Res.Strings.CitizenBand_Listening;
                _engine.SetNeural(_s.NeuralLevel);
                Transcript.ReceiverStateChanged(true);
            }
            catch (Exception ex)
            {
                _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message);
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.CitizenBand_StartupErrorDialog, ex.Message), Res.Strings.Tab_CitizenBand,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                try { _manager.StopCitizenBand(); } catch { }
                DisposePlayer();
            }
            finally { _busy = false; }
            RaiseRunning();
            _ = LoadDevicesAsync();
        }

        private void Stop()
        {
            Scanning = false;
            Transcript.ReceiverStateChanged(false);
            try { _manager.StopCitizenBand(); } catch { }
            _engine.UnsubscribeAudio(_subscription);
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
                await foreach (var chunk in reader.ReadAllAsync()) _player?.Write(chunk, chunk.Length);
            }
            catch { /* stream closed */ }
        }

        private void CreatePlayer()
        {
            DisposePlayer();
            Player = new PcmAudioPlayer(_engine.AudioSampleRateHz)
            {
                Volume = _s.VolumePercent / 100f,
                Muted = _s.Muted,
            };
        }

        private void EnsurePlayerRate()
        {
            if (_player == null || _player.SampleRate == _engine.AudioSampleRateHz) return;
            CreatePlayer();
        }

        private void DisposePlayer()
        {
            var p = _player;
            Player = null;
            p?.Dispose();
        }

        public PcmAudioPlayer? Player { get => _player; private set => Set(ref _player, value); }

        private void RaiseRunning()
        {
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(StatusLabel));
            CommandManager.InvalidateRequerySuggested();
        }

        private void Tick()
        {
            if (_running && !_engine.IsRunning)
            {
                _engine.UnsubscribeAudio(_subscription);
                DisposePlayer();
                try { _manager.StopCitizenBand(); } catch { }
                _running = false;
                _statusText = Res.Strings.Common_StreamLost;
                RaiseRunning();
            }
            if (_running) UpdateSignal();
            OnPropertyChanged(nameof(AudioInfo));
            OnPropertyChanged(nameof(SMeterActive));
            OnPropertyChanged(nameof(SMeterReadingText)); OnPropertyChanged(nameof(SMeterDbmText));

        }

        // ----- Hi-Fi tab -----
        public DateTime PlayingSince { get; private set; }
        public bool IsPlaying => _running && _player != null;
        public void StopPlayback() => Stop();
        public bool? SquelchGate => _s.SquelchPercent > 0 ? _engine.SquelchIsOpen : null;
        public NowPlayingInfo Describe()
        {
            var mode = _mode.ToString().ToUpperInvariant();
            var mhz = (_frequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);
            return new NowPlayingInfo(mhz + " MHz", string.Format(CultureInfo.InvariantCulture, Res.Strings.CitizenBand_NowPlaying, mode),
                string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_SourceLabel, Res.Strings.Tab_CitizenBand), mode, mhz + " MHz", mode, null, true, null);
        }

        private void PushSourceSettings()
        {
            _engine.SetGain(_s.TunerAgc, _s.ManualGainTenthsDb);
            _engine.SetRtlAgc(_s.RtlAgc);
            _engine.SetOffsetTuning(_s.OffsetTuning);
            _engine.SetDirectSampling(_s.DirectSamplingMode);
            _engine.SetFrequencyCorrection(_s.FrequencyCorrectionPpm);
        }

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
