using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Modes;
using SDRCrew.Web.Services.DigitalVoice;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;
using Stages = SDRCrew.Web.Services.Soapy.HackrfStages;

namespace SDRCrew.Desktop.Views.Spectrum
{
    public record StepOption(long Hz)
    {
        public string Label => (Hz / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
    }


    public class SpectrumViewModel : ObservableObject, INowPlayingSource, IDecodeSource
    {
        private const double MinBandwidthHz = 100, MaxBandwidthHz = 250_000;
        private readonly ModuleManager _manager;
        private readonly SpectrumEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly SpectrumSettingsStore _store = new();
        private readonly SpectrumSettings _s;
        private readonly DispatcherTimer _clock;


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
        private double _zoom = 1;
        private double _meter;
        private volatile SpectrumRow? _pendingRow;
        private int _rowScheduled;
        private string _rdsStation = "", _rdsPi = "", _rdsText = "";

        public SpectrumViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Spectrum;
            Transcript = new TranscriptPanel(() => new SDRCrew.Web.Services.Whisper.SpeechTranscriber(_engine, () => _frequencyHz), dispatcher);
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _s = _store.Load();
            // the HackRF stages are shared by all tabs: the first time, take over what this tab had stored
            if (!Stages.Exists) Stages.Set(_s.HackrfAmp, _s.HackrfLnaDb, _s.HackrfVgaDb, _s.HackrfAntennaPower);
            Stages.Changed += () => _dispatcher.BeginInvoke(new Action(StagesChanged));

            _frequencyHz = _s.FrequencyHz;
            _mode = _s.Mode;
            _gainIndex = NearestGainIndex(_s.ManualGainTenthsDb);
            _ppmText = _s.FrequencyCorrectionPpm.ToString(CultureInfo.InvariantCulture);
            _running = _engine.IsRunning;

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_running && !_busy);
            StopCommand = new RelayCommand(Stop, () => _running);
            ResetZoomCommand = new RelayCommand(() => Zoom = 1);
            ZoomInCommand = new RelayCommand(ZoomIn);
            ZoomOutCommand = new RelayCommand(ZoomOut);
            SMeterCalUpCommand = new RelayCommand(() => SMeterCalDb += 1);
            SMeterCalDownCommand = new RelayCommand(() => SMeterCalDb -= 1);
            _selectedStep = StepOptions.FirstOrDefault(o => o.Hz == _s.StepHz) ?? StepOptions.First(o => o.Hz == 12_500);
            _bandwidthHz = Demodulator.DefaultBandwidthHz(_mode);   // the standard width of the mode at every start

            PushSourceSettings();
            _engine.SetBandwidth(_bandwidthHz);
            _shiftHz = ShiftFor(_mode);
            _engine.SetShift(_shiftHz, ActivePitchHz);
            _engine.SetSquelch(_s.SquelchPercent);
            _engine.FineRowUpdated += OnEngineRow;
            Infrastructure.RemoteListen.Radio = this;   // the phone page drives this receiver
            NowPlaying.Register(this);
            _ = LoadDevicesAsync();
            ToggleRecordCommand = new RelayCommand(ToggleRecord, () => _engine.Recorder.IsRecording || (_running && !_engine.IsFilePlayback));
            OpenIqFolderCommand = new RelayCommand(OpenIqFolder);
            OpenIqFileCommand = new RelayCommand(OpenIqFile, () => !_busy);
            CompressIqCommand = new RelayCommand(CompressIqFile);
            TogglePauseCommand = new RelayCommand(() => { _engine.FilePaused = !_engine.FilePaused; RaiseIq(); }, () => _engine.IsFilePlayback);

            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();
        }

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ResetZoomCommand { get; }
        public ICommand ZoomInCommand { get; }
        public ICommand ZoomOutCommand { get; }
        public ICommand SMeterCalUpCommand { get; }
        public ICommand SMeterCalDownCommand { get; }

        public ICommand ToggleRecordCommand { get; }
        public ICommand OpenIqFolderCommand { get; }
        public ICommand OpenIqFileCommand { get; }
        public ICommand CompressIqCommand { get; }
        public ICommand TogglePauseCommand { get; }

        // ----- IDecodeSource: what the digital-modes window needs from this receiver -----
        private DemodMode _preDecodeMode;
        private int _preDecodeBandwidthHz;
        private bool _preDecodeCaptured;

        public string SourceName => "SDR";
        public bool IsSdr => true;
        public long DecodeFrequencyHz => _frequencyHz;
        public long MaxFrequencyHz => long.MaxValue;

        public void BeginDecode(bool sstv)
        {
            if (!_preDecodeCaptured) { _preDecodeMode = _mode; _preDecodeBandwidthHz = _bandwidthHz; _preDecodeCaptured = true; }
            // SSTV from the ISS (145.800 MHz) is FM; everything on HF is USB, and so are the digital modes
            Mode = sstv && FrequencyHz >= 30_000_000 ? DemodMode.Nfm : DemodMode.Usb;
        }

        public void EndDecode()
        {
            if (!_preDecodeCaptured) return;
            Mode = _preDecodeMode;
            ApplyBandwidth(_preDecodeBandwidthHz);
            _preDecodeCaptured = false;
        }

        public void TuneTo(long hz, bool sstv)
        {
            FrequencyHz = hz;
            if (sstv) Mode = hz >= 30_000_000 ? DemodMode.Nfm : DemodMode.Usb;
            OnVfoChanged(hz, hz, "A");
        }

        // ----- tuning step / squelch / bandwidth (bar under the panadapter) -----
        public static readonly StepOption[] StepOptions =
            new long[] { 100, 500, 1_000, 5_000, 6_250, 8_330, 9_000, 10_000, 12_500, 20_000, 25_000, 50_000, 100_000, 200_000 }
                .Select(hz => new StepOption(hz)).ToArray();

        private StepOption _selectedStep;
        private int _bandwidthHz;

        public StepOption SelectedStep
        {
            get => _selectedStep;
            set
            {
                if (value == null || !Set(ref _selectedStep, value)) return;
                _s.StepHz = value.Hz;
                Save();
                OnPropertyChanged(nameof(VfoSmallStepHz)); OnPropertyChanged(nameof(VfoMedStepHz)); OnPropertyChanged(nameof(VfoBigStepHz));
            }
        }

        // The VFO's +/-, ++/-- and +++/--- buttons: 1, 10 and 100 steps.
        public long VfoSmallStepHz => _selectedStep.Hz;
        public long VfoMedStepHz => _selectedStep.Hz * 10;
        public long VfoBigStepHz => _selectedStep.Hz * 100;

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
        // "off" kept as-is (English technical term, same in both languages - consistent with ShortwaveViewModel)
        public bool SquelchOpen { get; private set; } = true;
        public string SnrText => _running ? $"SNR {_engine.ChannelSnrDb:0} dB" : "";

        // ----- CTCSS / DCS of the tuned channel (NFM) -----
        public bool ToneVisible => _running && _mode == DemodMode.Nfm;
        public bool ToneFound => _engine.Tones.CtcssHz != null || _engine.Tones.DcsCode != null;
        public string ToneText
        {
            get
            {
                var t = _engine.Tones;
                var c = t.CtcssHz != null ? t.CtcssText : "–";
                var d = t.DcsCode != null ? t.DcsText + (t.DcsInverted ? " inv." : "") : "–";
                return $"CTCSS {c}   DCS {d}";
            }
        }
        public string ToneTooltip => SDRCrew.Web.Loc.T(
            "Tono sub-audio della trasmissione: CTCSS (tono continuo) o DCS (codice digitale), come nello scanner. Compare dopo qualche secondo di ascolto, solo in NFM.",
            "Sub-audible tone of the transmission: CTCSS (continuous tone) or DCS (digital code), like in the scanner. It appears after a few seconds of listening, NFM only.");

        // ----- AF DSP: Notch / Contour / Noise Blanker / DNR -----
        public bool NotchEnabled
        {
            get => _s.NotchEnabled;
            set { if (_s.NotchEnabled == value) return; _s.NotchEnabled = value; OnPropertyChanged(); _engine.SetNotch(value, _s.NotchFrequencyHz); Save(); }
        }
        public double NotchFrequencyHz
        {
            get => _s.NotchFrequencyHz;
            set
            {
                var v = Math.Clamp(value, 100, 3_000);
                if (Math.Abs(_s.NotchFrequencyHz - v) < 1) return;
                _s.NotchFrequencyHz = v;
                OnPropertyChanged(); OnPropertyChanged(nameof(NotchFrequencyLabel));
                _engine.SetNotch(_s.NotchEnabled, v);
                Save();
            }
        }
        public string NotchFrequencyLabel => $"{_s.NotchFrequencyHz:0} Hz";

        public bool ContourEnabled
        {
            get => _s.ContourEnabled;
            set { if (_s.ContourEnabled == value) return; _s.ContourEnabled = value; OnPropertyChanged(); _engine.SetContour(value, _s.ContourFrequencyHz, _s.ContourGainDb); Save(); }
        }
        public double ContourFrequencyHz
        {
            get => _s.ContourFrequencyHz;
            set
            {
                var v = Math.Clamp(value, 300, 3_000);
                if (Math.Abs(_s.ContourFrequencyHz - v) < 1) return;
                _s.ContourFrequencyHz = v;
                OnPropertyChanged(); OnPropertyChanged(nameof(ContourFrequencyLabel));
                _engine.SetContour(_s.ContourEnabled, v, _s.ContourGainDb);
                Save();
            }
        }
        public string ContourFrequencyLabel => $"{_s.ContourFrequencyHz:0} Hz";
        public double ContourGainDb
        {
            get => _s.ContourGainDb;
            set
            {
                var v = Math.Clamp(value, -20, 20);
                if (Math.Abs(_s.ContourGainDb - v) < 0.1) return;
                _s.ContourGainDb = v;
                OnPropertyChanged(); OnPropertyChanged(nameof(ContourGainLabel));
                _engine.SetContour(_s.ContourEnabled, _s.ContourFrequencyHz, v);
                Save();
            }
        }
        public string ContourGainLabel => $"{_s.ContourGainDb:+0;-0} dB";

