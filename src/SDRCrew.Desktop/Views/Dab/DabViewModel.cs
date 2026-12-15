using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Models;
using SDRCrew.Web.Models.Dab;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Dab;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Dab
{
    public record ChannelOption(string Label, long FrequencyHz)
    {
        public string Text => $"{Label}  ·  {(FrequencyHz / 1e6).ToString("0.000", CultureInfo.InvariantCulture)} MHz";
    }

    /// <summary>One station of the saved station list: a service of an ensemble heard on a Band III channel.</summary>
    public class StationRow : ObservableObject
    {
        private bool _playing;
        private bool _isFavorite;
        private DabViewModel? _owner;

        public StationRow(CatalogEnsemble e, DabServiceRow s, bool isFavorite, DabViewModel owner)
        {
            SId = s.SId;
            ChannelLabel = e.ChannelLabel;
            _isFavorite = isFavorite;
            _owner = owner;
            Update(e, s);
        }

        public uint SId { get; }
        public string ChannelLabel { get; }

        // ChannelLabel is "5A".."13F": a plain string sort puts "11D" before "5D". Zero-padding the
        // leading channel number to 2 digits ("05A".."13F") makes the lexicographic order match the
        // numeric one, since every Band III channel number is 1 or 2 digits.
        public string ChannelSortKey
        {
            get
            {
                var i = 0;
                while (i < ChannelLabel.Length && char.IsDigit(ChannelLabel[i])) i++;
                return ChannelLabel[..i].PadLeft(2, '0') + ChannelLabel[i..];
            }
        }

        public string EnsembleLabel { get; private set; } = "";
        public string Label { get; private set; } = "";
        public string SIdText => "0x" + SId.ToString("X");
        public string TypeText { get; private set; } = "";
        public string TypeTooltip { get; private set; } = "";
        public bool IsDabPlus { get; private set; }
        public bool CanListen { get; private set; }
        public bool IsData { get; private set; }
        public Brush TypeBrush { get; private set; } = Brushes.Gray;

        // Station names are far better protected than the sound: below this share of good blocks a station is listed but mostly stays mute.
        private const int WeakBelowPercent = 90;
        public bool IsWeak { get; private set; }
        public string WeakText => SDRCrew.Web.Loc.T("segnale debole", "weak signal");
        public string? WeakTooltip { get; private set; }

        public bool IsPlaying
        {
            get => _playing;
            set { if (Set(ref _playing, value)) OnPropertyChanged(nameof(ActionText)); }
        }

        public bool IsFavorite
        {
            get => _isFavorite;
            set { if (Set(ref _isFavorite, value)) _owner?.PersistFavorite(ChannelLabel, SId, value); }
        }

        public string ActionText => _playing ? Res.Strings.Dab_ActionStop : Res.Strings.Dab_ActionListen;

        public void Update(CatalogEnsemble e, DabServiceRow s)
        {
            EnsembleLabel = e.EnsembleLabel ?? "";
            Label = s.Label;
            IsWeak = e.FibPercent > 0 && e.FibPercent < WeakBelowPercent;
            WeakTooltip = IsWeak ? string.Format(SDRCrew.Web.Loc.T("Ricevuto solo il {0}% dei dati durante la sintonizzazione: l'audio probabilmente non si sente. Prova a spostare l'antenna.",
                "Only {0}% of the data was received while tuning: there will probably be no sound. Try moving the antenna."), e.FibPercent) : null;
            IsData = s.IsDataService;
            IsDabPlus = !s.IsDataService && s.IsDabPlus;
            CanListen = !s.IsDataService && s.CanListen;
            (TypeText, TypeTooltip, TypeBrush) = IsData
                ? (Res.Strings.Dab_TypeData, Res.Strings.Dab_TypeDataTooltip, (Brush)Application.Current.FindResource("BlueBrush"))
                : IsDabPlus
                    ? ("DAB+", Res.Strings.Dab_TypeDabPlusTooltip, (Brush)Application.Current.FindResource("GreenBrush"))
                    : ("DAB", Res.Strings.Dab_TypeDabTooltip, (Brush)Application.Current.FindResource("MutedBrush"));
            OnPropertyChanged(string.Empty);
        }
    }

    public class DabViewModel : ObservableObject, INowPlayingSource
    {
        // "Prima sintonizzazione" progress: calibration (search for a first good ensemble, then confirming the ppm) takes
        // the first part, the 38-channel station sweep the rest.
        private const double SearchShare = 5.0;
        private const double CalibrationShare = 30.0;
        private static readonly TimeSpan PendingListenTimeout = TimeSpan.FromSeconds(30);

        private readonly ModuleManager _manager;
        private readonly DabEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly DabSettingsStore _store = new();
        private readonly DabSettings _s;
        private readonly DabStationCatalog _catalog;
        private readonly DispatcherTimer _clock;
        private readonly DispatcherTimer _audioClock;
        private readonly Dictionary<(string Channel, uint SId), StationRow> _stationRows = new();

        private PcmAudioPlayer? _player;
        private Guid _subscription;
        private volatile DabStatusSnapshot? _pending;
        private int _postScheduled;
        private DateTime _lastApplied = DateTime.MinValue;
        private bool _running;
        private bool _busy;
        private string _statusText = Res.Strings.Common_NotStarted;
        private DeviceInfo? _selectedDevice;
        private ChannelOption _selectedChannel;
        private string _ppmText;
        private int _gainIndex;
        private double _setupProgressPercent;
        private double _audioLevel;
        private string _setupStatus = "";
        // A station of another multiplex was asked for: tune there first, start listening as soon as its service shows up.
        private (string Channel, uint SId, DateTime Deadline)? _pendingListen;

        // snapshot-derived
        private string _ensembleName = Res.Strings.Dab_NoEnsemble;
        private string _ensembleId = "–";
        private bool _locked;
        private int _frames, _fibsOk, _fibsFailed;
        private double _offsetHz;
        private int _appliedPpm;
        private uint? _listeningSId;
        private bool _listeningResolved;
        private string _dynamicLabel = "";
        private string _bitRate = "";
        private int _slideVersion;
        private ImageSource? _slide;

        public DabViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Dab;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _s = _store.Load();
            _catalog = manager.DabScanner.Catalog;
            manager.DabScanner.MinListenablePercent = _s.MinListenablePercent;

            Channels = DabChannelTable.BandIII.Select(c => new ChannelOption(c.Label, c.FrequencyHz)).ToList();
            _selectedChannel = Channels.FirstOrDefault(c => c.Label == _s.ChannelLabel) ?? Channels[0];
            _ppmText = _s.SeedPpmCorrection.ToString(CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_s.GainTenthsDb);
            _running = _engine.IsRunning;

            StartCommand = new RelayCommand(() => _ = StartDabAsync(), () => !_running && !_busy && !SetupRunning);
            StopCommand = new RelayCommand(() => StopDab(), () => _running);
            ListenCommand = new RelayCommand(p => { if (p is StationRow r) ToggleListen(r); }, p => p is StationRow r && (r.IsPlaying || (!SetupRunning && !_busy)));
            StopListenCommand = new RelayCommand(StopListening, () => _listeningSId != null);
            SetupCommand = new RelayCommand(ConfirmAndStartSetup, () => !_busy && !SetupRunning);
            // dev aid: SDRCREW_DAB_AUTOSCAN=1 starts "Prima sintonizzazione" by itself a few seconds after the tab is created
            if (Environment.GetEnvironmentVariable("SDRCREW_DAB_AUTOSCAN") == "1")
            {
                var auto = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
                auto.Tick += (_, __) => { auto.Stop(); _ = StartSetupAsync(); };
                auto.Start();
            }
            SetupStopCommand = new RelayCommand(() => _manager.StopDabScan(), () => SetupRunning);
            ClearStationsCommand = new RelayCommand(ClearStations, () => !SetupRunning && _stationRows.Count > 0);
            SendLogCommand = new RelayCommand(SendSetupLog, () => HasSetupLog);
            RecordCommand = new RelayCommand(ToggleRecording, () => _listeningSId != null && _player != null);

            _engine.StatusUpdated += OnEngineStatus;
            _manager.DabScanner.PpmCalibrated += OnScanPpmCalibrated;
            _manager.DabScanner.CalibrateStarted += OnSetupStarted;
            _manager.DabScanner.CalibrateSearching += OnSetupSearching;
            _manager.DabScanner.CalibrateTuning += OnSetupTuning;
            _manager.DabScanner.CalibrateCollecting += OnSetupCollecting;
            _manager.DabScanner.CalibrateRefining += OnSetupRefining;
            _manager.DabScanner.CalibrateFinished += OnSetupFinished;
            _manager.DabScanner.CalibrateFailed += OnSetupFailed;
            _manager.DabScanner.DongleUnstable += OnDongleUnstable;
            _catalog.Changed += () => _dispatcher.BeginInvoke(RefreshStations);

            StationsView = new ListCollectionView(Stations) { Filter = FilterStation };
            SortOptions = new[] { Res.Strings.Dab_SortByStation, Res.Strings.Dab_SortByEnsemble, Res.Strings.Dab_SortByChannel };
            _selectedSortOption = SortOptions[0];
            ApplySort();

            RefreshStations();
            _ = LoadDevicesAsync();
            NowPlaying.Register(this);

            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();

            _audioClock = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (_, __) => AudioTick(), dispatcher);
            _audioClock.Start();
        }

        public List<ChannelOption> Channels { get; }
        public ObservableCollection<DeviceInfo> Devices { get; } = new();
        public ObservableCollection<StationRow> Stations { get; } = new();
        public ListCollectionView StationsView { get; private set; } = null!;

        public string[] SortOptions { get; private set; } = Array.Empty<string>();
        private string _selectedSortOption = "";
        public string SelectedSortOption
        {
            get => _selectedSortOption;
            set { if (Set(ref _selectedSortOption, value ?? "")) ApplySort(); }
        }

        private string _stationSearch = "";
        public string StationSearch
        {
            get => _stationSearch;
            set { if (Set(ref _stationSearch, value ?? "")) StationsView.Refresh(); }
        }

        private bool FilterStation(object o)
        {
            if (_stationSearch.Length == 0) return true;
            var r = (StationRow)o;
            var q = _stationSearch.Trim();
            return r.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || r.EnsembleLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || r.ChannelLabel.Contains(q, StringComparison.OrdinalIgnoreCase);
        }

        private void ApplySort()
        {
            var property = _selectedSortOption == Res.Strings.Dab_SortByEnsemble ? nameof(StationRow.EnsembleLabel)
                : _selectedSortOption == Res.Strings.Dab_SortByChannel ? nameof(StationRow.ChannelSortKey)
                : nameof(StationRow.Label);
            using (StationsView.DeferRefresh())
            {
                StationsView.SortDescriptions.Clear();
                // favourites always float to the top, regardless of the chosen sort order (false < true,
                // so Descending puts the starred ones first).
                StationsView.SortDescriptions.Add(new SortDescription(nameof(StationRow.IsFavorite), ListSortDirection.Descending));
                StationsView.SortDescriptions.Add(new SortDescription(property, ListSortDirection.Ascending));
                if (property != nameof(StationRow.Label))
                    StationsView.SortDescriptions.Add(new SortDescription(nameof(StationRow.Label), ListSortDirection.Ascending));
            }
        }

        public int MinListenablePercent
        {
            get => _s.MinListenablePercent;
            set
            {
                value = Math.Clamp(value, 0, 100);
                if (_s.MinListenablePercent == value) return;
                _s.MinListenablePercent = value;
                _manager.DabScanner.MinListenablePercent = value;
                OnPropertyChanged();
                Save();
            }
        }
        public string MinListenableLabel => SDRCrew.Web.Loc.T("Soglia di ascolto (% blocchi FIC decodificati)", "Listenable threshold (% of FIC blocks decoded)");
        public string MinListenableHint => SDRCrew.Web.Loc.T(
            "Durante la scansione i bouquet il cui segnale decodifica meno di questa percentuale vengono scartati, perché le loro stazioni compaiono in elenco ma l'audio non si sente. Predefinito 60%. Abbassandola sotto questo valore potresti trovare più bouquet, ma alcuni non saranno ascoltabili e i tempi di scansione aumentano.",
            "During the scan, multiplexes whose signal decodes less than this percentage are dropped, because their stations get listed but the audio cannot be heard. Default 60%. Below this value you may find more multiplexes, but some will not be listenable and the scan takes longer.");

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ListenCommand { get; }
        public ICommand StopListenCommand { get; }
        public ICommand RecordCommand { get; }

        // the programme being listened to, as MP3 in the recordings folder; it ends with the station it was started on
        private readonly AudioRecorder _recorder = new();
        public string RecordLabel => _recorder.IsRecording
            ? SDRCrew.Web.Loc.T($"■ Ferma registrazione ({_recorder.Elapsed:mm\\:ss})", $"■ Stop recording ({_recorder.Elapsed:mm\\:ss})")
            : SDRCrew.Web.Loc.T("⏺ Registra", "⏺ Record");
        public string RecordedFile { get; private set; } = "";

        private void ToggleRecording()
        {
            if (_recorder.IsRecording) StopRecording();
            else if (_player != null)
            {
                try
                {
                    _recorder.Start(_player, $"DAB {ListeningName}", RecordingFormat.Mp3);
                    RecordedFile = _recorder.FilePath ?? "";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { RecordedFile = ex.Message; }
                OnPropertyChanged(nameof(RecordedFile));
                OnPropertyChanged(nameof(RecordLabel));
            }
        }

        private void StopRecording()
        {
            if (!_recorder.IsRecording) return;
            _recorder.Stop();
            OnPropertyChanged(nameof(RecordLabel));
        }
        public ICommand SetupCommand { get; }
        public ICommand SetupStopCommand { get; }
        public ICommand ClearStationsCommand { get; }
        public ICommand SendLogCommand { get; }

        // The log of the last "Avvia la sintonizzazione" run, offered once the run is over (whatever its outcome).
        public bool HasSetupLog => !SetupRunning && DabSetupLog.HasLog;

        public PcmAudioPlayer? Player { get => _player; private set => Set(ref _player, value); }

        // ----- state -----
        public bool IsRunning => _running;
        public bool SetupRunning => _manager.DabScanner.IsCalibrating;
        public bool CanEditSource => !_running && !SetupRunning;
        public string StatusLabel => _running ? (_locked ? Res.Strings.Dab_StatusLocked : Res.Strings.Dab_StatusAcquiring)
            : SetupRunning ? Res.Strings.Dab_StatusCalibrating
            : _statusText;
        public string FrequencyLabel => $"{_selectedChannel.Label} · {(_selectedChannel.FrequencyHz / 1e6).ToString("0.000", CultureInfo.InvariantCulture)} MHz";
        public bool ShowActive => _running || SetupRunning;

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _s.DeviceIndex = value.Index; Save(); } }
        }

        public ChannelOption SelectedChannel
        {
            get => _selectedChannel;
            set
            {
                if (value == null || !Set(ref _selectedChannel, value)) return;
                _s.ChannelLabel = value.Label;
                Save();
                OnPropertyChanged(nameof(FrequencyLabel));
            }
        }

        public string PpmText
        {
            get => _ppmText;
            set { if (Set(ref _ppmText, value ?? "") && int.TryParse(_ppmText.Trim(), out var p)) { _s.SeedPpmCorrection = p; Save(); } }
        }

        public bool TunerAgc
        {
            get => _s.GainAuto;
            set
            {
                if (_s.GainAuto == value) return;
                _s.GainAuto = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GainEnabled));
                Save();
            }
        }

        public bool GainEnabled => !_s.GainAuto;
        public int GainMax => SpectrumEngine.TunerGainStepsTenthsDb.Length - 1;

        public int GainIndex
        {
            get => _gainIndex;
            set
            {
                if (!Set(ref _gainIndex, Math.Clamp(value, 0, GainMax))) return;
                _s.GainTenthsDb = SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex];
                OnPropertyChanged(nameof(GainLabel));
                Save();
            }
        }

        public string GainLabel => (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";

        public bool RtlAgc
        {
            get => _s.RtlAgc;
            set { if (_s.RtlAgc != value) { _s.RtlAgc = value; OnPropertyChanged(); Save(); } }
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
            set { if (_s.Muted != value) { _s.Muted = value; OnPropertyChanged(); if (_player != null) _player.Muted = value; Save(); } }
        }

        // ----- ensemble / sync info -----
        public string EnsembleName { get => _ensembleName; private set => Set(ref _ensembleName, value); }
        public string EnsembleId { get => _ensembleId; private set => Set(ref _ensembleId, value); }
        public bool Locked { get => _locked; private set { if (Set(ref _locked, value)) OnPropertyChanged(nameof(StatusLabel)); } }
        public string SyncBadge => !_running ? Res.Strings.Dab_SyncWaiting : _locked ? Res.Strings.Dab_SyncLocked : Res.Strings.Dab_SyncAcquiring;
        public int Frames { get => _frames; private set => Set(ref _frames, value); }
        public int FibsOk { get => _fibsOk; private set => Set(ref _fibsOk, value); }
        public int FibsFailed { get => _fibsFailed; private set => Set(ref _fibsFailed, value); }
        public string OffsetText => $"{Math.Round(_offsetHz):0} Hz";
        public string PpmAppliedText => $"{_appliedPpm} ppm";

        // Received-signal quality proxy: DAB has no calibrated RSSI, so this mirrors the FIC decode
        // success rate (same metric Describe() uses for the Hi-Fi tab's signal bars), 0 when not locked.
        public double SignalLevel => !_locked || (_fibsOk + _fibsFailed) == 0 ? 0 : Math.Clamp(_fibsOk / (double)(_fibsOk + _fibsFailed), 0, 1);

        // ----- listening -----
        public bool IsListening => _listeningSId != null;
        public string ListeningName => _listeningSId is uint sid && _stationRows.TryGetValue((_selectedChannel.Label, sid), out var r) ? r.Label : "–";
        public string ListeningStatus => !IsListening ? "" : _listeningResolved
            ? Res.Strings.Dab_Listening + (_bitRate.Length > 0 ? " · " + _bitRate : "")
            : Res.Strings.Dab_SubchannelLocking;
        public string DynamicLabel => _dynamicLabel;
        public string ContinuityText { get; private set; } = "";

        public string ItemText { get; private set; } = "";
        public string GenreText { get; private set; } = "";
        public string NetworkTimeText { get; private set; } = "";

        public string TransmitterText { get; private set; } = "";

        public string MultiplexText { get; private set; } = "";
        public bool HasMultiplex => MultiplexText.Length > 0;

        private void UpdateMultiplex(DabStatusSnapshot s)
        {
            var text = "";
            if (s.Multiplex is { Count: > 0 } rows)
            {
                // 864 capacity units make the frame
                var used = rows.GroupBy(r => r.SubChannelId).Sum(g => g.First().LengthCu);
                text = SDRCrew.Web.Loc.T($"Spazio usato {used} su 864 unità ({100 * used / 864} %)", $"Space used {used} of 864 units ({100 * used / 864} %)") + "\n"
                    + SDRCrew.Web.Loc.T("SC stazione          kbit prot.  CU", "SC station           kbit prot.  CU") + "\n"
                    + string.Join("\n", rows.Select(r => $"{r.SubChannelId,2} {(r.Label.Length > 16 ? r.Label[..16] : r.Label),-16} {r.BitRateKbps,4} {r.Protection.Replace("EEP ", ""),-5} {r.StartCu,3}+{r.LengthCu}"));
            }
            if (text == MultiplexText) return;
            MultiplexText = text;
            OnPropertyChanged(nameof(MultiplexText));
            OnPropertyChanged(nameof(HasMultiplex));
        }

        public string AlsoOnText { get; private set; } = "";
        public string SnrText { get; private set; } = "";
        public float[]? Constellation { get; private set; }
        public float[]? Impulse { get; private set; }

        public ImageSource? Logo { get; private set; }
        private byte[]? _logoBytes;

        // FIB blocks decoded out of those received, one point a second: the history behind the signal quality graph
        public float[]? FibHistory { get; private set; }
        public string FibPercentText { get; private set; } = "";
        private int _fibOkSeen, _fibFailedSeen;
        private DateTime _fibSampledUtc;

        private void UpdateFibHistory(DabStatusSnapshot s)
        {
            if (s.FibsOk < _fibOkSeen || s.FibsFailed < _fibFailedSeen) // counters restarted: another channel
            {
                _fibOkSeen = s.FibsOk; _fibFailedSeen = s.FibsFailed;
                FibHistory = null; FibPercentText = "";
                OnPropertyChanged(nameof(FibHistory)); OnPropertyChanged(nameof(FibPercentText));
                return;
            }
            var now = DateTime.UtcNow;
            int ok = s.FibsOk - _fibOkSeen, failed = s.FibsFailed - _fibFailedSeen;
            if ((now - _fibSampledUtc).TotalSeconds < 1 || ok + failed == 0) return;
            _fibSampledUtc = now; _fibOkSeen = s.FibsOk; _fibFailedSeen = s.FibsFailed;
            var share = ok / (float)(ok + failed);
            var old = FibHistory ?? Array.Empty<float>();
            FibHistory = old.Skip(Math.Max(0, old.Length - 119)).Append(share).ToArray();
            FibPercentText = (100 * share).ToString("0", CultureInfo.InvariantCulture) + " %";
            OnPropertyChanged(nameof(FibHistory)); OnPropertyChanged(nameof(FibPercentText));
        }

        private DabStatusSnapshot? _lastSnapshot;

        private void UpdateSignalPictures(DabStatusSnapshot s)
        {
            _lastSnapshot = s;
            if (!ReferenceEquals(_logoBytes, s.Logo)) { _logoBytes = s.Logo; Logo = LoadSlide(s.Logo); OnPropertyChanged(nameof(Logo)); }
            var also = "";
            if (s.AlsoDabKhz is { Count: > 0 } dab)
                also = SDRCrew.Web.Loc.T("Multiplex annunciati anche su ", "Multiplexes announced on ")
                    + string.Join(", ", dab.Select(k => (k / 1000.0).ToString("0.000", CultureInfo.InvariantCulture))) + " MHz";
            if (s.AlsoFmKhz is { Count: > 0 } fm)
                also += (also.Length > 0 ? "\n" : "") + SDRCrew.Web.Loc.T("Questa radio anche in FM su ", "This station also on FM at ")
                    + string.Join(", ", fm.Select(k => (k / 1000.0).ToString("0.0", CultureInfo.InvariantCulture))) + " MHz";
            if (also != AlsoOnText) { AlsoOnText = also; OnPropertyChanged(nameof(AlsoOnText)); }

            var snr = s.SnrDb is { } db ? SDRCrew.Web.Loc.T("Segnale/rumore stimato: ", "Estimated signal to noise: ") + db.ToString("0", CultureInfo.InvariantCulture) + " dB" : "";
            if (snr != SnrText) { SnrText = snr; OnPropertyChanged(nameof(SnrText)); }
            if (!ReferenceEquals(Constellation, s.Constellation)) { Constellation = s.Constellation; OnPropertyChanged(nameof(Constellation)); }
            if (!ReferenceEquals(Impulse, s.Impulse)) { Impulse = s.Impulse; OnPropertyChanged(nameof(Impulse)); }
        }

        private void UpdateProgrammeInfo(DabStatusSnapshot s)
        {
            UpdateMultiplex(s);
            UpdateSignalPictures(s);
            UpdateFibHistory(s);
            var heard = s.Transmitters is { Count: > 0 } list
                ? SDRCrew.Web.Loc.T("Trasmettitori (TII principale/secondario): ", "Transmitters (TII main/sub): ")
                    + string.Join(" · ", list.Select(t => $"{t.MainId:00}/{t.SubId:00} {t.StrengthDb.ToString("0", CultureInfo.InvariantCulture)} dB"))
                : "";
            if (heard != TransmitterText) { TransmitterText = heard; OnPropertyChanged(nameof(TransmitterText)); }
            var item = s.ItemTitle == null && s.ItemArtist == null ? ""
                : s.ItemArtist == null ? $"♪ {s.ItemTitle}" : s.ItemTitle == null ? $"♪ {s.ItemArtist}" : $"♪ {s.ItemTitle} — {s.ItemArtist}";
            var genre = GenreName(s.ProgrammeType);
            var time = s.NetworkTime is { } t ? t.ToString("HH:mm", CultureInfo.InvariantCulture) : "";
            if (item != ItemText) { ItemText = item; OnPropertyChanged(nameof(ItemText)); }
            if (genre != GenreText) { GenreText = genre; OnPropertyChanged(nameof(GenreText)); }
            var clock = time.Length == 0 ? "" : SDRCrew.Web.Loc.T($"Ora della rete {time}", $"Network time {time}");
            if (clock != NetworkTimeText) { NetworkTimeText = clock; OnPropertyChanged(nameof(NetworkTimeText)); }
        }

        // programme types of ETSI TS 101 756 international table 1
        private static string GenreName(int? type)
        {
            static string T(string it, string en) => SDRCrew.Web.Loc.T(it, en);
            return type switch
            {
                1 => T("Notizie", "News"), 2 => T("Attualità", "Current affairs"), 3 => T("Informazione", "Information"), 4 => T("Sport", "Sport"),
                5 => T("Educazione", "Education"), 6 => T("Teatro", "Drama"), 7 => T("Cultura", "Arts"), 8 => T("Scienza", "Science"),
                9 => T("Parlato", "Talk"), 10 => T("Musica pop", "Pop music"), 11 => T("Musica rock", "Rock music"), 12 => T("Musica leggera", "Easy listening"),
                13 => T("Classica leggera", "Light classical"), 14 => T("Musica classica", "Classical music"), 15 => T("Musica varia", "Music"),
                16 => T("Meteo", "Weather"), 17 => T("Economia", "Finance"), 18 => T("Per bambini", "Children's"), 19 => T("Società", "Factual"),
                20 => T("Religione", "Religion"), 21 => T("Telefonate", "Phone in"), 22 => T("Viaggi", "Travel"), 23 => T("Tempo libero", "Leisure"),
                24 => T("Jazz e blues", "Jazz and blues"), 25 => T("Country", "Country music"), 26 => T("Musica nazionale", "National music"),
                27 => T("Successi del passato", "Oldies"), 28 => T("Folk", "Folk music"), 29 => T("Documentari", "Documentary"),
                _ => "",
            };
        }

        /// <summary>One line saying how much of the audio had to be covered and why, so that "it stutters" becomes a number.</summary>
        private void UpdateContinuity(DabStatusSnapshot s)
        {
            var text = "";
            if (s.ListeningSId != null && s.AudioSeconds >= 1)
            {
                var time = TimeSpan.FromSeconds(s.AudioSeconds).ToString(s.AudioSeconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);
                var covered = s.ConcealedSeconds.ToString("0.0", CultureInfo.CurrentCulture);
                var percent = (100.0 * s.ConcealedSeconds / s.AudioSeconds).ToString("0.0", CultureInfo.CurrentCulture);
                text = SDRCrew.Web.Loc.T($"Continuità: {time} di ascolto · coperti {covered} s ({percent} %) · riagganci {s.Resyncs}",
                    $"Continuity: {time} listened · {covered} s covered ({percent} %) · resyncs {s.Resyncs}");
                if (s.CatchUps > 0) text += SDRCrew.Web.Loc.T($" · PC in ritardo {s.CatchUps} volte", $" · PC behind {s.CatchUps} times");
            }
            if (text == ContinuityText) return;
            ContinuityText = text;
            OnPropertyChanged(nameof(ContinuityText));
        }
        public ImageSource? Slide { get => _slide; private set { Set(ref _slide, value); OnPropertyChanged(nameof(HasSlide)); } }
        public bool HasSlide => _slide != null;
        public string AudioInfo => _player == null ? "—" : $"buffer {_player.BufferedMilliseconds:0} ms";
        public double AudioLevel { get => _audioLevel; private set => Set(ref _audioLevel, value); }

        // ----- station list (saved) -----
        public int StationCount => _stationRows.Count;
        public int EnsembleCount => _stationRows.Keys.Select(k => k.Channel).Distinct().Count();
        public bool HasStations => _stationRows.Count > 0;
        public string StationSummary => string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_StationsSummary, StationCount, EnsembleCount);

        // ----- "Prima sintonizzazione": calibration + channel scan + station search in one go -----
        public string SetupStatus { get => _setupStatus; private set => Set(ref _setupStatus, value); }

        // Stopwatch for the setup: starts when the setup starts, freezes when it ends (finished, cancelled, failed or the
        // dongle misbehaved) and keeps showing the last duration until the next run.
        private DateTime? _setupStartedAt;
        private TimeSpan? _setupDuration;
        private string _setupTimerText = "";
        public string SetupTimerText { get => _setupTimerText; private set { if (Set(ref _setupTimerText, value)) OnPropertyChanged(nameof(HasSetupTimer)); } }
        public bool HasSetupTimer => _setupTimerText.Length > 0;

        private static string FormatDuration(TimeSpan t) =>
            t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"mm\:ss", CultureInfo.InvariantCulture);

        private void UpdateSetupTimer()
        {
            if (SetupRunning)
            {
                _setupStartedAt ??= DateTime.UtcNow;
                _setupDuration = null;
                SetupTimerText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_SetupTimerRunning, FormatDuration(DateTime.UtcNow - _setupStartedAt.Value));
            }
            else if (_setupStartedAt != null)
            {
                _setupDuration = DateTime.UtcNow - _setupStartedAt.Value;
                _setupStartedAt = null;
                SetupTimerText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_SetupTimerDone, FormatDuration(_setupDuration.Value));
            }
        }
        public double SetupProgressPercent { get => _setupProgressPercent; private set => Set(ref _setupProgressPercent, value); }

        // ----- engine status (background thread, ~10 Hz): coalesce to ~5 Hz on the UI thread -----
        private void OnEngineStatus(DabStatusSnapshot snapshot)
        {
            _pending = snapshot;
            if (Interlocked.Exchange(ref _postScheduled, 1) == 1) return;
            _dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _postScheduled, 0);
                var s = _pending;
                if (s == null || (DateTime.UtcNow - _lastApplied).TotalMilliseconds < 200) return;
                _lastApplied = DateTime.UtcNow;
                ApplySnapshot(s);
            });
        }

        private void ApplySnapshot(DabStatusSnapshot s)
        {
            UpdateContinuity(s);
            UpdateProgrammeInfo(s);
            EnsembleName = string.IsNullOrEmpty(s.EnsembleLabel) ? Res.Strings.Dab_NoEnsemble : s.EnsembleLabel!;
            EnsembleId = s.EnsembleId != 0 ? "0x" + s.EnsembleId.ToString("X") : "–";
            Locked = s.SyncLocked;
            Frames = s.FramesDecoded;
            FibsOk = s.FibsOk;
            FibsFailed = s.FibsFailed;
            _offsetHz = s.FrequencyOffsetHz;
            _appliedPpm = s.AppliedPpmCorrection;
            OnPropertyChanged(nameof(OffsetText));
            OnPropertyChanged(nameof(PpmAppliedText));
            OnPropertyChanged(nameof(SyncBadge));
            OnPropertyChanged(nameof(SignalLevel));

            // What this live session hears goes into the saved station list (rows update through the catalog's
            // Changed event; an unchanged snapshot costs nothing and writes nothing).
            _catalog.MergeLive(s.ChannelLabel, s.CenterFrequencyHz, s.EnsembleLabel, s.EnsembleId, s.Services);

            _listeningSId = s.ListeningSId;
            _listeningResolved = s.ListeningResolved;
            _dynamicLabel = s.DynamicLabel ?? "";
            _bitRate = s.BitRateKbps is int kbps && kbps > 0 ? $"{kbps} kbit/s" : "";
            UpdatePlayingFlags();
            OnPropertyChanged(nameof(IsListening));
            OnPropertyChanged(nameof(ListeningName));
            OnPropertyChanged(nameof(ListeningStatus));
            OnPropertyChanged(nameof(DynamicLabel));

            if (s.SlideVersion != _slideVersion)
            {
                _slideVersion = s.SlideVersion;
                Slide = LoadSlide(_engine.SlideBytes);
            }

            TryStartPendingListen(s);
            CommandManager.InvalidateRequerySuggested();
        }

        private static ImageSource? LoadSlide(byte[]? bytes)
        {
            if (bytes == null || bytes.Length < 4) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = new MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        // ----- saved station list -----
        // Brings the table in line with the catalog: rows are updated in place (so the user's selection and scroll
        // survive), new ones inserted in label order, vanished ones removed.
        private void RefreshStations()
        {
            var seen = new HashSet<(string, uint)>();
            foreach (var e in _catalog.GetAll())
            {
                foreach (var svc in e.Services)
                {
                    var key = (e.ChannelLabel, svc.SId);
                    seen.Add(key);
                    if (_stationRows.TryGetValue(key, out var row)) row.Update(e, svc);
                    else
                    {
                        row = new StationRow(e, svc, _s.FavoriteStations.Contains(FavoriteKey(e.ChannelLabel, svc.SId)), this);
                        _stationRows[key] = row;
                        var index = 0;
                        while (index < Stations.Count && string.Compare(Stations[index].Label, row.Label, StringComparison.CurrentCultureIgnoreCase) <= 0) index++;
                        Stations.Insert(index, row);
                    }
                }
            }
            foreach (var gone in _stationRows.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                Stations.Remove(_stationRows[gone]);
                _stationRows.Remove(gone);
            }
            UpdatePlayingFlags();
            OnPropertyChanged(nameof(StationCount));
            OnPropertyChanged(nameof(EnsembleCount));
            OnPropertyChanged(nameof(HasStations));
            OnPropertyChanged(nameof(StationSummary));
            OnPropertyChanged(nameof(ListeningName));
            CommandManager.InvalidateRequerySuggested();
        }

        private void UpdatePlayingFlags()
        {
            foreach (var row in _stationRows.Values)
                row.IsPlaying = _running && _listeningSId == row.SId && row.ChannelLabel == _selectedChannel.Label;
        }

        private void ClearStations()
        {
            if (AppMessageBox.Show(Application.Current?.MainWindow, Res.Strings.Dab_ClearStationsConfirm, Res.Strings.Dab_Title,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _catalog.Clear();
        }

        // ----- DAB session -----
        private async Task StartDabAsync()
        {
            if (_running || _busy) return;
            _busy = true;
            RaiseState();
            try
            {
                ResetSessionInfo();
                int.TryParse(_ppmText.Trim(), out var ppm);
                await LoadDevicesAsync();   // fresh receiver list (only refilled on status changes: a swapped dongle left the old index)
                var device = _selectedDevice?.Index ?? _s.DeviceIndex;
                await _manager.StartDabAsync(device, _selectedChannel.FrequencyHz, _selectedChannel.Label, ppm, _s.GainAuto, _s.GainTenthsDb, _s.RtlAgc,
                    tuneOffsetHz: _catalog.TuneOffsetFor(_selectedChannel.Label));
                _running = true;
            }
            catch (DongleUnstableException)
            {
                _pendingListen = null;
                _statusText = Res.Strings.Dab_DongleUnstableShort;
                AppMessageBox.Show(Application.Current?.MainWindow, Res.Strings.Dab_DongleUnstable, Res.Strings.Dab_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                try { _manager.StopDab(); } catch { }
            }
            catch (Exception ex)
            {
                _pendingListen = null;
                _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message);
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_StartupErrorDialog, ex.Message), Res.Strings.Dab_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                try { _manager.StopDab(); } catch { }
            }
            finally { _busy = false; }
            UpdatePlayingFlags();
            RaiseState();
            _ = LoadDevicesAsync();
        }

        private void StopDab()
        {
            _pendingListen = null;
            StopListening();
            try { _manager.StopDab(); } catch { }
            _running = false;
            _statusText = Res.Strings.Common_Stopped;
            Locked = false;
            UpdatePlayingFlags();
            OnPropertyChanged(nameof(SignalLevel));
            RaiseState();
            _ = LoadDevicesAsync();
        }

        // The saved station list stays: only what describes the live session is reset.
        private void ResetSessionInfo()
        {
            EnsembleName = Res.Strings.Dab_NoEnsemble;
            EnsembleId = "–";
            Locked = false;
            Frames = FibsOk = FibsFailed = 0;
            _offsetHz = 0;
            _appliedPpm = 0;
            _slideVersion = 0;
            Slide = null;
            OnPropertyChanged(nameof(OffsetText));
            OnPropertyChanged(nameof(PpmAppliedText));
            OnPropertyChanged(nameof(SignalLevel));
        }

        // listenAfter: a station to start as soon as the new multiplex delivers it. Set only after the old session is
        // stopped, because StopDab() (like any stop) drops a pending listen request.
        private async Task TuneToAsync(string channelLabel, (string Channel, uint SId)? listenAfter = null)
        {
            if (_busy) return;
            var channel = Channels.FirstOrDefault(c => c.Label == channelLabel);
            if (channel == null) return;
            if (_running) { StopDab(); await Task.Delay(800); }
            SelectedChannel = channel;
            if (listenAfter is { } l) _pendingListen = (l.Channel, l.SId, DateTime.UtcNow + PendingListenTimeout);
            await StartDabAsync();
        }

        // ----- listening (DAB+ audio via the native AAC decoder, 48 kHz stereo) -----
        private void ToggleListen(StationRow row)
        {
            if (row.IsPlaying) { StopListening(); return; }
            if (!row.CanListen) return;

            // Same multiplex already tuned: listen right away.
            if (_running && _selectedChannel.Label == row.ChannelLabel) { ListenTo(row.SId); return; }

            // Another multiplex: tune there first, the station is started when its service shows up in the live FIC.
            _ = TuneToAsync(row.ChannelLabel, (row.ChannelLabel, row.SId));
        }

        private void TryStartPendingListen(DabStatusSnapshot s)
        {
            if (_pendingListen is not { } p) return;
            if (DateTime.UtcNow > p.Deadline) { _pendingListen = null; return; }
            if (!_running || _selectedChannel.Label != p.Channel) return;
            if (!s.Services.Any(x => x.SId == p.SId)) return; // multiplex tuned, station not heard yet
            _pendingListen = null;
            ListenTo(p.SId);
        }

        private void ListenTo(uint sid)
        {
            if (!_running) return;
            try
            {
                _manager.Dab.SelectListenService(sid);   // restarts the decoder: previous subscribers are closed
                _engine.AudioListener.Unsubscribe(_subscription);
                StopRecording();
                RecordedFile = "";
                OnPropertyChanged(nameof(RecordedFile));
                if (_player == null)
                    Player = new PcmAudioPlayer(DabAudioListener.SampleRateHz, DabAudioListener.Channels, prebufferMs: 5000)
                    {
                        Volume = _s.VolumePercent / 100f, Muted = _s.Muted,
                    };
                var (id, reader) = _engine.AudioListener.Subscribe();
                _subscription = id;
                _ = Task.Run(() => PumpAsync(reader));

                _listeningSId = sid;
                PlayingSince = DateTime.UtcNow;
                _listeningResolved = false;
                _dynamicLabel = "";
                Slide = null;
                _slideVersion = 0;
                UpdatePlayingFlags();
                OnPropertyChanged(nameof(IsListening));
                OnPropertyChanged(nameof(ListeningName));
                OnPropertyChanged(nameof(ListeningStatus));
                OnPropertyChanged(nameof(DynamicLabel));
            }
            catch (Exception ex)
            {
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_ListenErrorDialog, ex.Message), Res.Strings.Dab_Title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            CommandManager.InvalidateRequerySuggested();
        }

        private void StopListening()
        {
            _pendingListen = null;
            StopRecording();
            try { _engine.StopListening(); } catch { }
            _engine.AudioListener.Unsubscribe(_subscription);
            var p = _player;
            Player = null;
            p?.Dispose();
            _listeningSId = null;
            _listeningResolved = false;
            _dynamicLabel = "";
            Slide = null;
            _slideVersion = 0;
            UpdatePlayingFlags();
            OnPropertyChanged(nameof(IsListening));
            OnPropertyChanged(nameof(ListeningName));
            OnPropertyChanged(nameof(ListeningStatus));
            OnPropertyChanged(nameof(DynamicLabel));
            CommandManager.InvalidateRequerySuggested();
        }

        private async Task PumpAsync(ChannelReader<byte[]> reader)
        {
            try
            {
                await foreach (var chunk in reader.ReadAllAsync()) _player?.Write(chunk, chunk.Length);
            }
            catch { /* stream closed */ }
        }

        // ----- Hi-Fi tab -----
        public DateTime PlayingSince { get; private set; }
        bool INowPlayingSource.IsPlaying => IsListening && _player != null;
        public void StopPlayback() => StopListening();
        public bool? SquelchGate => null;
        public NowPlayingInfo Describe()
        {
            // DAB has no calibrated RSSI: the FIC error rate is the real link-quality proxy
            var total = _fibsOk + _fibsFailed;
            var errorRate = total > 0 ? _fibsFailed / (double)total : 1;
            var bars = !_locked ? 0 : Math.Max(1, Math.Min(5, (int)Math.Round((1 - errorRate) * 5)));
            var ticker = _listeningResolved
                ? (_dynamicLabel.Length > 0 ? _dynamicLabel : Res.Strings.Dab_NoDlsText)
                : Res.Strings.Dab_SubchannelLockingShort;
            var block = _selectedChannel.Label + "  " + (_selectedChannel.FrequencyHz / 1e6).ToString("0.000", CultureInfo.InvariantCulture) + " MHz";
            return new NowPlayingInfo(ListeningName, ticker, string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_EnsembleLabel, _ensembleName == Res.Strings.Dab_NoEnsemble ? "–" : _ensembleName),
                _bitRate.Length > 0 ? _bitRate.Replace("kbit/s", "kbps") : "– kbps", "Block " + block, "DAB+", bars, _locked, _slide);
        }

        // ----- Prima sintonizzazione -----
        private void ConfirmAndStartSetup()
        {
            if (AppMessageBox.Show(Application.Current?.MainWindow, Res.Strings.Dab_SetupConfirmMessage, Res.Strings.Dab_SetupConfirmTitle,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _ = StartSetupAsync();
        }

        private async Task StartSetupAsync()
        {
            if (_busy) return;
            _busy = true;
            RaiseState();
            try
            {
                if (_running) { StopDab(); await Task.Delay(1500); }
                SetupProgressPercent = 0;
                _setupStartedAt = DateTime.UtcNow;
                _setupDuration = null;
                _manager.StartDabCalibrate(_selectedDevice?.Index ?? _s.DeviceIndex);
                UpdateSetupTimer();
            }
            catch (Exception ex)
            {
                _setupStartedAt = null; // never started
                SetupStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message);
            }
            finally { _busy = false; }
            RaiseState();
        }

        private void OnSetupStarted(int totalChannels) =>
            _dispatcher.BeginInvoke(() =>
            {
                SetupProgressPercent = 0;
                SetupStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_CalibrateStarted, totalChannels);
                RaiseState();
            });

        // Phase A: looking for a first good ensemble to calibrate the dongle on.
        private void OnSetupSearching(string label, long freq, int index, int total) =>
            _dispatcher.BeginInvoke(() =>
            {
                SetupProgressPercent = Math.Min(SearchShare, index * SearchShare / Math.Max(1, total));
                SetupStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_SetupSearching,
                    label, (freq / 1e6).ToString("0.000", CultureInfo.InvariantCulture));
            });

        // Phase B: walking every channel with the calibrated ppm.
        private void OnSetupTuning(string label, long freq, int index, int total) =>
            _dispatcher.BeginInvoke(() =>
            {
                SetupProgressPercent = CalibrationShare + (index - 1) * (100 - CalibrationShare) / Math.Max(1, total);
                SetupStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_CalibrateTrying,
                    label, (freq / 1e6).ToString("0.000", CultureInfo.InvariantCulture), index, total);
            });

        private void OnSetupCollecting(string channelLabel, string? ensembleLabel) =>
            _dispatcher.BeginInvoke(() =>
                SetupStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_SetupCollecting, ensembleLabel ?? channelLabel, channelLabel));

        private void OnSetupRefining(int candidatePpm, int index, int total) =>
            _dispatcher.BeginInvoke(() =>
            {
                SetupProgressPercent = SearchShare + index * (CalibrationShare - SearchShare) / Math.Max(1, total);
                SetupStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_CalibrateRefining, candidatePpm, index, total);
            });

        private void OnSetupFinished(bool found, string? channelLabel, string? ensembleLabel, int? ppm) =>
            _dispatcher.BeginInvoke(() =>
            {
                UpdateSetupTimer();
                SetupProgressPercent = 100;
                if (found)
                {
                    // The strongest multiplex becomes the manual-tuning default too.
                    var best = Channels.FirstOrDefault(c => c.Label == channelLabel);
                    if (best != null) SelectedChannel = best;
                    RefreshStations();
                    SetupStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dab_SetupDone, EnsembleCount, StationCount, channelLabel, ensembleLabel, ppm);
                }
                else SetupStatus = Res.Strings.Dab_CalibrateFailedNoLock;
                RaiseState();
            });

        // The dongle's tuner did not initialise, or it stopped answering mid-sweep: nothing was saved or changed.
        private void OnDongleUnstable() =>
            _dispatcher.BeginInvoke(() =>
            {
                SetupStatus = Res.Strings.Dab_DongleUnstable;
                RaiseState();
            });

        private void OnSetupFailed(string message) =>
            _dispatcher.BeginInvoke(() =>
            {
                SetupStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, message);
                RaiseState();
            });

        // The setup just measured the real ppm off a locked, known-frequency ensemble
        // and already persisted it - mirror it into this tab's own in-memory settings/textbox too, since it loaded its
        // own DabSettingsStore instance at startup and won't otherwise see the scanner's write until a restart.
        private void OnScanPpmCalibrated(int newPpm) =>
            _dispatcher.BeginInvoke(() =>
            {
                _s.SeedPpmCorrection = newPpm;
                _ppmText = newPpm.ToString(CultureInfo.InvariantCulture);
                OnPropertyChanged(nameof(PpmText));
            });

        // ----- plumbing -----
        private void RaiseState()
        {
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(SetupRunning));
            OnPropertyChanged(nameof(CanEditSource));
            OnPropertyChanged(nameof(StatusLabel));
            OnPropertyChanged(nameof(ShowActive));
            OnPropertyChanged(nameof(SyncBadge));
            OnPropertyChanged(nameof(HasSetupLog));
            CommandManager.InvalidateRequerySuggested();
        }

        // ----- diagnostic log of the setup -----
        private void SendSetupLog() => _ = SDRCrew.Desktop.Infrastructure.ProblemReport.SendAsync("DAB", SetupStatus, Devices.ToList(), new[]
        {
            $"Durata:        {(HasSetupTimer ? SetupTimerText : "-")}",
            $"Canale scelto: {_selectedChannel.Label}   ppm in uso: {_s.SeedPpmCorrection}   stazioni in elenco: {StationCount} ({EnsembleCount} multiplex)",
        });

        private void Tick()
        {
            if (_running && !_engine.IsRunning && !_busy)
            {
                StopListening();
                _running = false;
                _statusText = Res.Strings.Common_StreamLost;
                UpdatePlayingFlags();
            }
            RaiseState();
            UpdateSetupTimer();
            OnPropertyChanged(nameof(AudioInfo));
            WriteListeningDiary();
            if (_recorder.IsRecording) OnPropertyChanged(nameof(RecordLabel));
        }

        // One line every five seconds of listening, in logs/dab_ascolto.log: where a choppy sound comes from (reception, a slow PC or the
        // sound output) can then be read afterwards.
        private DateTime _diaryUtc;
        private void WriteListeningDiary()
        {
            if (_listeningSId is not uint sid || _player == null || _lastSnapshot is not { } s || (DateTime.UtcNow - _diaryUtc).TotalSeconds < 5) return;
            _diaryUtc = DateTime.UtcNow;
            try
            {
                var folder = System.IO.Path.Combine(SDRCrew.Web.Services.PlatformPaths.UserDataDir, "logs");
                System.IO.Directory.CreateDirectory(folder);
                var path = System.IO.Path.Combine(folder, "dab_ascolto.log");
                if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 1_000_000) System.IO.File.Delete(path);
                System.IO.File.AppendAllText(path, string.Create(CultureInfo.InvariantCulture,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {FrequencyLabel} sid {sid:X} riserva {_player.BufferedMilliseconds:F0} ms, svuotata {_player.Underruns}, troppo piena {_player.Overflows}, audio {s.AudioSeconds:F0} s, coperti {s.ConcealedSeconds:F1} s, riagganci {s.Resyncs}, PC lento {s.CatchUps}, FIB {s.FibsOk}/{s.FibsFailed}, SNR {s.SnrDb:F0} dB") + Environment.NewLine);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        }

        private void AudioTick()
        {
            var p = _player;
            AudioLevel = p == null || _listeningSId == null ? Math.Max(0, _audioLevel - 0.1) : Math.Clamp(p.Peak * 1.4, 0, 1);
        }

        private void Save() => _store.Save(_s);

        private static string FavoriteKey(string channelLabel, uint sId) => $"{channelLabel}|{sId:X}";

        internal void PersistFavorite(string channelLabel, uint sId, bool isFavorite)
        {
            var key = FavoriteKey(channelLabel, sId);
            if (isFavorite) { if (!_s.FavoriteStations.Contains(key)) _s.FavoriteStations.Add(key); }
            else _s.FavoriteStations.Remove(key);
            Save();
            // Deferred, not called synchronously here: resorting the view from inside the very
            // property-changed handler the click just raised risks re-entering the DataGrid's own
            // click/toggle processing while it's still unwinding (the cell/row the user just clicked
            // could get recycled to a different item mid-click). Posting the reorder to run once this
            // click's call stack has fully returned avoids that regardless of how the DataGrid
            // internally reacts to the click.
            _dispatcher.BeginInvoke(() => StationsView.Refresh(), DispatcherPriority.Background);
        }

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