        public int NoiseBlankerLevel
        {
            get => _s.NoiseBlankerLevel;
            set
            {
                var v = Math.Clamp(value, 0, 10);
                if (_s.NoiseBlankerLevel == v) return;
                _s.NoiseBlankerLevel = v;
                OnPropertyChanged(); OnPropertyChanged(nameof(NoiseBlankerLabel));
                _engine.SetNoiseBlanker(v);
                Save();
            }
        }
        public string NoiseBlankerLabel => _s.NoiseBlankerLevel == 0 ? "off" : _s.NoiseBlankerLevel.ToString();

        public int DnrLevel
        {
            get => _s.DnrLevel;
            set
            {
                var v = Math.Clamp(value, 0, 10);
                if (_s.DnrLevel == v) return;
                _s.DnrLevel = v;
                OnPropertyChanged(); OnPropertyChanged(nameof(DnrLabel));
                _engine.SetDnr(v);
                Save();
            }
        }
        public string DnrLabel => _s.DnrLevel == 0 ? "off" : _s.DnrLevel.ToString();

        // ----- audio AGC: on = the sound is levelled whatever the signal (and the RF gain); off = a fixed audio gain, so the RF gain is heard -----
        public bool AgcOn
        {
            get => !_s.AgcOff;
            set
            {
                if (_s.AgcOff == !value) return;
                _s.AgcOff = !value;
                OnPropertyChanged(); OnPropertyChanged(nameof(ManualGainVisibility));
                _engine.SetAgc(_s.AgcOff, _s.ManualAfGainDb);
                Save();
            }
        }
        public System.Windows.Visibility ManualGainVisibility => _s.AgcOff ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        public int ManualAfGain
        {
            get => _s.ManualAfGainDb;
            set
            {
                var v = Math.Clamp(value, 0, 80);
                if (_s.ManualAfGainDb == v) return;
                _s.ManualAfGainDb = v;
                OnPropertyChanged(); OnPropertyChanged(nameof(ManualAfGainLabel));
                _engine.SetAgc(_s.AgcOff, v);
                Save();
            }
        }
        public string ManualAfGainLabel => _s.ManualAfGainDb + " dB";
        public string AgcLabel => SDRCrew.Web.Loc.T("AGC audio", "Audio AGC");
        public string AgcTip => SDRCrew.Web.Loc.T(
            "Acceso, il volume è sempre livellato e il controllo di guadagno RF non si sente (si vede solo sullo spettro e sullo S-meter). Spento, il guadagno audio è fisso (il cursore) e il volume segue il segnale e il guadagno RF.",
            "On, the volume is always levelled and the RF gain is not heard (only seen on the spectrum and S-meter). Off, the audio gain is fixed (the slider) and the volume follows the signal and the RF gain.");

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
        public string IdentifyText => SDRCrew.Web.Loc.T("🔎 Identifica", "🔎 Identify");
        public string IdentifyTip => SDRCrew.Web.Loc.T("Cerca la frequenza sintonizzata nell'archivio dei segnali (Signal Identification Wiki)", "Look up the tuned frequency in the signal database (Signal Identification Wiki)");
        public TranscriptPanel Transcript { get; }

        // ----- automatic identification of a steady signal (off by default) -----
        private long _autoFreq; private DateTime _autoSince = DateTime.UtcNow, _autoLast = DateTime.MinValue; private bool _autoBusy;
        private string _autoResult = "";
        public bool AutoIdentify
        {
            get => _s.AutoIdentify;
            set { if (_s.AutoIdentify == value) return; _s.AutoIdentify = value; OnPropertyChanged(); if (!value) AutoResult = ""; Save(); }
        }
        public string AutoIdentifyText => SDRCrew.Web.Loc.T("Identifica da solo i segnali fermi", "Identify steady signals by itself");
        public string AutoIdentifyTip => SDRCrew.Web.Loc.T("Quando resti su una frequenza con un segnale, lo misura (al massimo una volta ogni 30 secondi) e propone i candidati dell'archivio dei segnali; ogni risultato va nel Diario.", "When you stay on a frequency with a signal it measures it (at most once every 30 seconds) and proposes candidates from the signal database; every result goes to the Diary.");
        public string AutoResult { get => _autoResult; private set { if (Set(ref _autoResult, value)) OnPropertyChanged(nameof(HasAutoResult)); } }
        public bool HasAutoResult => _autoResult.Length > 0;

        // ----- known signals marked on the panadapter (3.4): the database frequencies inside the window, a click near one tunes exactly to it -----
        private int _markerTick;
        public event Action<IReadOnlyList<Controls.PanMarker>?>? MarkersChanged;
        public bool KnownMarkers
        {
            get => _s.KnownMarkers;
            set { if (_s.KnownMarkers == value) return; _s.KnownMarkers = value; OnPropertyChanged(); _markerTick = 0; UpdateMarkers(); Save(); }
        }
        public string KnownMarkersText => SDRCrew.Web.Loc.T("Segnala sullo spettro i segnali noti", "Mark known signals on the spectrum");
        public string KnownMarkersTip => SDRCrew.Web.Loc.T("Disegna sullo spettro le frequenze dell'archivio dei segnali (Signal Identification Wiki) che cadono nella finestra; un clic vicino a una la sintonizza. Serve l'archivio scaricato nella scheda Identifica.", "Draws on the spectrum the frequencies of the signal database (Signal Identification Wiki) that fall inside the window; a click near one tunes to it. Needs the database downloaded in the Identify tab.");

        private void UpdateMarkers()
        {
            if (!_s.KnownMarkers || !_running) { MarkersChanged?.Invoke(null); return; }
            var db = SDRCrew.Web.Services.SigId.SigIdService.Database;
            if (db == null) { MarkersChanged?.Invoke(null); return; }
            var c = _engine.CenterFrequencyHz; var half = 1_000_000L;
            var list = new List<Controls.PanMarker>();
            foreach (var sg in db.Signals)
                foreach (var f in sg.Frequencies)
                    if (f.Value >= c - half && f.Value <= c + half) list.Add(new Controls.PanMarker(f.Value, sg.Name, 1));
            MarkersChanged?.Invoke(list.Count > 120 ? list.Take(120).ToList() : list);
        }

        // ----- command box: «ascolta 118.1 am», «cerca segnali sui 2 metri», «avvia» (plain rules, see CommandParser) -----
        private string _commandText = "", _commandResult = "";
        public string CommandText { get => _commandText; set => Set(ref _commandText, value); }
        public string CommandResult { get => _commandResult; private set { if (Set(ref _commandResult, value)) OnPropertyChanged(nameof(HasCommandResult)); } }
        public bool HasCommandResult => _commandResult.Length > 0;
        public string CommandHint => SDRCrew.Web.Loc.T("Comando (scrivi «aiuto»)", "Command (type \"help\")");
        public string CommandTip => SDRCrew.Web.Loc.T("Per esempio: ascolta 118.1 am · sintonizza 145.500 fm · cerca segnali sui 2 metri · avvia · ferma · identifica", "For example: tune 118.1 am · listen 145.500 fm · search the 2 meter band · start · stop · identify");

        /// <summary>Runs a sentence typed or spoken in the main window's command bar; returns what was understood (or why not).</summary>
        public string Execute(string text)
        {
            CommandText = text;
            RunCommand();
            return CommandResult;
        }

        /// <summary>True when the last command was done and its text can be cleared from the bar.</summary>
        public bool LastCommandDone => _commandText.Length == 0;

        public void RunCommand()
        {
            var c = SDRCrew.Web.Services.Assistant.CommandParser.Parse(_commandText);
            switch (c.Kind)
            {
                case SDRCrew.Web.Services.Assistant.CommandKind.Tune:
                    if (c.Mode is { } md) Mode = md;
                    TuneTo(c.FrequencyHz, false);
                    if (!_running && StartCommand.CanExecute(null)) StartCommand.Execute(null);
                    break;
                case SDRCrew.Web.Services.Assistant.CommandKind.Start: if (!_running && StartCommand.CanExecute(null)) StartCommand.Execute(null); break;
                case SDRCrew.Web.Services.Assistant.CommandKind.Stop: if (_running && StopCommand.CanExecute(null)) StopCommand.Execute(null); break;
                case SDRCrew.Web.Services.Assistant.CommandKind.Identify: _ = IdentifyNowAsync(); break;
                case SDRCrew.Web.Services.Assistant.CommandKind.Watch:
                    if (c.FrequencyHz > 0) { TuneTo(c.FrequencyHz, false); Mode = SDRCrew.Web.Services.Assistant.CommandParser.DefaultMode(c.FrequencyHz); }
                    _watchSignal = true; _watchWasOpen = SquelchOpen;
                    if (!_running && StartCommand.CanExecute(null)) StartCommand.Execute(null);
                    break;
                case SDRCrew.Web.Services.Assistant.CommandKind.Unwatch: _watchSignal = false; break;
            }
            CommandResult = c.Note;
            if (c.Kind is SDRCrew.Web.Services.Assistant.CommandKind.Tune or SDRCrew.Web.Services.Assistant.CommandKind.Start or SDRCrew.Web.Services.Assistant.CommandKind.Stop) CommandText = "";
        }

        private bool _watchSignal, _watchWasOpen; private DateTime _watchLast = DateTime.MinValue;

        /// <summary>Called every tick: a notification when the squelch opens after an «avvisami» command (at most one a minute).</summary>
        private void WatchTick()
        {
            if (!_watchSignal) return;
            var open = SquelchOpen;
            if (open && !_watchWasOpen && (DateTime.UtcNow - _watchLast).TotalSeconds >= 60)
            {
                _watchLast = DateTime.UtcNow;
                var mhz = (_frequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);
                Infrastructure.ToastNotifier.Show(SDRCrew.Web.Loc.T("Segnale sulla frequenza", "Signal on the frequency"), $"{mhz} MHz");
                SDRCrew.Web.Services.Diary.Diary.Add(SDRCrew.Web.Services.Diary.DiaryKind.Other, mhz + " MHz", SDRCrew.Web.Loc.T("Lo squelch si e' aperto (avviso richiesto col comando).", "The squelch opened (alert asked for with the command)."), _frequencyHz);
            }
            _watchWasOpen = open;
        }

        private async Task IdentifyNowAsync()
        {
            var meas = _running ? await MeasureSignalAsync() : null;
            (Application.Current.MainWindow as MainWindow)?.ShowSignalId(_frequencyHz / 1e6, BandwidthHz, meas);
        }

        private static readonly string[] AlertCategories = { "milit", "radar", "jam", "interfer" };

        private async void AutoIdentifyTick()
        {
            if (!_s.AutoIdentify || !_running || _autoBusy || _mode == DemodMode.Wfm) { _autoSince = DateTime.UtcNow; _autoFreq = _frequencyHz; return; }
            if (_autoFreq != _frequencyHz) { _autoFreq = _frequencyHz; _autoSince = DateTime.UtcNow; return; }
            var now = DateTime.UtcNow;
            if ((now - _autoSince).TotalSeconds < 6 || (now - _autoLast).TotalSeconds < 30) return;
            _autoBusy = true; _autoLast = now;
            try
            {
                var f = _frequencyHz;
                var m = await MeasureSignalAsync();
                if (m == null || m.SnrDb < 15 || m.Bandwidth99Hz <= 0 || f != _frequencyHz) return;
                var hits = await Task.Run(() => SDRCrew.Web.Services.SigId.SigIdService.Identify(f, m));
                var mhz = (f / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);
                var khz = (m.Bandwidth99Hz / 1000).ToString("0.0", CultureInfo.InvariantCulture);
                var traits = m.Traits;
                var feat = traits == null ? "" : traits.Modulation + (traits.BaudHz > 0 ? ", " + traits.BaudHz.ToString("0.#", CultureInfo.InvariantCulture) + " baud" : "");
                var key = "unk:" + (f / 1000);
                if (hits.Count == 0)
                {
                    AutoResult = SDRCrew.Web.Loc.T($"{mhz} MHz: segnale misurato ({khz} kHz), nessun candidato nell'archivio.", $"{mhz} MHz: signal measured ({khz} kHz), no candidate in the database.");
                    SDRCrew.Web.Services.Diary.Diary.AddOnce(key, SDRCrew.Web.Services.Diary.DiaryKind.Unknown, mhz + " MHz", SDRCrew.Web.Loc.T("Segnale misurato, nessun candidato. ", "Signal measured, no candidate. ") + feat, f);
                    return;
                }
                var names = string.Join(" · ", hits.Select(h => h.Signal.Name));
                // a candidate in a category worth knowing about (military, radar, jammer): a notification as well
                var alert = hits.FirstOrDefault(h => h.Signal.Categories.Any(c => AlertCategories.Any(a => c.Contains(a, StringComparison.OrdinalIgnoreCase))));
                if (alert != null)
                    Infrastructure.ToastNotifier.Show(SDRCrew.Web.Loc.T("Segnale da guardare", "Signal worth a look"), $"{mhz} MHz: {alert.Signal.Name} ({string.Join(", ", alert.Signal.Categories)})");
                AutoResult = SDRCrew.Web.Loc.T($"{mhz} MHz — forse: {names}", $"{mhz} MHz — maybe: {names}");
                SDRCrew.Web.Services.Diary.Diary.AddOnce(key, SDRCrew.Web.Services.Diary.DiaryKind.Unknown, mhz + " MHz", SDRCrew.Web.Loc.T("Candidati: ", "Candidates: ") + names + (feat.Length > 0 ? " (" + feat + ")" : ""), f);
            }
            catch { /* identification is an extra: it must never disturb reception */ }
            finally { _autoBusy = false; }
        }

        /// <summary>Listens to the raw IQ for about 3 seconds and measures the signal on the tuned frequency (null when the receiver is not running).</summary>
        public async Task<SDRCrew.Web.Services.SigId.SignalMeasurement?> MeasureSignalAsync()
        {
            if (!_running) return null;
            var m = new SDRCrew.Web.Services.SigId.SignalMeasurer(_frequencyHz - _engine.CenterFrequencyHz);
            void H(byte[] iq, int n) { lock (m) m.Add(iq, n); }
            _engine.IqBlock += H;
            try
            {
                for (var i = 0; i < 40 && _running; i++) { await Task.Delay(100); lock (m) { if (m.SecondsCollected >= 3) break; } }
            }
            finally { _engine.IqBlock -= H; }
            lock (m) return m.Result();
        }
        public string SampleText => SDRCrew.Web.Loc.T("📥 Salva come esempio", "📥 Save as example");
        public string SampleTip => SDRCrew.Web.Loc.T("Salva 5 secondi del segnale sintonizzato, con il nome che gli dai, nella tua raccolta locale (cartella sigid-samples dei dati di SDRCrew). Non viene inviato nulla.", "Saves 5 seconds of the tuned signal, with the name you give it, in your local collection (sigid-samples folder of the SDRCrew data). Nothing is sent anywhere.");

        /// <summary>Records 5 s of the raw IQ and stores it with the user's label and the measurement; returns the file name, or null if the receiver is not running.</summary>
        public async Task<string?> SaveSampleAsync(string label)
        {
            if (!_running) return null;
            var rec = new SDRCrew.Web.Services.SigId.SignalSampleStore.Recorder(5);
            var meas = new SDRCrew.Web.Services.SigId.SignalMeasurer(_frequencyHz - _engine.CenterFrequencyHz);
            void H(byte[] iq, int n) { rec.Add(iq, n); lock (meas) meas.Add(iq, n); }
            _engine.IqBlock += H;
            try { for (var i = 0; i < 100 && _running && !rec.Full; i++) await Task.Delay(100); }
            finally { _engine.IqBlock -= H; }
            if (!rec.Full) return null;
            SDRCrew.Web.Services.SigId.SignalMeasurement? m; lock (meas) m = meas.Result();
            return SDRCrew.Web.Services.SigId.SignalSampleStore.Save(label, _frequencyHz, _engine.CenterFrequencyHz, rec.Bytes(), m);
        }
        public bool NeuralAvailable => _engine.NeuralAvailable;
        public string NeuralTip => SDRCrew.Web.Loc.T(
            "Riduzione del rumore con rete neurale (RNNoise): toglie il fruscio e lascia la voce. Per le modulazioni strette (SSB, AM, FM stretta), non per la FM broadcast. A 10 usa solo l'audio pulito, più basso ne mescola una parte con l'originale.",
            "Neural noise suppression (RNNoise): removes the hiss and keeps the voice. For narrow modes (SSB, AM, narrow FM), not broadcast FM. At 10 only the cleaned audio is used, lower values mix part of it with the original.");
        // ----- S-meter -----
        // The dongle has no absolute reference, so the dBm are an estimate: the channel power relative to the ADC's full scale, minus
        // the tuner gain, plus the input level that fills the ADC at 0 dB gain, plus the user's own calibration offset. That level
        // (-45 dBm) is chosen so a channel with nothing in it reads about -125 dBm, the R820T's thermal noise floor for a ~15 kHz
        // channel. With tuner AGC the real gain is unknown (30 dB is assumed) and the reading is marked "≈".
        private const double FullScaleDbmAtZeroGain = -45, AssumedAgcGainDb = 30;
        private double _signalDbm = -150;
        // the level is at the converter's own noise floor: the signal is at most what is shown ("<")
        private bool _signalAtLimit;
        private bool SignalAtLimit { get => _signalAtLimit; set { if (_signalAtLimit == value) return; _signalAtLimit = value; OnPropertyChanged(nameof(SMeterReadingText)); } }

        public double SignalDbm
        {
            get => _signalDbm;
            private set { if (Set(ref _signalDbm, value)) { OnPropertyChanged(nameof(SMeterReadingText)); OnPropertyChanged(nameof(SMeterDbmText)); } }
        }
        // S9 = -73 dBm below 30 MHz, -93 dBm above (IARU region 1)
        public double SMeterS9Dbm => _frequencyHz >= 30_000_000 ? -93 : -73;
        public bool SMeterActive => _running;
        public bool SMeterApprox => _s.TunerAgc && _s.DirectSamplingMode == 0;
        // Same segmented-bar S-meter as KiwiSDR: an external readout text (SMeter's own analogue-dial
        // readout doesn't exist on SMeterBar) built the same way, plus the "≈" this tab alone needs
        // when the tuner AGC's real gain - and so the true 0 dBFS reference - is unknown.
        public string SMeterReadingText => SMeterActive ? (_signalAtLimit ? "<" : SMeterApprox ? "≈" : "") + Controls.SMeter.SText(_signalDbm, SMeterS9Dbm) : "–";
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
        public string SMeterCalText => _s.SMeterCalDb == 0 ? Res.Strings.Spectrum_CalibrationZero
            : string.Format(CultureInfo.InvariantCulture, Res.Strings.Spectrum_CalibrationFormat, _s.SMeterCalDb.ToString("+0;-0", CultureInfo.InvariantCulture));

        private void UpdateSignal()
        {
            // an RSP reports the gain it really uses (LNA state and IF gain reduction, also under its AGC); the rtl_tcp slider means nothing to it
            var gain = SDRCrew.Desktop.Infrastructure.SignalGain.Effective(_selectedDevice?.Index ?? _s.DeviceIndex, _s.DirectSamplingMode, _s.TunerAgc, _engine.ManualGainTenthsDb / 10.0);
            SignalDbm = SDRCrew.Desktop.Infrastructure.SignalGain.Dbm(_selectedDevice?.Index ?? _s.DeviceIndex, _engine.ChannelPowerDbfs, _engine.ChannelBandwidthHz, _engine.ChannelSampleRateHz, gain, out var atLimit) + _s.SMeterCalDb;
            SignalAtLimit = atLimit;
        }

        // Bandwidth slider: logarithmic, 100 Hz .. 250 kHz - the mouse still drags smoothly across
        // the whole range (a linear step here would make narrow CW-width bandwidths impossible to
        // land on precisely), but the resulting Hz value snaps to the nearest 50 Hz step instead of
        // whatever odd number the log curve happens to land on (e.g. "3.001 Hz" instead of a clean
        // "3.000 Hz" or "3.050 Hz").
        private const int BandwidthStepHz = 50;
        public double BandwidthSlider
        {
            get => Math.Log(_bandwidthHz / MinBandwidthHz) / Math.Log(MaxBandwidthHz / MinBandwidthHz);
            set
            {
                var raw = MinBandwidthHz * Math.Pow(MaxBandwidthHz / MinBandwidthHz, Math.Clamp(value, 0, 1));
                ApplyBandwidth((int)(Math.Round(raw / BandwidthStepHz) * BandwidthStepHz));
            }
        }

        public int BandwidthHz => _bandwidthHz;
        public string PassbandTitle => SDRCrew.Web.Loc.T("Banda passante", "Passband").ToUpperInvariant();
        public string PassbandHint => SDRCrew.Web.Loc.T("Trascina i bordi arancioni per allargare o stringere la banda e togliere i disturbi vicini al segnale.", "Drag the orange edges to widen or narrow the band and cut interference next to the signal.");

        /// <summary>An edge of the passband view was dragged: sets the bandwidth so that edge lands there (the other follows the mode).</summary>
        public void SetPassbandEdge(bool high, double hz)
        {
            var shift = ActiveShiftHz;
            double bw;
            if (_mode == DemodMode.Usb) { if (!high) return; bw = hz - shift; }
            else if (_mode == DemodMode.Lsb) { if (high) return; bw = shift - hz; }
            else bw = 2 * Math.Abs(hz - shift);
            ApplyBandwidth((int)(Math.Round(bw / BandwidthStepHz) * BandwidthStepHz));
        }
        public string BandwidthText => _bandwidthHz.ToString("N0", CultureInfo.GetCultureInfo("it-IT")) + " Hz";
        private double SsbGapHz => _bandwidthHz >= 1000 ? 150 : 0;       // the SSB passband starts this far above the carrier
        public double PassbandLowHz => (_mode == DemodMode.Lsb ? -_bandwidthHz : _mode == DemodMode.Usb ? SsbGapHz : -_bandwidthHz / 2.0) + ActiveShiftHz;
        public double PassbandHighHz => (_mode == DemodMode.Lsb ? -SsbGapHz : _mode == DemodMode.Usb ? _bandwidthHz : _bandwidthHz / 2.0) + ActiveShiftHz;

        // ---- CW / FSK: shift of the passband ("offset") and CW pitch ----
        private int _shiftHz;
        private int ActiveShiftHz => _mode == DemodMode.Lsb ? -_shiftHz : IsShiftMode ? _shiftHz : 0;     // LSB: a positive PBT moves the window down in frequency (up in audio)
        public bool IsShiftMode => _mode == DemodMode.Cw || _mode == DemodMode.Fsk || _mode == DemodMode.Usb || _mode == DemodMode.Lsb;
        private bool IsSsb => _mode == DemodMode.Usb || _mode == DemodMode.Lsb;
        public string ShiftLabelText => IsSsb ? "PBT" : Res.Strings.Spectrum_ShiftLabel;
        public string ShiftTip => IsSsb
            ? SDRCrew.Web.Loc.T("PBT (Pass Band Tuning): sposta la finestra di ascolto in su o in giù lungo l'audio senza cambiare il tono di nessuna stazione, per tagliare un disturbo vicino. Positivo = taglia i bassi e fa passare più acuti. Da -150 a +1000 Hz.",
                "PBT (Pass Band Tuning): moves the listening window up or down the audio without changing the pitch of any station, to cut a nearby interferer. Positive = cuts the lows and lets more highs through. -150 to +1000 Hz.")
            : Res.Strings.Spectrum_ShiftTooltip;
        public System.Windows.Visibility ShiftVisibility => IsShiftMode ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        public System.Windows.Visibility PitchVisibility => _mode == DemodMode.Cw || _mode == DemodMode.Fsk ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        public System.Windows.Visibility AutoCwVisibility => _mode == DemodMode.Cw ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        private int ActivePitchHz => _mode == DemodMode.Fsk ? _s.FskPitchHz : _s.CwPitchHz;
        public double ShiftRange => _mode == DemodMode.Fsk ? 3000 : IsSsb ? 1000 : 1200;
        public double ShiftMin => IsSsb ? -150 : -ShiftRange;
        public double ShiftSlider
        {
            get => _shiftHz;
            set
            {
                var hz = (int)(Math.Round(Math.Clamp(value, ShiftMin, ShiftRange) / 10.0) * 10);
                if (hz == _shiftHz) return;
                _shiftHz = hz; _s.ShiftHz[_mode] = hz;
                _engine.SetShift(_shiftHz, ActivePitchHz); Save(); OnShiftChanged();
            }
        }
        public string ShiftText => $"{_shiftHz:+0;-0;0} Hz";

        // ---- CW auto-tune: finds the carrier near the tuned frequency and puts the offset on it, so that it is heard at the pitch ----
        private bool _autoCwBusy;
        public string AutoCwText => "Auto";
        public string AutoCwTip => SDRCrew.Web.Loc.T("Cerca la portante CW più forte vicino alla frequenza e corregge la sintonia su di essa: si sente esattamente al tono scelto (Tono). Serve la ricezione avviata.",
            "Finds the strongest CW carrier near the frequency and corrects the tuning onto it: it is heard exactly at the chosen pitch (Pitch). The receiver must be running.");
        /// <summary>Asks the view to tune the VFO to this frequency (the auto-tune of the CW tab).</summary>
        public event Action<long>? TuneRequested;
        public ICommand AutoCwCommand => _autoCwCommand ??= new RelayCommand(AutoCw, () => !_autoCwBusy);
        private ICommand? _autoCwCommand;
        private async void AutoCw()
        {
            if (_mode != DemodMode.Cw) return;
            if (!_running) { _statusText = SDRCrew.Web.Loc.T("Avvia la ricezione per l'auto-sintonia CW.", "Start the receiver for the CW auto-tune."); OnPropertyChanged(nameof(StatusLabel)); return; }
            _autoCwBusy = true;
            _statusText = SDRCrew.Web.Loc.T("Auto-sintonia CW: ascolto per un secondo…", "CW auto-tune: listening for a second…"); OnPropertyChanged(nameof(StatusLabel));
            try
            {
                var found = await _engine.MeasureCarrierAsync(1200);
                if (found is { } f && f.SnrDb >= 18)
                {
                    var hz = (long)Math.Round(f.Hz);
                    TuneRequested?.Invoke(_frequencyHz + hz);
                    _statusText = string.Format(CultureInfo.InvariantCulture, SDRCrew.Web.Loc.T("Auto-sintonia CW: portante a {0:+0;-0;0} Hz ({1:0} dB sopra il fondo), sintonia corretta: ora al tono di {2} Hz.", "CW auto-tune: carrier at {0:+0;-0;0} Hz ({1:0} dB above the floor), tuning corrected: now at the {2} Hz pitch."), hz, f.SnrDb, _s.CwPitchHz);
                }
                else _statusText = SDRCrew.Web.Loc.T("Auto-sintonia CW: nessuna portante abbastanza forte entro ±1200 Hz.", "CW auto-tune: no carrier strong enough within ±1200 Hz.");
            }
            catch (Exception ex) { _statusText = "Auto-sintonia CW: " + ex.Message; }
            finally { _autoCwBusy = false; OnPropertyChanged(nameof(StatusLabel)); }
        }
        public double PitchSlider
        {
            get => ActivePitchHz;
            set
            {
                var hz = (int)(Math.Round(Math.Clamp(value, 300, 1200) / 10.0) * 10);
                if (hz == ActivePitchHz) return;
                if (_mode == DemodMode.Fsk) _s.FskPitchHz = hz; else _s.CwPitchHz = hz;
                _engine.SetShift(_shiftHz, hz); Save();
                OnPropertyChanged(nameof(PitchSlider)); OnPropertyChanged(nameof(PitchText));
            }
        }
        public string PitchText => $"{ActivePitchHz} Hz";
        public ICommand? ShiftZeroCommand => _shiftZeroCommand ??= new RelayCommand(() => ShiftSlider = 0);
        // fine steps of 10 Hz: the slider alone cannot do them (a pixel of the slider is about 20 Hz over the wide FSK range)
        public ICommand ShiftDownCommand => _shiftDownCommand ??= new RelayCommand(() => ShiftSlider = _shiftHz - 10);
        public ICommand ShiftUpCommand => _shiftUpCommand ??= new RelayCommand(() => ShiftSlider = _shiftHz + 10);
        private ICommand? _shiftDownCommand, _shiftUpCommand;
        /// <summary>The wheel over the offset slider moves it by 10 Hz per notch (100 Hz with Shift held).</summary>
        public void ShiftWheel(int notches, bool coarse) => ShiftSlider = _shiftHz + notches * (coarse ? 100 : 10);
        private ICommand? _shiftZeroCommand;
        private int ShiftFor(DemodMode mode) =>
            (mode == DemodMode.Cw || mode == DemodMode.Fsk || mode == DemodMode.Usb || mode == DemodMode.Lsb) && _s.ShiftHz.TryGetValue(mode, out var hz)
                ? Math.Clamp(hz, mode == DemodMode.Fsk ? -3000 : mode == DemodMode.Cw ? -1200 : -150, mode == DemodMode.Fsk ? 3000 : mode == DemodMode.Cw ? 1200 : 1000) : 0;
        private void OnShiftChanged()
        {
            OnPropertyChanged(nameof(ShiftSlider)); OnPropertyChanged(nameof(ShiftText));
            OnPropertyChanged(nameof(PassbandLowHz)); OnPropertyChanged(nameof(PassbandHighHz));
        }

        private int BandwidthFor(DemodMode mode) =>
            _s.BandwidthHz.TryGetValue(mode, out var hz) && hz > 0 ? hz : Demodulator.DefaultBandwidthHz(mode);

        private void ApplyBandwidth(int hz)
        {
            hz = Math.Clamp(hz, (int)MinBandwidthHz, (int)MaxBandwidthHz);
            if (hz == _bandwidthHz) return;
            _bandwidthHz = hz;
            _s.BandwidthHz[_mode] = hz;
            _engine.SetBandwidth(hz);
            Save();
            OnBandwidthChanged();
        }

        private void OnBandwidthChanged()
        {
            OnPropertyChanged(nameof(BandwidthSlider)); OnPropertyChanged(nameof(BandwidthHz)); OnPropertyChanged(nameof(BandwidthText));
            OnPropertyChanged(nameof(PassbandLowHz)); OnPropertyChanged(nameof(PassbandHighHz));
        }

        // The view feeds each row to the panadapter (UI thread).
        public event Action<SpectrumRow>? RowReady;
        public event Action? Cleared;

        public ObservableCollection<DeviceInfo> Devices { get; } = new();
        public string[] SamplingModes { get; } =
        {
            Res.Strings.SamplingMode_Quadrature,
            Res.Strings.SamplingMode_DirectI,
            Res.Strings.SamplingMode_DirectQ,
        };

        public SpectrumSettings Settings => _s;
        public PcmAudioPlayer? Player { get => _player; private set => Set(ref _player, value); }

        public bool IsRunning => _running;
        public string StatusLabel => _running ? Res.Strings.Spectrum_Active : _statusText;

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _s.DeviceIndex = value.Index; Save(); HackrfSelectionChanged(); } }
        }

        public long FrequencyHz
        {
            get => _frequencyHz;
            set { if (Set(ref _frequencyHz, value)) OnPropertyChanged(nameof(FrequencyLabel)); }
        }

        public DemodMode Mode
        {
            get => _mode;
            set
            {
                if (!Set(ref _mode, value)) return;
                if (value != DemodMode.Nfm && _dvOn) DigitalVoiceOn = false;       // another mode picked: back to plain listening
                OnPropertyChanged(nameof(FrequencyLabel)); OnPropertyChanged(nameof(RdsVisible));
                // every change of mode starts from that mode's standard width (the slider then fine-tunes it)
                _bandwidthHz = Demodulator.DefaultBandwidthHz(value);
                _s.BandwidthHz[value] = _bandwidthHz;
                _engine.SetBandwidth(_bandwidthHz);
                _shiftHz = ShiftFor(value);
                _engine.SetShift(_shiftHz, value == DemodMode.Fsk ? _s.FskPitchHz : _s.CwPitchHz);
                OnPropertyChanged(nameof(PitchSlider)); OnPropertyChanged(nameof(PitchText)); OnPropertyChanged(nameof(AutoCwVisibility));
                // the demodulator itself is told here too, not only through the VFO's change event: a mode that reached the screen by another
                // road (a memory, a saved slot) used to leave the old detector running under the new name
                if (_running) { try { _manager.SetSpectrumAudioMode(value); } catch { /* the VFO event retries */ } }
                Save();
                OnBandwidthChanged();
                OnShiftChanged();
                OnPropertyChanged(nameof(ShiftVisibility)); OnPropertyChanged(nameof(PitchVisibility)); OnPropertyChanged(nameof(ShiftRange)); OnPropertyChanged(nameof(ShiftMin));
                OnPropertyChanged(nameof(ShiftLabelText)); OnPropertyChanged(nameof(ShiftTip));
            }
        }

        public string FrequencyLabel => $"{(_frequencyHz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture)} MHz · {_mode.ToString().ToUpperInvariant()}";

        // ----- display -----
        public string[] PaletteNames { get; } = SDRCrew.Desktop.Controls.PanPalettes.Names();
        public int PaletteIndex
        {
            get => Math.Clamp(_s.PaletteIndex, 0, SDRCrew.Desktop.Controls.PanPalettes.Count - 1);
            set { if (value < 0 || _s.PaletteIndex == value) return; _s.PaletteIndex = value; OnPropertyChanged(); Save(); }
        }
        public bool Display3D
        {
            get => _s.Display3D;
            set { if (_s.Display3D == value) return; _s.Display3D = value; OnPropertyChanged(); Save(); }
        }
        public string PaletteLabel => SDRCrew.Web.Loc.T("Colori", "Colours");
        public string Display3DLabel => SDRCrew.Web.Loc.T("Waterfall 3D (come lo 3DSS Yaesu)", "3D waterfall (like the Yaesu 3DSS)");

        public double DbRange
        {
            get => _s.DbRange;
            set { if (Math.Abs(_s.DbRange - value) > 0.01) { _s.DbRange = (int)Math.Round(value); OnPropertyChanged(); Save(); } }
        }

        public double Zoom
        {
            get => _zoom;
            set
            {
                var v = Math.Clamp(value, 1, 16); // same range as the panadapter's own mouse-wheel zoom
                if (Set(ref _zoom, v)) OnPropertyChanged(nameof(ZoomLabel));
            }
        }

        public string ZoomLabel => string.Format(CultureInfo.InvariantCulture, Res.Strings.Spectrum_ZoomFormat, _zoom.ToString("0.#", CultureInfo.InvariantCulture));
        // Same 1.4x step the mouse wheel over the panadapter already uses (Panadapter.OnMouseWheel) -
        // so the +/- buttons in the sidebar feel identical to scrolling.
        private void ZoomIn() => Zoom *= 1.4;
        private void ZoomOut() => Zoom /= 1.4;
        public double Meter { get => _meter; set => Set(ref _meter, value); }

        // ----- source settings -----
        public int DirectSamplingIndex
        {
            get => _s.DirectSamplingMode;
            set { if (_s.DirectSamplingMode != value) { _s.DirectSamplingMode = value; OnPropertyChanged(); _engine.SetDirectSampling(value); Save(); } }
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
                OnPropertyChanged();
                OnPropertyChanged(nameof(GainEnabled));
                _engine.SetGain(value, _s.ManualGainTenthsDb);
                Save();
            }
        }

        // ----- HackRF One card: shown instead of the RTL-SDR source controls when a HackRF is the chosen receiver -----
        // also for the "HackRF (not connected)" entry of the list (92), so the card can be seen before the receiver is plugged in
        public bool IsHackrf => (_selectedDevice?.Index ?? _s.DeviceIndex) == 92
            || SDRCrew.Web.Services.Soapy.SourceLimits.For(_selectedDevice?.Index ?? _s.DeviceIndex).Name == "HackRF";
        public bool IsNotHackrf => !IsHackrf;

        private void PushHackrf()
        {
            _engine.SetHackrfRateFactor(1 << Math.Clamp(_s.HackrfRateIndex, 0, 3));
            _engine.SetHackrf(IsHackrf, Stages.Amp, Stages.LnaDb, Stages.VgaDb, Stages.AntennaPower);
        }

        public string[] HackrfRates { get; } = { "2,048 MS/s (standard)", "4,096 MS/s", "8,192 MS/s", "16,384 MS/s" };
        public string HackrfRateText => SDRCrew.Web.Loc.T("Frequenza di campionamento (ampiezza dello spettro)", "Sample rate (width of the spectrum)");
        public string HackrfRateTip => SDRCrew.Web.Loc.T("Più alta = più spettro visibile in una volta, ma più carico sul PC e sulla USB. L'audio e i decoder restano a 2,048 MS/s, centrati sulla frequenza sintonizzata. Si applica al prossimo avvio.", "Higher = more spectrum visible at once, but more load on the PC and USB. Audio and decoders stay at 2.048 MS/s, centred on the tuned frequency. Applied the next time you start.");
        public int HackrfRateIndex
        {
            get => Math.Clamp(_s.HackrfRateIndex, 0, 3);
            set { if (_s.HackrfRateIndex != value) { _s.HackrfRateIndex = Math.Clamp(value, 0, 3); OnPropertyChanged(); PushHackrf(); Save(); } }
        }

        private void HackrfSelectionChanged()
        {
            OnPropertyChanged(nameof(IsHackrf)); OnPropertyChanged(nameof(IsNotHackrf));
            PushHackrf();
        }

        public string HackrfTitle => SDRCrew.Web.Loc.T("HackRF One · guadagno", "HackRF One · gain");
        public string HackrfAmpText => SDRCrew.Web.Loc.T("Amplificatore RF (+11 dB)", "RF amplifier (+11 dB)");
        public string HackrfAmpTip => SDRCrew.Web.Loc.T("Spento per partire. Accendilo solo per i segnali deboli: con segnali forti satura e crea falsi segnali.", "Off to start with. Turn it on only for weak signals: with strong signals it overloads and makes false signals.");
        public string HackrfLnaText => SDRCrew.Web.Loc.T("Guadagno IF (LNA)", "IF gain (LNA)");
        public string HackrfVgaText => SDRCrew.Web.Loc.T("Guadagno banda base (VGA)", "Baseband gain (VGA)");
        public string HackrfHint => SDRCrew.Web.Loc.T("Si parte con IF 16 e banda base 16, alzando i due insieme. Troppo poco: il segnale si perde nel rumore. Troppo: compaiono frequenze che non esistono.", "Start with IF 16 and baseband 16, raising the two together. Too little: the signal is lost in the noise. Too much: frequencies that do not exist appear.");
        public string HackrfPowerText => SDRCrew.Web.Loc.T("Alimenta l'antenna (5 V)", "Power the antenna (5 V)");
        public string HackrfPowerTip => SDRCrew.Web.Loc.T("Manda 5 V sul connettore d'antenna. Accendilo solo con un'antenna attiva o un LNA che lo richiedono: con altre antenne può rovinare qualcosa.", "Sends 5 V to the antenna connector. Turn it on only with an active antenna or an LNA that needs it: with other antennas it can damage something.");

        // the stages are shared with the other tabs (HackrfStages); this tab only shows them and pushes them to its engine
        public bool HackrfAmp
        {
            get => Stages.Amp;
            set => Stages.Set(value, Stages.LnaDb, Stages.VgaDb, Stages.AntennaPower);
        }

        public bool HackrfAntennaPower
        {
            get => Stages.AntennaPower;
            set => Stages.Set(Stages.Amp, Stages.LnaDb, Stages.VgaDb, value);
        }

        /// <summary>IF gain in 8 dB steps: 0 .. 5 = 0 .. 40 dB.</summary>
        public int HackrfLnaStep
        {
            get => Stages.LnaDb / 8;
            set => Stages.Set(Stages.Amp, Math.Clamp(value, 0, 5) * 8, Stages.VgaDb, Stages.AntennaPower);
        }

        /// <summary>Baseband gain in 2 dB steps: 0 .. 31 = 0 .. 62 dB.</summary>
        public int HackrfVgaStep
        {
            get => Stages.VgaDb / 2;
            set => Stages.Set(Stages.Amp, Stages.LnaDb, Math.Clamp(value, 0, 31) * 2, Stages.AntennaPower);
        }

        public string HackrfLnaLabel => Stages.LnaDb + " dB";
        public string HackrfVgaLabel => Stages.VgaDb + " dB";

        private void StagesChanged()
        {
            foreach (var n in new[] { nameof(HackrfAmp), nameof(HackrfAntennaPower), nameof(HackrfLnaStep), nameof(HackrfVgaStep), nameof(HackrfLnaLabel), nameof(HackrfVgaLabel) })
                OnPropertyChanged(n);
            PushHackrf();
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
                if (_dvPlayer != null) _dvPlayer.Volume = _s.VolumePercent / 100f;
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
                ApplyPlayerMute();
                if (_dvPlayer != null) _dvPlayer.Muted = value;
                Save();
            }
        }

        public string AudioInfo => _player == null ? "—" : $"{_player.SampleRate / 1000.0:0.#} kHz · buffer {_player.BufferedMilliseconds:0} ms";

        // ----- RDS (WFM only) -----
        public bool RdsVisible => _running && _mode == DemodMode.Wfm;
        public string RdsStation => _rdsStation.Trim().Length > 0 ? _rdsStation : Res.Strings.Spectrum_RdsSearching;
        public string RdsPi => _rdsPi.Length > 0 ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Spectrum_RdsPiPrefix, _rdsPi) : "";
        public string RdsText => _rdsText;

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
                _manager.RetuneSpectrum(_frequencyHz);
                _manager.SetSpectrumAudioMode(_mode);
                EnsurePlayerRate();
                RetuneDigitalVoice();
            }
            catch (Exception ex) { _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_RetuneErrorPrefix, ex.Message); OnPropertyChanged(nameof(StatusLabel)); }
        }


        // ----- IQ recording and playback of recordings -----
        private bool _filePlaying;
        private bool _seeking;
        private double _seekValue;

        public bool IsRecording => _engine.Recorder.IsRecording;
        public bool IsFilePlayback => _engine.IsFilePlayback;
        public string RecordButtonText => IsRecording ? Res.Strings.Iq_StopRecord : Res.Strings.Iq_Record;
        public string PauseButtonText => _engine.FilePaused ? "▶" : "⏸";
        public double FileDurationSeconds => Math.Max(1, _engine.FileDurationSeconds);
        public double FilePositionSeconds => _seeking ? _seekValue : _engine.FilePositionSeconds;

        public bool FileLoop
        {
            get => _engine.FileLoop;
            set { _engine.FileLoop = value; OnPropertyChanged(); }
        }

        public string RecordingText
        {
            get
            {
                var rec = _engine.Recorder;
                if (rec.IsRecording)
                {
                    var t = rec.Elapsed;
                    var text = string.Format(CultureInfo.InvariantCulture, Res.Strings.Iq_RecordingFormat,
                        $"{(int)t.TotalMinutes}:{t.Seconds:00}", ((rec.IsCompressing ? rec.DiskBytes : rec.BytesWritten) / 1_000_000.0).ToString("0", CultureInfo.InvariantCulture), Path.GetFileName(rec.FilePath ?? ""));
                    if (rec.DroppedBytes > 0) text += "\n" + string.Format(CultureInfo.InvariantCulture, Res.Strings.Iq_Dropped, rec.DroppedBytes / 1_000_000);
                    return text;
                }
                if (rec.Error != null) return string.Format(CultureInfo.InvariantCulture, Res.Strings.Iq_DiskFull, rec.Error);
                if (_engine.IsFilePlayback)
                    return string.Format(CultureInfo.InvariantCulture, Res.Strings.Iq_PlayingFormat, Path.GetFileName(_engine.FilePath ?? ""), (_engine.FileCenterHz / 1e6).ToString("0.###", CultureInfo.InvariantCulture));
                return Res.Strings.Iq_Hint;
            }
        }

        public string PlaybackText
        {
            get
            {
                static string Fmt(double sec) { var t = TimeSpan.FromSeconds(Math.Max(0, sec)); return $"{(int)t.TotalMinutes}:{t.Seconds:00}"; }
                return $"{Fmt(FilePositionSeconds)} / {Fmt(_engine.FileDurationSeconds)}";
            }
        }

        public void BeginSeek() { _seeking = true; _seekValue = _engine.FilePositionSeconds; }

        public void EndSeek(double seconds)
        {
            if (!_seeking) return;
            _seeking = false;
            _engine.SeekFile(seconds);
            RaiseIq();
        }

        private void RaiseIq()
        {
            OnPropertyChanged(nameof(IsRecording)); OnPropertyChanged(nameof(IsFilePlayback));
            OnPropertyChanged(nameof(RecordButtonText)); OnPropertyChanged(nameof(RecordingText));
            OnPropertyChanged(nameof(PauseButtonText)); OnPropertyChanged(nameof(PlaybackText));
            OnPropertyChanged(nameof(FileDurationSeconds));
            if (!_seeking) OnPropertyChanged(nameof(FilePositionSeconds));
            CommandManager.InvalidateRequerySuggested();
        }

        public bool CompressIqRecording
        {
            get => _s.CompressIqRecording;
            set { if (_s.CompressIqRecording == value) return; _s.CompressIqRecording = value; Save(); OnPropertyChanged(); }
        }

        private void ToggleRecord()
        {
            try
            {
                if (_engine.Recorder.IsRecording) _engine.StopRecording();
                else { _engine.Recorder.Compress = _s.CompressIqRecording; _engine.StartRecording(IqRecorder.DefaultFolder); }
            }
            catch (Exception ex)
            {
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Iq_RecordError, ex.Message),
                    Res.Strings.Iq_Section, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            RaiseIq();
        }

        private void OpenIqFolder()
        {
            try
            {
                Directory.CreateDirectory(IqRecorder.DefaultFolder);
                Process.Start(new ProcessStartInfo(IqRecorder.DefaultFolder) { UseShellExecute = true });
            }
            catch { /* best effort */ }
        }

        private void OpenIqFile()
        {
            var dialog = new OpenFileDialog
            {
                Title = Res.Strings.Iq_OpenDialogTitle,
                Filter = Res.Strings.Iq_OpenFilter,
                InitialDirectory = Directory.Exists(IqRecorder.DefaultFolder) ? IqRecorder.DefaultFolder : "",
            };
            if (dialog.ShowDialog(Application.Current?.MainWindow) != true) return;
            PlayIqFile(dialog.FileName);
        }

        private void CompressIqFile()
        {
            var dialog = new OpenFileDialog
            {
                Title = Res.Strings.Iq_CompressTitle,
                Filter = Res.Strings.Iq_CompressFilter,
                InitialDirectory = Directory.Exists(IqRecorder.DefaultFolder) ? IqRecorder.DefaultFolder : "",
            };
            if (dialog.ShowDialog(Application.Current?.MainWindow) != true) return;
            var path = dialog.FileName;
            Task.Run(() =>
            {
                string message;
                try
                {
                    var packed = path.EndsWith(IqCompressor.Extension, StringComparison.OrdinalIgnoreCase) && IqCompressor.IsCompressed(path);
                    var target = packed ? path.Substring(0, path.Length - IqCompressor.Extension.Length) : path + IqCompressor.Extension;
                    if (File.Exists(target)) throw new IOException(Path.GetFileName(target) + " exists");
                    if (packed) IqCompressor.Decompress(path, target); else IqCompressor.Compress(path, target);
                    double mb(string p) => new FileInfo(p).Length / 1048576.0;
                    message = string.Format(CultureInfo.InvariantCulture, Res.Strings.Iq_CompressDone, Path.GetFileName(target), mb(path), mb(target));
                }
                catch (Exception ex) { message = string.Format(CultureInfo.InvariantCulture, Res.Strings.Iq_CompressError, ex.Message); }
                Application.Current?.Dispatcher.Invoke(() => AppMessageBox.Show(Application.Current?.MainWindow, message, Res.Strings.Iq_Section, MessageBoxButton.OK, MessageBoxImage.Information));
            });
        }

        public void PlayIqFile(string path)
        {
            if (_running) Stop();
            try
            {
                Cleared?.Invoke();
                _manager.StartSpectrumFromFile(IqCompressor.PrepareForPlayback(path), _frequencyHz, _mode);
                FrequencyHz = _engine.CenterFrequencyHz;

                CreatePlayer();
                var (id, reader) = _engine.SubscribeAudio();
                _subscription = id;
                _ = Task.Run(() => PumpAsync(reader));

                _filePlaying = true;
                _running = true;
                PlayingSince = DateTime.UtcNow;
                _statusText = Res.Strings.Spectrum_Active;
                Transcript.ReceiverStateChanged(true);
            }
            catch (Exception ex)
            {
                _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Iq_OpenError, ex.Message);
                AppMessageBox.Show(Application.Current?.MainWindow, _statusText, Res.Strings.Iq_Section, MessageBoxButton.OK, MessageBoxImage.Warning);
                try { _manager.StopSpectrum(); } catch { }
                DisposePlayer();
            }
            RaiseRunning();
            RaiseIq();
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
                Cleared?.Invoke();

                await _manager.StartSpectrumAsync(device, _frequencyHz, _mode);

                CreatePlayer();
                var (id, reader) = _engine.SubscribeAudio();
                _subscription = id;
                _ = Task.Run(() => PumpAsync(reader));

                _filePlaying = false;
                _running = true;
                PlayingSince = DateTime.UtcNow;
                _statusText = Res.Strings.Spectrum_Active;
                Transcript.ReceiverStateChanged(true);
            }
            catch (Exception ex)
            {
                _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message);
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Spectrum_StartErrorDialog, ex.Message), Res.Strings.Spectrum_ModuleName,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                try { _manager.StopSpectrum(); } catch { }
                DisposePlayer();
            }
            finally { _busy = false; }
            RaiseRunning();
            _ = LoadDevicesAsync();
        }

        private void Stop()
        {
            try { _manager.StopSpectrum(); } catch { }
            Transcript.ReceiverStateChanged(false);
            _engine.UnsubscribeAudio(_subscription);
            DisposePlayer();
            DigitalHub.Shared.SourceStopped(this);
            _running = false;
            _filePlaying = false;
            _statusText = Res.Strings.Common_Stopped;
            Meter = 0;
            RaiseRunning();
            RaiseIq();
            _ = LoadDevicesAsync();
        }

        private async Task PumpAsync(ChannelReader<byte[]> reader)
        {
            try
            {
                await foreach (var chunk in reader.ReadAllAsync())
                {
                    _player?.Write(chunk, chunk.Length);
                    DigitalHub.Shared.Feed(this, chunk, _engine.AudioSampleRateHz);   // decodes only while the digital window listens to this receiver
                }
            }
            catch { /* stream closed */ }
        }

        private void CreatePlayer()
        {
            DisposePlayer();
            Player = new PcmAudioPlayer(_engine.AudioSampleRateHz)
            {
                Volume = _s.VolumePercent / 100f,
                Muted = EffectiveMuted,
                SuppressRemote = _dvOn && !_analogWithDv,
            };
        }

        // The demodulator's output rate depends on the mode (WFM higher than the others): follow it.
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

        // ----- Digital voice mode: the native DMR / P25 / NXDN / YSF / D-STAR / M17 receivers run on the Panadapter's own I/Q (no second dongle) -----
        private PanadapterDvDecoder? _dv; private PcmAudioPlayer? _dvPlayer; private bool _dvOn, _analogWithDv;
        private Channel<byte[]>? _dvQueue; private CancellationTokenSource? _dvCts;
        private string _dvStatus = "";
        public string DvStatus { get => _dvStatus; private set => Set(ref _dvStatus, value); }
        // the Panadapter's own audio is the FM noise of the digital signal: silent unless asked for
        private bool EffectiveMuted => _s.Muted || (_dvOn && !_analogWithDv);
        // with digital voice on, the Panadapter's own audio is only the FM noise of the digital signal: it must not reach the phone either (the phone follows one source at a time)
        private void ApplyPlayerMute() { var p = _player; if (p == null) return; p.Muted = EffectiveMuted; p.SuppressRemote = _dvOn && !_analogWithDv; }

        public bool DigitalVoiceOn
        {
            get => _dvOn;
            set
            {
                if (_dvOn == value) return;
                _dvOn = value;
                if (value && _mode != DemodMode.Nfm) Mode = DemodMode.Nfm;     // a digital repeater is received in narrow FM: spectrum and passband as for NFM
                OnPropertyChanged(); OnPropertyChanged(nameof(DvVisible));
                ApplyPlayerMute();
                ApplyDigitalVoice();
            }
        }
        public bool DvVisible => _dvOn;
        public static string[] DmrSlots => SDRCrew.Desktop.Views.Dv.DvViewModel.DmrSlots;
        public string DmrSlotLabel => SDRCrew.Web.Loc.T("Slot DMR da ascoltare", "DMR slot to listen to");
        public string DmrSlotTip => SDRCrew.Web.Loc.T("Un ripetitore DMR porta due conversazioni insieme. Auto: si ascolta chi parla per primo. Slot 1 o 2: solo quello. Con segnali deboli il numero dello slot a volte è letto male e può mancare un pezzo di audio.",
                                                    "A DMR repeater carries two conversations at once. Auto: you hear whoever talks first. Slot 1 or 2: only that one. On weak signals the slot number is sometimes misread and a bit of audio can be lost.");
        private int _dmrSlotIndex;      // 0 automatic; not saved
        public int DmrSlotIndex
        {
            get => _dmrSlotIndex;
            set { if (value < 0 || !Set(ref _dmrSlotIndex, value)) return; if (_dv != null) _dv.Pipeline.DmrSlotChoice = value; }
        }
        public bool AnalogWithDv
        {
            get => _analogWithDv;
            set { if (_analogWithDv == value) return; _analogWithDv = value; OnPropertyChanged(); ApplyPlayerMute(); }
        }
        public string DvTip => SDRCrew.Web.Loc.T("Voce digitale: decodifica DMR, P25 (fase 1 e 2), NXDN, YSF, D-STAR, M17, dPMR, X2-TDMA, EDACS e ProVoice sulla frequenza dove sei, con lo stesso dongle del Panadapter. L'audio analogico (il rumore del digitale) si spegne e si sente la voce decodificata.",
                                                  "Digital voice: decodes DMR, P25 (phase 1 and 2), NXDN, YSF, D-STAR, M17, dPMR, X2-TDMA, EDACS and ProVoice on the frequency you are on, with the Panadapter's own dongle. The analogue audio (the digital noise) is muted and the decoded voice is played.");
        public string AnalogWithDvText => SDRCrew.Web.Loc.T("🔈 Ascolta anche l'audio analogico", "🔈 Also listen to the analogue audio");
        public string DvTitle => SDRCrew.Web.Loc.T("VOCE DIGITALE", "DIGITAL VOICE");

        private void ApplyDigitalVoice()
        {
            var want = _dvOn && _running;
            if (want == (_dv != null)) return;
            if (!want) { StopDigitalVoice(); return; }
            try
            {
                var engine = _manager.DigitalVoice;
                _dvPlayer = new PcmAudioPlayer(DigitalVoiceEngine.SampleRateHz, DigitalVoiceEngine.Channels, prebufferMs: 400) { Volume = _s.VolumePercent / 100f, Muted = _s.Muted };
                _dv = new PanadapterDvDecoder(SpectrumEngine.CaptureSampleRateHz, _frequencyHz - _engine.CenterFrequencyHz,
                    text => OnDvEvent(text), pcm => OnDvAudio(pcm));
                _dv.Pipeline.DmrSlotChoice = _dmrSlotIndex;
                _dvAcc = null; _dvAccFrames = 0;
                _dvQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
                _dvCts = new CancellationTokenSource();
                var dv = _dv; var q = _dvQueue.Reader; var token = _dvCts.Token;
                _ = Task.Run(async () =>
                {
                    try { await foreach (var block in q.ReadAllAsync(token)) dv.ProcessIq(block, block.Length / 2); }
                    catch (OperationCanceledException) { }
                    catch { /* decoding is an extra: it must never disturb the spectrum */ }
                });
                _engine.IqBlock += OnDvIqBlock;
                DvStatus = DvListening;
                _dvFreq = _frequencyHz;
                ApplyPlayerMute();
            }
            catch (Exception ex) { StopDigitalVoice(); DvStatus = ex.Message; }
        }

        private void StopDigitalVoice()
        {
            _engine.IqBlock -= OnDvIqBlock;
            _dvCts?.Cancel(); _dvCts = null; _dvQueue?.Writer.TryComplete(); _dvQueue = null; _dv = null;
            var p = _dvPlayer; _dvPlayer = null; p?.Dispose();
            ApplyPlayerMute();
        }

        // The engine hands over blocks of 2048 samples (1 ms) and reuses their buffer: they are gathered into chunks of about 32 ms before they go to the decoding thread. One queue slot per
        // millisecond overflowed as soon as the thread was held up for a few dozen ms (a fifth of the blocks were lost, and with them every second word of the speech).
        private const int DvChunkFrames = 65536;
        private byte[]? _dvAcc; private int _dvAccFrames;
        private void OnDvIqBlock(byte[] iq, int frames)
        {
            var q = _dvQueue; if (q == null) return;
            var off = 0;
            while (off < frames)
            {
                _dvAcc ??= new byte[DvChunkFrames * 2];
                var take = Math.Min(frames - off, DvChunkFrames - _dvAccFrames);
                Buffer.BlockCopy(iq, off * 2, _dvAcc, _dvAccFrames * 2, take * 2);
                _dvAccFrames += take; off += take;
                if (_dvAccFrames == DvChunkFrames) { q.Writer.TryWrite(_dvAcc); _dvAcc = null; _dvAccFrames = 0; }
            }
        }

        private void OnDvAudio(short[] mono)
        {
            var player = _dvPlayer; if (player == null) return;
            var bytes = new byte[mono.Length * 4];
            for (var i = 0; i < mono.Length; i++) { var lo = (byte)(mono[i] & 0xFF); var hi = (byte)((mono[i] >> 8) & 0xFF); bytes[4 * i] = lo; bytes[4 * i + 1] = hi; bytes[4 * i + 2] = lo; bytes[4 * i + 3] = hi; }
            player.Write(bytes, bytes.Length);
        }

        private static string DvListening => SDRCrew.Web.Loc.T("In ascolto: nessun segnale digitale riconosciuto", "Listening: no digital signal recognised");
        private long _dvFreq; private DateTime _dvLastSeen;

        // Only the protocol being received is shown here (who talks is in the Digital Voice tab). Every receiver runs side by side, so the label follows whatever really decodes.
        private void OnDvEvent(string raw)
        {
            var proto = raw.StartsWith("DMR", StringComparison.Ordinal) ? "DMR" : raw.StartsWith("D-STAR", StringComparison.Ordinal) ? "D-STAR" : raw.StartsWith("P25", StringComparison.Ordinal) ? "P25"
                : raw.StartsWith("NXDN", StringComparison.Ordinal) ? "NXDN" : raw.StartsWith("YSF", StringComparison.Ordinal) ? "YSF" : raw.StartsWith("M17", StringComparison.Ordinal) ? "M17" : "";
            if (proto.Length == 0) return;
            var dv = _dv;
            _dispatcher.BeginInvoke(() =>
            {
                if (_dv == null || _dv != dv) return;                        // the decoder was restarted for another frequency in the meantime
                _dvLastSeen = DateTime.Now;
                DvStatus = SDRCrew.Web.Loc.T("Segnale ricevuto: ", "Signal received: ") + proto;
                _ = Task.Delay(20_000).ContinueWith(_ => _dispatcher.BeginInvoke(() => { if (_dv == dv && (DateTime.Now - _dvLastSeen).TotalSeconds >= 19) DvStatus = DvListening; }));
            });
        }

        // A different repeater is a different channel: the receivers start from scratch (no state of the previous signal, no stale label); small moves only follow the VFO.
        private void RetuneDigitalVoice()
        {
            if (_dv == null) return;
            if (Math.Abs(_frequencyHz - _dvFreq) < 1_000) { _dv.SetOffsetHz(_frequencyHz - _engine.CenterFrequencyHz); return; }
            StopDigitalVoice(); ApplyDigitalVoice();
        }

        private void RaiseRunning()
        {
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(StatusLabel));
            OnPropertyChanged(nameof(RdsVisible));
            CommandManager.InvalidateRequerySuggested();
            ApplyDigitalVoice();
            if (_running) DigitalHub.Shared.SourceStarted(this);
        }

        // Rows arrive at ~10 Hz on the read-loop thread: keep only the newest per UI turn.
        private void OnEngineRow(SpectrumRow row)
        {
            _pendingRow = row;
            if (Interlocked.Exchange(ref _rowScheduled, 1) == 1) return;
            _dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _rowScheduled, 0);
                var r = _pendingRow;
                if (r != null && _running) { UpdateSignal(); RowReady?.Invoke(r); }
            });
        }

        private void Tick()
        {
            // the engine can stop on its own (dongle unplugged, stream lost)
            if (_running && !_engine.IsRunning)
            {
                _engine.UnsubscribeAudio(_subscription);
                DisposePlayer();
                // free the dongle too, or the next Play finds it still claimed and never restarts (unplug / replug)
                try { _manager.StopSpectrum(); } catch { }
                _running = false;
                _statusText = _filePlaying ? Res.Strings.Iq_PlaybackEnded : Res.Strings.Common_StreamLost;
                _filePlaying = false;
                Meter = 0;
                RaiseRunning();
            }
            RaiseIq();
            AutoIdentifyTick();
            WatchTick();
            if (_s.KnownMarkers && ++_markerTick % 8 == 1) UpdateMarkers();
            OnPropertyChanged(nameof(AudioInfo));
            OnPropertyChanged(nameof(SMeterActive)); OnPropertyChanged(nameof(SMeterApprox)); OnPropertyChanged(nameof(SMeterS9Dbm));
            OnPropertyChanged(nameof(SMeterReadingText)); OnPropertyChanged(nameof(SMeterDbmText));
            SquelchOpen = _engine.SquelchIsOpen;
            OnPropertyChanged(nameof(SquelchOpen)); OnPropertyChanged(nameof(SnrText));
            OnPropertyChanged(nameof(ToneVisible)); OnPropertyChanged(nameof(ToneFound)); OnPropertyChanged(nameof(ToneText));

            if (_running && _mode == DemodMode.Wfm)
            {
                var rds = _engine.Rds;
                _rdsStation = rds.StationName ?? "";
                _rdsPi = rds.PiCode ?? "";
                _rdsText = rds.RadioText ?? "";
                OnPropertyChanged(nameof(RdsStation));
                OnPropertyChanged(nameof(RdsPi));
                OnPropertyChanged(nameof(RdsText));
            }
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
            var hasRds = _mode == DemodMode.Wfm && _rdsStation.Trim().Length > 0;
            var ticker = _mode == DemodMode.Wfm && _rdsText.Trim().Length > 0
                ? _rdsText.Trim()
                : string.Format(CultureInfo.InvariantCulture, Res.Strings.Spectrum_AnalogNoMetadata, mode);
            return new NowPlayingInfo(hasRds ? _rdsStation.Trim() : mhz + " MHz", ticker,
                string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_SourceLabel, Res.Strings.Tab_Spectrum),
                mode + (_rdsPi.Length > 0 && _mode == DemodMode.Wfm ? " · PI " + _rdsPi : ""), mhz + " MHz", mode, null, true, null);
        }

        private void PushSourceSettings()
        {
            _engine.SetGain(_s.TunerAgc, _s.ManualGainTenthsDb);
            _engine.SetRtlAgc(_s.RtlAgc);
            _engine.SetOffsetTuning(_s.OffsetTuning);
            _engine.SetDirectSampling(_s.DirectSamplingMode);
            _engine.SetFrequencyCorrection(_s.FrequencyCorrectionPpm);
            PushHackrf();
            _engine.SetNotch(_s.NotchEnabled, _s.NotchFrequencyHz);
            _engine.SetContour(_s.ContourEnabled, _s.ContourFrequencyHz, _s.ContourGainDb);
            _engine.SetNoiseBlanker(_s.NoiseBlankerLevel);
            _engine.SetDnr(_s.DnrLevel);
            _engine.SetAgc(_s.AgcOff, _s.ManualAfGainDb);
            _engine.SetNeural(_s.NeuralLevel);
        }

        private static int NearestGainIndex(int tenths) =>
            Array.IndexOf(SpectrumEngine.TunerGainStepsTenthsDb,
                SpectrumEngine.TunerGainStepsTenthsDb.OrderBy(g => Math.Abs(g - tenths)).First());

        private void Save() => _store.Save(_s);

        /// <summary>
        /// Reads the receiver list again (not while receiving). The list is read when the tab is built, at start-up, and a dongle that
        /// the system could not show at that moment (the previous copy of the program still letting go of it after an update, a slow USB
        /// hub) used to stay missing until the next start/stop: the tab now reads it again whenever it is shown.
        /// </summary>
        public void RefreshDevices()
        {
            if (_running) return;
            _ = LoadDevicesAsync();
        }

        /// <summary>True when the list has no dongle of the RTL family (index below 100): worth reading again shortly.</summary>
        public bool NoRtlListed => !Devices.Any(d => d.Index < 100);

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
                HackrfSelectionChanged();
            });
        }
    }
}
