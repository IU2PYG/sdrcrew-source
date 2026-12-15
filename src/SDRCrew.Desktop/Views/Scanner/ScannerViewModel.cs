using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Scanner;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Scanner
{
    // One of the 1000 memory channels.
    public class MemorySlot : ObservableObject
    {
        private string _name = "", _ctcss = "", _dcs = "", _notes = "", _group = "";
        private double _frequencyMHz;
        private DemodMode _mode = DemodMode.Nfm;
        private int _squelchDb;
        private bool _dcsInverted, _lockout, _priority;

        public MemorySlot(int number) { Number = number; }
        public int Number { get; }

        public string Name { get => _name; set => Set(ref _name, value ?? ""); }
        public double FrequencyMHz { get => _frequencyMHz; set { if (Set(ref _frequencyMHz, Math.Max(0, value))) OnPropertyChanged(nameof(IsUsed)); } }
        public DemodMode Mode { get => _mode; set => Set(ref _mode, value); }
        public int SquelchDb { get => _squelchDb; set => Set(ref _squelchDb, Math.Clamp(value, 0, 60)); }
        public string Ctcss { get => _ctcss; set => Set(ref _ctcss, value ?? ""); }
        public string Dcs { get => _dcs; set => Set(ref _dcs, (value ?? "").Trim()); }
        public bool DcsInverted { get => _dcsInverted; set => Set(ref _dcsInverted, value); }
        public string Notes { get => _notes; set => Set(ref _notes, value ?? ""); }
        public bool Lockout { get => _lockout; set => Set(ref _lockout, value); }
        public bool Priority { get => _priority; set => Set(ref _priority, value); }
        public string Group { get => _group; set => Set(ref _group, (value ?? "").Trim()); }

        public bool IsUsed => _frequencyMHz > 0;
        public long FrequencyHz => (long)Math.Round(_frequencyMHz * 1e6);

        public void Clear()
        {
            Name = ""; FrequencyMHz = 0; Mode = DemodMode.Nfm; SquelchDb = 0; Ctcss = ""; Dcs = ""; DcsInverted = false;
            Notes = ""; Lockout = false; Priority = false; Group = "";
        }

        public MemoryDto ToDto() => new()
        {
            Number = Number, Name = Name, FrequencyMHz = FrequencyMHz, Mode = Mode, SquelchDb = SquelchDb, Ctcss = Ctcss, Dcs = Dcs,
            DcsInverted = DcsInverted, Notes = Notes, Lockout = Lockout, Priority = Priority, Group = Group,
        };

        public void Apply(MemoryDto d)
        {
            Name = d.Name; FrequencyMHz = d.FrequencyMHz; Mode = d.Mode; SquelchDb = d.SquelchDb; Ctcss = d.Ctcss; Dcs = d.Dcs;
            DcsInverted = d.DcsInverted; Notes = d.Notes; Lockout = d.Lockout; Priority = d.Priority; Group = d.Group;
        }
    }

    // A transmission of the history, formatted for the table.
    public class HitRow : ObservableObject
    {
        public HitRow(ScanHit hit) { Hit = hit; }
        public ScanHit Hit { get; }
        public void Refresh() => OnPropertyChanged(string.Empty);

        public string DateText => Hit.StartLocal.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        public string TimeText => Hit.StartLocal.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string FrequencyText => (Hit.FrequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);
        public string Name => Hit.Name;
        public string SnrText => $"+{Hit.PeakSnrDb:0} dB";
        public string CtcssText => Hit.CtcssHz is double hz ? hz.ToString("0.0", CultureInfo.InvariantCulture) + " Hz" : "–";
        public string DcsText => Hit.DcsCode is int c ? ToneTables.DcsText(c) : "–";
        public string PolarityText => Hit.DcsCode == null ? "–" : Hit.DcsInverted ? Res.Strings.Scanner_PolarityInverse : Res.Strings.Scanner_PolarityNormal;
        public string ConfidenceText
        {
            get
            {
                var parts = new List<string>();
                if (Hit.CtcssHz != null) parts.Add($"CTCSS {Hit.CtcssConfidence:0}%");
                if (Hit.DcsCode != null) parts.Add($"DCS {Hit.DcsConfidence:0}%");
                return parts.Count == 0 ? "–" : string.Join(" · ", parts);
            }
        }
        public string DurationText => Hit.Ended ? TimeSpan.FromSeconds(Math.Round(Hit.DurationSeconds)).ToString(@"m\:ss") : Res.Strings.Scanner_DurationInProgress;
    }

    public class ScannerViewModel : ObservableObject
    {
        private const int MemoryCount = 1000;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private readonly ModuleManager _manager;
        private readonly ScannerEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly ScannerStore _store = new();
        private readonly ScannerSettings _s;
        private readonly DispatcherTimer _tick;
        private readonly DispatcherTimer _memorySaveTimer;
        private readonly DispatcherTimer _historySaveTimer;
        private readonly Dictionary<long, HitRow> _rowsById = new();

        private PcmAudioPlayer? _player;
        private ScannerStatus? _status;
        private bool _running, _busy;
        private double _audioLevel;
        private string _memoryFilter = "";
        private bool _onlyUsed = true;
        private string _message = "";
        private ToneScanResult? _toneResult;
        private DeviceInfo? _selectedDevice;
        private bool _toneScanRunning;
        private MemorySlot? _selectedMemory;
        private string _lockedSelection = "";
        private int _gainIndex;

        public static IReadOnlyList<DemodMode> Modes { get; } = new[] { DemodMode.Nfm, DemodMode.Am, DemodMode.Wfm, DemodMode.Usb, DemodMode.Lsb, DemodMode.Cw };
        public static IReadOnlyList<string> CtcssChoices { get; } =
            new[] { "" }.Concat(ToneTables.Ctcss.Select(t => t.ToString("0.0", Inv))).ToList();

        public ScannerViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Scanner;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _s = _store.LoadSettings();
            _gainIndex = NearestGainIndex(_s.Gain * 10);

            for (var i = 1; i <= MemoryCount; i++) Memories.Add(new MemorySlot(i));
            foreach (var d in _store.LoadMemories())
                if (d.Number is >= 1 and <= MemoryCount) Memories[d.Number - 1].Apply(d);
            foreach (var m in Memories) m.PropertyChanged += OnMemoryChanged;
            MemoriesView = new ListCollectionView(Memories) { Filter = FilterMemory };

            foreach (var h in _store.LoadHistory().OrderByDescending(h => h.StartLocal))
            {
                h.Ended = true; // anything left over from an interrupted run is over
                History.Add(new HitRow(h));
            }
            foreach (var f in _s.LockedFrequencies) LockedFrequencies.Add(f);

            _engine.ResumeDelayMs = (int)(_s.ResumeDelaySeconds * 1000);
            _engine.GeneralSquelchDb = _s.SquelchDb;
            _engine.PriorityIntervalMs = (int)(_s.PriorityIntervalSeconds * 1000);
            _engine.Verbose = _s.Verbose;
            _engine.SetLockedFrequencies(_s.LockedFrequencies);

            _engine.StatusChanged += st => _dispatcher.BeginInvoke(() => ApplyStatus(st));
            _engine.Audio += OnAudio;
            _engine.SetNeural(_s.NeuralLevel);
            Transcript = new SDRCrew.Desktop.Views.Spectrum.TranscriptPanel(() => new SDRCrew.Web.Services.Whisper.SpeechTranscriber(
                () => _status?.FrequencyHz ?? 0,
                handler => { Action<byte[], int> a = handler; _engine.RawAudio += a; return () => _engine.RawAudio -= a; }), dispatcher);
            _engine.HitChanged += h => _dispatcher.BeginInvoke(() => OnHit(h));
            // a transmission on a frequency that is not a memory: measure it and look it up in the signal database (only when the database is installed)
            _engine.HitMeasured += (h, m) =>
            {
                if (!string.IsNullOrWhiteSpace(h.Name) || m.SnrDb < 15 || m.Bandwidth99Hz <= 0) return;
                var hits = SDRCrew.Web.Services.SigId.SigIdService.Identify(h.FrequencyHz, m);
                var mhz = (h.FrequencyHz / 1e6).ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
                var names = hits.Count == 0 ? SDRCrew.Web.Loc.T("nessun candidato nell'archivio", "no candidate in the database") : string.Join(" · ", hits.Select(x => x.Signal.Name));
                var feat = m.Traits == null ? "" : " (" + m.Traits.Modulation + (m.Traits.BaudHz > 0 ? ", " + m.Traits.BaudHz.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " baud" : "") + ")";
                SDRCrew.Web.Services.Diary.Diary.AddOnce("unk:" + (h.FrequencyHz / 1000), SDRCrew.Web.Services.Diary.DiaryKind.Unknown, mhz + " MHz", SDRCrew.Web.Loc.T("Segnale sconosciuto allo scanner: ", "Unknown signal on the scanner: ") + names + feat, h.FrequencyHz);
                _dispatcher.BeginInvoke(() => AddLog(SDRCrew.Web.Loc.T($"IDENTIFICA {mhz} MHz — {names}{feat}", $"IDENTIFY {mhz} MHz — {names}{feat}")));
            };
            _engine.LogLine += line => _dispatcher.BeginInvoke(() => AddLog(line));
            _engine.ToneScanFinished += r => _dispatcher.BeginInvoke(() => OnToneScanFinished(r));

            StartCommand = new RelayCommand(() => _ = StartScanAsync(), () => !_running && !_busy);
            StopCommand = new RelayCommand(StopScan, () => _running);
            PauseCommand = new RelayCommand(() => _engine.Pause(), () => _running && !_engine.IsPaused && !_toneScanRunning);
            ResumeCommand = new RelayCommand(() => _engine.Resume(), () => _running && (_engine.IsPaused || IsSignal || IsWaitingResume));
            ToneScanCommand = new RelayCommand(() => _ = StartToneScanAsync(), () => !_running && !_busy);
            LockoutCommand = new RelayCommand(LockoutCurrent, () => _running && (_status?.FrequencyHz ?? 0) > 0);
            PriorityCommand = new RelayCommand(TogglePriorityOfCurrent, () => CurrentMemory != null);
            SaveToMemoryCommand = new RelayCommand(SaveToMemory, () => HasToneToSave);
            SaveFrequencyCommand = new RelayCommand(SaveCurrentFrequency, () => _running && (_status?.FrequencyHz ?? 0) > 0);
            SaveHitCommand = new RelayCommand(p => { if (p is HitRow h) SaveHit(h); });
            ListenMemoryCommand = new RelayCommand(p => _ = ListenMemoryAsync(p as MemorySlot ?? _selectedMemory), p => !_running && !_busy && ((p as MemorySlot ?? _selectedMemory)?.IsUsed ?? false));
            NewMemoryCommand = new RelayCommand(NewMemory);
            ClearMemoryCommand = new RelayCommand(p => DeleteMemory(p as MemorySlot ?? _selectedMemory), p => (p as MemorySlot ?? _selectedMemory)?.IsUsed ?? false);
            // moving swaps two slots' contents, and the running scan addresses memories by number: only while stopped
            MoveMemoryUpCommand = new RelayCommand(() => MoveSelected(-1), () => CanMoveSelected);
            MoveMemoryDownCommand = new RelayCommand(() => MoveSelected(+1), () => CanMoveSelected);
            MoveMemoryToCommand = new RelayCommand(MoveSelectedTo, () => CanMoveSelected);
            ClearHistoryCommand = new RelayCommand(ClearHistory);
            ExportHistoryCommand = new RelayCommand(ExportHistory);
            ExportMemoriesCommand = new RelayCommand(ExportMemories);
            ImportMemoriesCommand = new RelayCommand(ImportMemories);
            ClearLogCommand = new RelayCommand(() => Log.Clear());
            UnlockCommand = new RelayCommand(p => { if (p is long f) Unlock(f); });
            UnlockAllCommand = new RelayCommand(UnlockAll, () => LockedFrequencies.Count > 0 || Memories.Any(m => m.IsUsed && m.Lockout));
            RefreshDevicesCommand = new RelayCommand(() => _ = LoadDevicesAsync());

            _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _tick.Start();
            _memorySaveTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, __) => { _memorySaveTimer!.Stop(); SaveMemories(); }, dispatcher);
            _historySaveTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, __) => { _historySaveTimer!.Stop(); SaveHistory(); }, dispatcher);

            _ = LoadDevicesAsync();
        }

        // ------------------------------------------------------------------ collections / commands
        public ObservableCollection<MemorySlot> Memories { get; } = new();
        public ListCollectionView MemoriesView { get; }
        public ObservableCollection<HitRow> History { get; } = new();
        public ObservableCollection<string> Log { get; } = new();
        public ObservableCollection<long> LockedFrequencies { get; } = new();
        public ObservableCollection<DeviceInfo> Devices { get; } = new();

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand PauseCommand { get; }
        public ICommand ResumeCommand { get; }
        public ICommand ToneScanCommand { get; }
        public ICommand LockoutCommand { get; }
        public ICommand PriorityCommand { get; }
        public ICommand SaveToMemoryCommand { get; }
        public ICommand SaveFrequencyCommand { get; }
        public ICommand SaveHitCommand { get; }
        public string SaveFrequencyText => SDRCrew.Web.Loc.T("💾 SALVA IN MEMORIA", "💾 SAVE TO MEMORY");
        public string SaveFrequencyTip => SDRCrew.Web.Loc.T("Mette la frequenza che sta ascoltando (con CTCSS/DCS se rilevati) nella prima memoria libera", "Puts the frequency it is listening to (with CTCSS/DCS if detected) in the first free memory");
        public string SaveHitTip => SDRCrew.Web.Loc.T("Salva questa frequenza nelle memorie", "Save this frequency to the memories");
        public string ColMemory => SDRCrew.Web.Loc.T("Memoria", "Memory");
        public ICommand ListenMemoryCommand { get; }
        public ICommand ClearMemoryCommand { get; }
        public ICommand MoveMemoryUpCommand { get; }
        public ICommand MoveMemoryDownCommand { get; }
        public ICommand MoveMemoryToCommand { get; }
        public ICommand NewMemoryCommand { get; }

        // Raised after a memory changed position so the grid can scroll it into view.
        public event Action<MemorySlot>? MemoryRevealRequested;
        public ICommand ClearHistoryCommand { get; }
        public ICommand ExportHistoryCommand { get; }
        public ICommand ExportMemoriesCommand { get; }
        public ICommand ImportMemoriesCommand { get; }
        public ICommand ClearLogCommand { get; }
        public ICommand UnlockCommand { get; }
        public ICommand UnlockAllCommand { get; }
        public ICommand RefreshDevicesCommand { get; }

        // ------------------------------------------------------------------ settings bound to the view
        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _s.DeviceIndex = value.Index; SaveSettings(); } }
        }

        public string[] SamplingModes { get; } =
        {
            Res.Strings.SamplingMode_Quadrature,
            Res.Strings.SamplingMode_DirectI,
            Res.Strings.SamplingMode_DirectQ,
        };

        public int DirectSamplingIndex
        {
            get => _s.DirectSamplingMode;
            set { if (_s.DirectSamplingMode != value) { _s.DirectSamplingMode = value; OnPropertyChanged(); SaveSettings(); } }
        }

        public bool OffsetTuning
        {
            get => _s.OffsetTuning;
            set { if (_s.OffsetTuning != value) { _s.OffsetTuning = value; OnPropertyChanged(); SaveSettings(); } }
        }

        public bool RtlAgc
        {
            get => _s.RtlAgc;
            set { if (_s.RtlAgc != value) { _s.RtlAgc = value; OnPropertyChanged(); SaveSettings(); } }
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
                SaveSettings();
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
                _s.Gain = (int)Math.Round(SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0);
                OnPropertyChanged(nameof(GainLabel));
                SaveSettings();
            }
        }

        public string GainLabel => (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";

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

        public string PpmText { get => _s.PpmError.ToString(Inv); set { if (int.TryParse(value?.Trim(), out var p)) { _s.PpmError = p; SaveSettings(); } OnPropertyChanged(); } }

        public bool SourceRange { get => _s.Source == ScanSourceKind.Range; set { if (value) SetSource(ScanSourceKind.Range); } }
        public bool SourceList { get => _s.Source == ScanSourceKind.FrequencyList; set { if (value) SetSource(ScanSourceKind.FrequencyList); } }
        public bool SourceMemories { get => _s.Source == ScanSourceKind.Memories; set { if (value) SetSource(ScanSourceKind.Memories); } }
        private void SetSource(ScanSourceKind k)
        {
            if (_s.Source == k) return;
            _s.Source = k; SaveSettings();
            OnPropertyChanged(nameof(SourceRange)); OnPropertyChanged(nameof(SourceList)); OnPropertyChanged(nameof(SourceMemories));
        }

        public string RangeStartText { get => _s.RangeStartMHz.ToString("0.0###", Inv); set { if (TryNum(value, out var v)) { _s.RangeStartMHz = v; SaveSettings(); } OnPropertyChanged(); } }
        public string RangeEndText { get => _s.RangeEndMHz.ToString("0.0###", Inv); set { if (TryNum(value, out var v)) { _s.RangeEndMHz = v; SaveSettings(); } OnPropertyChanged(); } }
        public string RangeStepText { get => _s.RangeStepKHz.ToString("0.0###", Inv); set { if (TryNum(value, out var v)) { _s.RangeStepKHz = v; SaveSettings(); } OnPropertyChanged(); } }
        public DemodMode RangeMode { get => _s.RangeMode; set { _s.RangeMode = value; SaveSettings(); OnPropertyChanged(); } }
        public string FrequencyListText { get => _s.FrequencyList; set { _s.FrequencyList = value ?? ""; SaveSettings(); OnPropertyChanged(); } }
        public DemodMode ListMode { get => _s.ListMode; set { _s.ListMode = value; SaveSettings(); OnPropertyChanged(); } }
        public IReadOnlyList<string> Groups => new[] { "" }.Concat(Memories.Where(m => m.IsUsed && m.Group.Length > 0).Select(m => m.Group).Distinct().OrderBy(g => g)).ToList();
        public string MemoryGroup { get => _s.MemoryGroup; set { _s.MemoryGroup = value ?? ""; SaveSettings(); OnPropertyChanged(); } }
        public bool AddPriorityMemories { get => _s.AddPriorityMemories; set { _s.AddPriorityMemories = value; SaveSettings(); OnPropertyChanged(); } }

        public int SquelchDb
        {
            get => _s.SquelchDb;
            set { _s.SquelchDb = Math.Clamp(value, 3, 40); _engine.GeneralSquelchDb = _s.SquelchDb; SaveSettings(); OnPropertyChanged(); OnPropertyChanged(nameof(SquelchText)); }
        }
        public string SquelchText => SDRCrew.Web.Loc.T($"{_s.SquelchDb} dB sopra il rumore", $"{_s.SquelchDb} dB above the noise");
        public double ResumeDelaySeconds
        {
            get => _s.ResumeDelaySeconds;
            set { _s.ResumeDelaySeconds = Math.Round(Math.Clamp(value, 0, 30) * 2) / 2; _engine.ResumeDelayMs = (int)(_s.ResumeDelaySeconds * 1000); SaveSettings(); OnPropertyChanged(); OnPropertyChanged(nameof(ResumeDelayText)); }
        }
        public string ResumeDelayText => $"{_s.ResumeDelaySeconds:0.#} s";
        public double PriorityIntervalSeconds
        {
            get => _s.PriorityIntervalSeconds;
            set { _s.PriorityIntervalSeconds = Math.Clamp(Math.Round(value), 2, 60); _engine.PriorityIntervalMs = (int)(_s.PriorityIntervalSeconds * 1000); SaveSettings(); OnPropertyChanged(); OnPropertyChanged(nameof(PriorityIntervalText)); }
        }
        public string PriorityIntervalText => $"{_s.PriorityIntervalSeconds:0} s";
        public bool Verbose { get => _s.Verbose; set { _s.Verbose = value; _engine.Verbose = value; SaveSettings(); OnPropertyChanged(); } }

        public SDRCrew.Desktop.Views.Spectrum.TranscriptPanel Transcript { get; private set; } = null!;
        public bool NeuralAvailable => _engine.NeuralAvailable;
        public string NeuralTip => SDRCrew.Web.Loc.T("Riduzione del rumore con rete neurale (RNNoise): toglie il fruscio e lascia la voce. A 10 usa solo l'audio pulito, più basso ne mescola una parte con l'originale.", "Neural noise suppression (RNNoise): removes the hiss and keeps the voice. At 10 only the cleaned audio is used, lower values mix part of it with the original.");
        public int NeuralLevel
        {
            get => _s.NeuralLevel;
            set
            {
                var v = Math.Clamp(value, 0, 10);
                if (_s.NeuralLevel == v) return;
                _s.NeuralLevel = v; SaveSettings();
                OnPropertyChanged(); OnPropertyChanged(nameof(NeuralLabel));
                _engine.SetNeural(v);
            }
        }
        public string NeuralLabel => _s.NeuralLevel == 0 ? "off" : _s.NeuralLevel.ToString();

        public int Volume
        {
            get => _s.VolumePercent;
            set { _s.VolumePercent = Math.Clamp(value, 0, 100); if (_player != null) _player.Volume = _s.VolumePercent / 100f; SaveSettings(); OnPropertyChanged(); }
        }
        public bool Muted
        {
            get => _s.Muted;
            set { _s.Muted = value; if (_player != null) _player.Muted = value; SaveSettings(); OnPropertyChanged(); }
        }
        public double AudioLevel { get => _audioLevel; private set => Set(ref _audioLevel, value); }

        public string ToneScanFrequencyText { get => _s.ToneScanMHz.ToString("0.0####", Inv); set { if (TryNum(value, out var v)) { _s.ToneScanMHz = v; SaveSettings(); } OnPropertyChanged(); } }
        public DemodMode ToneScanMode { get => _s.ToneScanMode; set { _s.ToneScanMode = value; SaveSettings(); OnPropertyChanged(); } }

        public string MemoryFilter { get => _memoryFilter; set { if (Set(ref _memoryFilter, value ?? "")) MemoriesView.Refresh(); } }
        public bool OnlyUsed { get => _onlyUsed; set { if (Set(ref _onlyUsed, value)) MemoriesView.Refresh(); } }
        public MemorySlot? SelectedMemory
        {
            get => _selectedMemory;
            set
            {
                var previous = _selectedMemory;
                if (!Set(ref _selectedMemory, value)) return;
                CommandManager.InvalidateRequerySuggested();
                // With "Solo usate" only an unused slot can appear/disappear because it is (no longer) selected. A view Refresh()
                // resets the grid's selection, so it must not run for an ordinary click on a used row - doing it there, inside
                // the selection change itself, left every row unselectable and therefore impossible to edit - and when it is
                // needed it runs after the grid has finished handling the click.
                if (_onlyUsed && (previous is { IsUsed: false } || value is { IsUsed: false }))
                    _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => MemoriesView.Refresh()));
            }
        }
        public string Message { get => _message; private set => Set(ref _message, value); }
        public string MemoryCountText => string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MemoryCountFormat, Memories.Count(m => m.IsUsed), MemoryCount);

        private static bool TryNum(string? text, out double v) =>
            double.TryParse((text ?? "").Trim().Replace(',', '.'), NumberStyles.Float, Inv, out v) && v >= 0;

        // ------------------------------------------------------------------ live display
        public bool IsRunning => _running;
        public bool IsSignal => _status?.State == ScannerState.Receiving;
        public bool IsWaitingResume => _status?.State == ScannerState.WaitResume;
        public bool IsPausedNow => _status?.State == ScannerState.Paused;
        public bool ToneScanRunning => _toneScanRunning;

        public string FrequencyText => _status is { FrequencyHz: > 0 } s ? (s.FrequencyHz / 1e6).ToString("0.0000", Inv) : "––.––––";
        public string ChannelText
        {
            get
            {
                if (_status == null || _status.FrequencyHz == 0) return _running ? (_status?.ScanInfo ?? "") : Res.Strings.Scanner_Ready;
                var parts = new List<string>();
                if (_status.MemoryNumber is int n) parts.Add($"M{n:000}");
                if (_status.Name.Length > 0) parts.Add(_status.Name);
                parts.Add(_status.Mode.ToString().ToUpperInvariant());
                if (_status.Priority) parts.Add(Res.Strings.Scanner_Priority);
                return string.Join(" · ", parts);
            }
        }
        public double SignalValue => Math.Clamp((_status?.SnrDb ?? 0) / 40.0, 0, 1);
        public string SignalText => _status == null || !_running ? "–" : $"{_status.SnrDb:+0;-0;0} dB";
        public string SignalClassText => (_running ? _status?.Signal ?? SignalClass.None : SignalClass.None) switch
        {
            SignalClass.Transmission => Res.Strings.Scanner_SignalTransmissionPresent,
            SignalClass.Valid => Res.Strings.Scanner_SignalValid,
            SignalClass.Noise => Res.Strings.Scanner_SignalNoise,
            _ => Res.Strings.Scanner_SignalNone,
        };

        public string StatusText => _status?.State switch
        {
            null or ScannerState.Stopped => _toneResult != null && !_running ? "TONE SCAN: DONE" : "READY",
            ScannerState.Scanning => _status.StateText,
            ScannerState.Verifying => _toneScanRunning ? _status.StateText : "VERIFYING SIGNAL…",
            ScannerState.Receiving => _toneScanRunning ? _status.StateText : "SIGNAL DETECTED",
            ScannerState.WaitResume => _status.Held ? "SIGNAL LOST · HOLD" : $"SIGNAL LOST · RESUME IN {_status.ResumeCountdownSeconds:0.0} s",
            ScannerState.Paused => "PAUSED",
            _ => _status.StateText,
        };

        public string ScanStatusText => _status?.State switch
        {
            ScannerState.Scanning => "SCAN",
            ScannerState.Verifying => "HOLD",
            ScannerState.Receiving => _status.Held ? Res.Strings.Scanner_HoldManual : "HOLD",
            ScannerState.WaitResume => _status.Held ? Res.Strings.Scanner_HoldManual : "RESUME SCAN",
            ScannerState.Paused => "PAUSED",
            _ => "STOPPED",
        };

        public string ScanInfoText => _running ? _status?.ScanInfo ?? "" : "";

        public string CtcssText
        {
            get
            {
                if (!ReceivingNow) return "–";
                if (_status!.Mode != DemodMode.Nfm) return Res.Strings.Scanner_NotApplicableNfmOnly;
                var t = _status!.Tones;
                if (t.CtcssHz != null) return t.CtcssText;
                return t.AnalyzedSeconds < 3.5 ? Res.Strings.Scanner_AnalyzingInProgress : "NOT DETECTED";
            }
        }
        public string CtcssDetail
        {
            get
            {
                if (!ReceivingNow || _status!.Mode != DemodMode.Nfm) return "";
                var t = _status!.Tones;
                if (t.CtcssHz != null) return string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_CtcssDetectedFormat, t.CtcssConfidence.ToString("0", CultureInfo.InvariantCulture), t.CtcssLevelHz / 1000);
                return t.AnalyzedSeconds < 3.5 ? "" : "CTCSS: NOT DETECTED";
            }
        }
        public bool CtcssFound => ReceivingNow && _status!.Tones.CtcssHz != null;

        public string DcsText
        {
            get
            {
                if (!ReceivingNow) return "–";
                if (_status!.Mode != DemodMode.Nfm) return Res.Strings.Scanner_NotApplicableNfmOnly;
                var t = _status!.Tones;
                if (t.DcsCode != null) return t.DcsText;
                return t.AnalyzedSeconds < 4.5 ? Res.Strings.Scanner_AnalyzingInProgress : "NOT DETECTED";
            }
        }
        public string DcsDetail
        {
            get
            {
                if (!ReceivingNow || _status!.Mode != DemodMode.Nfm) return "";
                var t = _status!.Tones;
                if (t.DcsCode == null) return t.AnalyzedSeconds < 4.5 ? "" : "DCS: NOT DETECTED";
                var s = $"DCS DETECTED · POLARITY: {(t.DcsInverted ? "INVERTED" : "NORMAL")} · Confidence {t.DcsConfidence:0}%";
                if (t.DcsAltCode != null) s += "\n" + string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_SameWaveformNote, t.DcsAltText.ToUpperInvariant());
                return s;
            }
        }
        public bool DcsFound => ReceivingNow && _status!.Tones.DcsCode != null;

        private bool ReceivingNow => _running && _status?.State is ScannerState.Receiving or ScannerState.WaitResume;

        public string ToneResultText
        {
            get
            {
                if (_toneResult is not { } r) return "";
                var t = r.Tones;
                var sb = new StringBuilder();
                sb.AppendLine($"Frequency: {(r.FrequencyHz / 1e6).ToString("0.000###", Inv)} MHz");
                sb.AppendLine($"Signal: {(r.SignalDetected ? "Detected" : "Not detected")}  (+{r.PeakSnrDb:0} dB, " +
                    string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_AnalyzedSecondsSuffix, r.AnalyzedSeconds.ToString("0.0", Inv)) + ")");
                sb.AppendLine(t.CtcssHz != null ? $"CTCSS: {t.CtcssText}   (Confidence {t.CtcssConfidence:0}%)" : "CTCSS: Not detected");
                sb.AppendLine(t.DcsCode != null ? $"DCS: {t.DcsText}   (Confidence {t.DcsConfidence:0}%)" : "DCS: Not detected");
                if (t.DcsCode != null)
                {
                    sb.AppendLine($"Polarity: {(t.DcsInverted ? "Inverted" : "Normal")}");
                    if (t.DcsAltCode != null) sb.AppendLine(string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_IdenticalWaveformParenthetical, t.DcsAltText));
                }
                return sb.ToString().TrimEnd();
            }
        }
        public bool HasToneResult => _toneResult != null;

        public Brush StatusBrush =>
            _status?.State switch
            {
                ScannerState.Receiving => (Brush)Application.Current.FindResource("GreenBrush"),
                ScannerState.WaitResume => (Brush)Application.Current.FindResource("OrangeBrush"),
                ScannerState.Verifying => (Brush)Application.Current.FindResource("OrangeBrush"),
                ScannerState.Paused => (Brush)Application.Current.FindResource("PurpleBrush"),
                ScannerState.Scanning => (Brush)Application.Current.FindResource("Accent2Brush"),
                _ => (Brush)Application.Current.FindResource("MutedBrush"),
            };

        private MemorySlot? CurrentMemory => _status?.MemoryNumber is int n && n >= 1 && n <= MemoryCount ? Memories[n - 1] : null;
        private bool HasToneToSave => (_status is { FrequencyHz: > 0 } && (_status.Tones.CtcssHz != null || _status.Tones.DcsCode != null) && _running)
                                      || (_toneResult != null && (_toneResult.Tones.CtcssHz != null || _toneResult.Tones.DcsCode != null));

        // ------------------------------------------------------------------ engine callbacks
        private void ApplyStatus(ScannerStatus st)
        {
            var was = _status?.State;
            _status = st;

            if (!_engine.IsRunning && _running)
            {
                // the engine ended by itself (tone scan finished, dongle lost)
                _running = false;
                _toneScanRunning = false;
                DisposePlayer();
            }
            else if (st.State == ScannerState.Stopped && _running && !_engine.IsRunning)
            {
                _running = false;
            }

            OnPropertyChanged(string.Empty);
            if (was != st.State) CommandManager.InvalidateRequerySuggested();
        }

        private void OnAudio(byte[] pcm, int rate)
        {
            var player = _player;
            if (player == null || player.SampleRate != rate)
            {
                _dispatcher.Invoke(() => CreatePlayer(rate));
                player = _player;
            }
            player?.Write(pcm, pcm.Length);
        }

        private void OnHit(ScanHit hit)
        {
            if (!_rowsById.TryGetValue(hit.Id, out var row))
            {
                row = new HitRow(hit);
                _rowsById[hit.Id] = row;
                History.Insert(0, row);
                while (History.Count > ScannerStore.MaxHistory) History.RemoveAt(History.Count - 1);
            }
            else row.Refresh();
            if (hit.Ended) _historySaveTimer.Start();
        }

        private void OnToneScanFinished(ToneScanResult r)
        {
            _toneResult = r;
            OnPropertyChanged(nameof(ToneResultText));
            OnPropertyChanged(nameof(HasToneResult));
            AddLog($"TONE SCAN {(r.FrequencyHz / 1e6).ToString("0.0000", Inv)} MHz — CTCSS: {(r.Tones.CtcssHz != null ? r.Tones.CtcssText : "not detected")} · DCS: {(r.Tones.DcsCode != null ? r.Tones.DcsText + (r.Tones.DcsInverted ? " inverted" : " normal") : "not detected")}");
            CommandManager.InvalidateRequerySuggested();
        }

        private void AddLog(string line)
        {
            Log.Insert(0, $"{DateTime.Now:HH:mm:ss}  {line}");
            while (Log.Count > 400) Log.RemoveAt(Log.Count - 1);
        }

        private void Tick()
        {
            var p = _player;
            AudioLevel = p == null || !_running ? Math.Max(0, _audioLevel - 0.1) : Math.Clamp(p.Peak * 1.4, 0, 1);
            if (_status?.State == ScannerState.WaitResume) OnPropertyChanged(nameof(StatusText));
            else if (_running && !_engine.IsRunning) ApplyStatus(_status! with { State = ScannerState.Stopped, StateText = "STOPPED" });
        }

        // ------------------------------------------------------------------ audio
        private void CreatePlayer(int rate)
        {
            DisposePlayer();
            _player = new PcmAudioPlayer(rate) { Volume = _s.VolumePercent / 100f, Muted = _s.Muted };
        }

        private void DisposePlayer()
        {
            var p = _player;
            _player = null;
            try { p?.Dispose(); } catch { }
        }

        // ------------------------------------------------------------------ scanning
        private static int? ParseDcs(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length == 0) return null;
            try { var v = Convert.ToInt32(text.PadLeft(3, '0'), 8); return ToneTables.Dcs.Contains(v) ? v : null; } catch { return null; }
        }

        private List<ScanTarget> BuildTargets(out string error)
        {
            error = "";
            var targets = new List<ScanTarget>();
            switch (_s.Source)
            {
                case ScanSourceKind.Range:
                {
                    if (_s.RangeEndMHz <= _s.RangeStartMHz || _s.RangeStepKHz <= 0 || _s.RangeStartMHz < 0.5)
                    { error = Res.Strings.Scanner_RangeInvalid; return targets; }
                    var step = (long)Math.Round(_s.RangeStepKHz * 1000);
                    var start = (long)Math.Round(_s.RangeStartMHz * 1e6);
                    var end = (long)Math.Round(_s.RangeEndMHz * 1e6);
                    var count = (end - start) / step + 1;
                    if (count > 20_000) { error = string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_RangeTooManyChannels, count); return targets; }
                    for (var f = start; f <= end; f += step)
                        targets.Add(new ScanTarget { FrequencyHz = f, Mode = _s.RangeMode });
                    break;
                }
                case ScanSourceKind.FrequencyList:
                {
                    foreach (Match m in Regex.Matches(_s.FrequencyList ?? "", @"\d+(?:[.,]\d+)?"))
                        if (double.TryParse(m.Value.Replace(',', '.'), NumberStyles.Float, Inv, out var mhz) && mhz >= 0.5)
                            targets.Add(new ScanTarget { FrequencyHz = (long)Math.Round(mhz * 1e6), Mode = _s.ListMode });
                    if (targets.Count == 0) error = Res.Strings.Scanner_ListNoValidFreq;
                    break;
                }
                default:
                {
                    foreach (var m in Memories.Where(m => m.IsUsed && !m.Lockout && (_s.MemoryGroup.Length == 0 || m.Group == _s.MemoryGroup)))
                        targets.Add(FromMemory(m));
                    if (targets.Count == 0) error = Res.Strings.Scanner_NoUsableMemory;
                    break;
                }
            }

            // priority memories are always looked at, whatever the source
            if (error.Length == 0 && _s.AddPriorityMemories && _s.Source != ScanSourceKind.Memories)
                foreach (var m in Memories.Where(m => m.IsUsed && m.Priority && !m.Lockout))
                    if (!targets.Any(t => t.FrequencyHz == m.FrequencyHz)) targets.Add(FromMemory(m));
            return targets;
        }

        private static ScanTarget FromMemory(MemorySlot m) => new()
        {
            FrequencyHz = m.FrequencyHz, Mode = m.Mode, SquelchDb = m.SquelchDb, Name = m.Name, MemoryNumber = m.Number, Priority = m.Priority,
            RequiredCtcssHz = double.TryParse((m.Ctcss ?? "").Replace(',', '.'), NumberStyles.Float, Inv, out var ct) && ct > 0 ? ct : null,
            RequiredDcsCode = ParseDcs(m.Dcs ?? ""),
        };

        private IEnumerable<long> LockedSet() =>
            LockedFrequencies.Concat(Memories.Where(m => m.IsUsed && m.Lockout).Select(m => m.FrequencyHz)).Distinct().ToList();

        private async Task StartCoreAsync(List<ScanTarget> targets, bool toneScan)
        {
            if (_running || _busy) return;
            _busy = true;
            try
            {
                Message = "";
                // an explicit single channel (tone scan, "Ascolta" on a memory) is scanned even if it is locked out
                _engine.SetLockedFrequencies(toneScan || targets.Count == 1 ? Array.Empty<long>() : LockedSet());
                _engine.ResumeDelayMs = (int)(_s.ResumeDelaySeconds * 1000);
                _engine.GeneralSquelchDb = _s.SquelchDb;
                if (!toneScan) _toneResult = null;
                OnPropertyChanged(nameof(ToneResultText)); OnPropertyChanged(nameof(HasToneResult));
                await _manager.StartScannerAsync(_selectedDevice?.Index ?? _s.DeviceIndex, targets, _s.GainAuto, _s.Gain, _s.PpmError, _s.RtlAgc, _s.OffsetTuning, _s.DirectSamplingMode, toneScan);
                _running = true;
                _toneScanRunning = toneScan;
                Transcript.ReceiverStateChanged(true);
                CreatePlayer(8000);
                AddLog(toneScan
                    ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_LogToneScanOn, (targets[0].FrequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture))
                    : string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_LogStartScan, targets.Count));
            }
            catch (Exception ex)
            {
                Message = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message);
                try { _manager.StopScanner(); } catch { }
            }
            finally { _busy = false; }
            OnPropertyChanged(string.Empty);
            CommandManager.InvalidateRequerySuggested();
            _ = LoadDevicesAsync();
        }

        private async Task StartScanAsync()
        {
            var targets = BuildTargets(out var error);
            if (error.Length > 0) { Message = error; return; }
            await StartCoreAsync(targets, false);
        }

        private async Task ListenMemoryAsync(MemorySlot? slot)
        {
            if (slot is not { IsUsed: true }) return;
            await StartCoreAsync(new List<ScanTarget> { FromMemory(slot) }, false);
        }

        private async Task StartToneScanAsync()
        {
            if (_s.ToneScanMHz < 0.5) { Message = Res.Strings.Scanner_InvalidToneScanFreq; return; }
            var t = new ScanTarget { FrequencyHz = (long)Math.Round(_s.ToneScanMHz * 1e6), Mode = DemodMode.Nfm, Name = "Tone Scan" };
            await StartCoreAsync(new List<ScanTarget> { t }, true);
        }

        private void StopScan()
        {
            try { _manager.StopScanner(); } catch { }
            Transcript.ReceiverStateChanged(false);
            _running = false;
            _toneScanRunning = false;
            DisposePlayer();
            AddLog("STOP");
            OnPropertyChanged(string.Empty);
            CommandManager.InvalidateRequerySuggested();
            _ = LoadDevicesAsync();
        }

        // ------------------------------------------------------------------ lockout / priority / save
        private void LockoutCurrent()
        {
            if (_status is not { FrequencyHz: > 0 } s) return;
            var f = s.FrequencyHz;
            if (!LockedFrequencies.Contains(f)) { LockedFrequencies.Add(f); _s.LockedFrequencies = LockedFrequencies.ToList(); SaveSettings(); }
            if (CurrentMemory is { } m) m.Lockout = true;
            _engine.Lockout(f);
            AddLog($"LOCKOUT {f / 1e6:0.0000} MHz");
        }

        public string UnlockAllText => SDRCrew.Web.Loc.T("Riabilita tutte", "Re-enable all");

        // Every excluded frequency back in the scan: the list on the right and the "Escl." box of each memory
        private void UnlockAll()
        {
            LockedFrequencies.Clear();
            _s.LockedFrequencies = new List<long>();
            SaveSettings();
            foreach (var m in Memories.Where(m => m.IsUsed && m.Lockout)) m.Lockout = false;
            _engine.SetLockedFrequencies(LockedSet());
            AddLog(SDRCrew.Web.Loc.T("Tutte le frequenze escluse sono state riabilitate", "All excluded frequencies were re-enabled"));
        }

        private void Unlock(long f)
        {
            LockedFrequencies.Remove(f);
            _s.LockedFrequencies = LockedFrequencies.ToList();
            SaveSettings();
            foreach (var m in Memories.Where(m => m.IsUsed && m.FrequencyHz == f && m.Lockout)) m.Lockout = false;
            _engine.SetLockedFrequencies(LockedSet());
            AddLog(string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_LogReenabled, (f / 1e6).ToString("0.0000", CultureInfo.InvariantCulture)));
        }

        private void TogglePriorityOfCurrent()
        {
            if (CurrentMemory is { } m) { m.Priority = !m.Priority; Message = m.Priority ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_PriorityOnMsg, m.Number) : string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_PriorityOffMsg, m.Number); }
        }

        // Stores the frequency (and the CTCSS/DCS that were detected) in a memory: the selected row if there is one, otherwise the
        // channel that already has this frequency, otherwise the first free one.
        private void SaveToMemory()
        {
            long freq; ToneReport tones; DemodMode mode; string name = "";
            if (_running && _status is { FrequencyHz: > 0 } s && (s.Tones.CtcssHz != null || s.Tones.DcsCode != null))
            { freq = s.FrequencyHz; tones = s.Tones; mode = s.Mode; name = s.Name; }
            else if (_toneResult is { } r) { freq = r.FrequencyHz; tones = r.Tones; mode = DemodMode.Nfm; }
            else return;

            var slot = _selectedMemory != null && (!_selectedMemory.IsUsed || _selectedMemory.FrequencyHz == freq)
                ? _selectedMemory
                : Memories.FirstOrDefault(m => m.IsUsed && m.FrequencyHz == freq) ?? Memories.FirstOrDefault(m => !m.IsUsed);
            if (slot == null) { Message = Res.Strings.Scanner_NoFreeMemory; return; }

            if (!slot.IsUsed)
            {
                slot.FrequencyMHz = freq / 1e6;
                slot.Mode = mode;
                slot.Name = name.Length > 0 ? name : $"Scan {freq / 1e6:0.000}";
            }
            slot.Ctcss = tones.CtcssHz is double hz ? hz.ToString("0.0", Inv) : "";
            slot.Dcs = tones.DcsCode is int c ? ToneTables.DcsText(c) : "";
            slot.DcsInverted = tones.DcsCode != null && tones.DcsInverted;
            MemoriesView.Refresh();   // a free slot has just become "used" while "Solo usate" was hiding it: it must show up in the list
            SelectedMemory = slot;
            MemoryRevealRequested?.Invoke(slot);
            Message = string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MemoriesSavedMsg, slot.Number, slot.FrequencyMHz);
            AddLog(Message);
            OnPropertyChanged(nameof(MemoryCountText));
        }

        private void SaveCurrentFrequency()
        {
            if (_status is not { FrequencyHz: > 0 } s) return;
            StoreInMemory(s.FrequencyHz, s.Mode, s.Name ?? "", s.Tones.CtcssHz, s.Tones.DcsCode, s.Tones.DcsInverted);
        }

        private void SaveHit(HitRow h) =>
            StoreInMemory(h.Hit.FrequencyHz, h.Hit.Mode, h.Hit.Name ?? "", h.Hit.CtcssHz, h.Hit.DcsCode, h.Hit.DcsInverted);

        // Puts a frequency in the memory that already has it (adding the tones that were heard) or else in the first free one.
        private void StoreInMemory(long freq, DemodMode mode, string name, double? ctcss, int? dcs, bool dcsInverted)
        {
            var slot = Memories.FirstOrDefault(m => m.IsUsed && m.FrequencyHz == freq) ?? Memories.FirstOrDefault(m => !m.IsUsed);
            if (slot == null) { Message = Res.Strings.Scanner_NoFreeMemory; return; }
            var already = slot.IsUsed;
            if (!already)
            {
                slot.FrequencyMHz = freq / 1e6;
                slot.Mode = mode;
                slot.Name = name.Length > 0 ? name : $"Scan {freq / 1e6:0.000}";
            }
            if (ctcss is double hz) slot.Ctcss = hz.ToString("0.0", Inv);
            if (dcs is int c) { slot.Dcs = ToneTables.DcsText(c); slot.DcsInverted = dcsInverted; }
            MemoriesView.Refresh();
            MemoryRevealRequested?.Invoke(slot);
            Message = already
                ? SDRCrew.Web.Loc.T($"La frequenza {freq / 1e6:0.0000} MHz è già nella memoria {slot.Number:000}.", $"{freq / 1e6:0.0000} MHz is already in memory {slot.Number:000}.")
                : string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MemoriesSavedMsg, slot.Number, slot.FrequencyMHz);
            AddLog(Message);
            OnPropertyChanged(nameof(MemoryCountText));
        }

        // ------------------------------------------------------------------ memories
        private bool FilterMemory(object o)
        {
            var m = (MemorySlot)o;
            if (_onlyUsed && !m.IsUsed && m != _selectedMemory) return false;
            var q = _memoryFilter.Trim();
            if (q.Length == 0) return true;
            return m.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || m.Notes.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || m.Group.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || m.FrequencyMHz.ToString("0.0000", Inv).Contains(q.Replace(',', '.'), StringComparison.Ordinal)
                   || m.Number.ToString(Inv) == q;
        }

        // Selects the first free slot (it stays visible even with "Solo usate") so its frequency can be typed in.
        private void NewMemory()
        {
            var slot = Memories.FirstOrDefault(m => !m.IsUsed);
            if (slot == null) { Message = Res.Strings.Scanner_AllMemoriesUsed; return; }
            OnlyUsed = false;
            SelectedMemory = slot;
            Message = string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MemoryFreeMsg, slot.Number);
        }

        private void DeleteMemory(MemorySlot? m)
        {
            if (m is not { IsUsed: true }) return;
            var label = m.Name.Length > 0 ? $"{m.Name} ({m.FrequencyMHz:0.0000} MHz)" : $"{m.FrequencyMHz:0.0000} MHz";
            if (AppMessageBox.Show(Application.Current.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_DeleteMemoryConfirm, m.Number, label), Res.Strings.Scanner_DeleteMemoryDialogTitle,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            m.Clear();
            Message = string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MemoryDeletedMsg, m.Number);
            if (ReferenceEquals(_selectedMemory, m)) SelectedMemory = null; // (the now-empty slot drops out of "Solo usate")
            MemoriesView.Refresh();
            OnPropertyChanged(nameof(MemoryCountText));
        }

        private bool CanMoveSelected => !_running && !_busy && _selectedMemory is { IsUsed: true };

        // One row up/down in the list as shown (with "Solo usate" that is the neighbouring used memory).
        private void MoveSelected(int delta)
        {
            if (_selectedMemory is not { IsUsed: true } m) return;
            var rows = MemoriesView.Cast<MemorySlot>().ToList();
            var i = rows.IndexOf(m);
            var j = i + delta;
            if (i < 0 || j < 0 || j >= rows.Count) return;
            SwapMemories(m, rows[j]);
        }

        private void MoveSelectedTo()
        {
            if (_selectedMemory is not { IsUsed: true } m) return;
            var dlg = new MoveMemoryDialog(m.Number, MemoryCount) { Owner = Application.Current.MainWindow };
            if (dlg.ShowDialog() != true) return;
            SwapMemories(m, Memories[dlg.Target - 1]);
        }

        // A memory's position is its slot number, so "moving" exchanges the contents of two slots: into an empty slot it is a
        // plain move, onto an occupied one the two memories trade places.
        private void SwapMemories(MemorySlot from, MemorySlot to)
        {
            if (ReferenceEquals(from, to)) return;
            var fromData = from.ToDto();
            var toData = to.ToDto();
            var swapped = to.IsUsed;
            from.Apply(toData);
            to.Apply(fromData);
            MemoriesView.Refresh(); // membership of "Solo usate" changed; this also drops the grid's selection...
            SelectedMemory = to;    // ...so the moved memory is selected again at its new position
            MemoryRevealRequested?.Invoke(to);
            Message = swapped
                ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MemoriesSwappedMsg, from.Number, to.Number)
                : string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MemoryMovedMsg, from.Number, to.Number);
        }

        private void OnMemoryChanged(object? sender, PropertyChangedEventArgs e)
        {
            _memorySaveTimer.Stop();
            _memorySaveTimer.Start();
            if (e.PropertyName == nameof(MemorySlot.IsUsed)) OnPropertyChanged(nameof(MemoryCountText));
            if (e.PropertyName == nameof(MemorySlot.Group)) OnPropertyChanged(nameof(Groups));
        }

        private void SaveMemories() => _store.SaveMemories(Memories.Where(m => m.IsUsed).Select(m => m.ToDto()).ToList());
        private void SaveSettings() => _store.SaveSettings(_s);
        private void SaveHistory() => _store.SaveHistory(History.Select(r => r.Hit).ToList());

        private static string Csv(string s) => s.Contains(';') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

        private void ExportMemories()
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = "memorie_scanner.csv" };
            if (dlg.ShowDialog(Application.Current.MainWindow) != true) return;
            var sb = new StringBuilder(Res.Strings.Scanner_MemoriesCsvHeader + "\r\n");
            foreach (var m in Memories.Where(m => m.IsUsed))
                sb.Append(string.Join(';', m.Number, Csv(m.Name), m.FrequencyMHz.ToString("0.0####", Inv), m.Mode, m.SquelchDb, m.Ctcss, m.Dcs,
                    m.DcsInverted ? 1 : 0, Csv(m.Notes), m.Lockout ? 1 : 0, m.Priority ? 1 : 0, Csv(m.Group))).Append("\r\n");
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            Message = string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MemoriesExportedMsg, dlg.FileName);
        }

        private void ImportMemories()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "CSV (*.csv)|*.csv" };
            if (dlg.ShowDialog(Application.Current.MainWindow) != true) return;
            try
            {
                var lines = File.ReadAllLines(dlg.FileName).Skip(1);
                var n = 0;
                foreach (var line in lines)
                {
                    var f = SplitCsv(line);
                    if (f.Count < 3 || !int.TryParse(f[0], out var num) || num < 1 || num > MemoryCount) continue;
                    if (!double.TryParse(f[2].Replace(',', '.'), NumberStyles.Float, Inv, out var mhz)) continue;
                    var m = Memories[num - 1];
                    m.Name = f[1]; m.FrequencyMHz = mhz;
                    if (f.Count > 3 && Enum.TryParse<DemodMode>(f[3], true, out var mode)) m.Mode = mode;
                    if (f.Count > 4 && int.TryParse(f[4], out var sq)) m.SquelchDb = sq;
                    if (f.Count > 5) m.Ctcss = f[5];
                    if (f.Count > 6) m.Dcs = f[6];
                    if (f.Count > 7) m.DcsInverted = f[7] == "1";
                    if (f.Count > 8) m.Notes = f[8];
                    if (f.Count > 9) m.Lockout = f[9] == "1";
                    if (f.Count > 10) m.Priority = f[10] == "1";
                    if (f.Count > 11) m.Group = f[11];
                    n++;
                }
                Message = string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MemoriesImportedMsg, n);
                MemoriesView.Refresh();
                OnPropertyChanged(nameof(MemoryCountText));
            }
            catch (Exception ex) { Message = string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_ImportFailedMsg, ex.Message); }
        }

        private static List<string> SplitCsv(string line)
        {
            var res = new List<string>();
            var sb = new StringBuilder();
            var quoted = false;
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (quoted) { if (c == '"') { if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else quoted = false; } else sb.Append(c); }
                else if (c == '"') quoted = true;
                else if (c == ';') { res.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
            res.Add(sb.ToString());
            return res;
        }

        // ------------------------------------------------------------------ history
        private void ClearHistory()
        {
            if (History.Count > 0 && AppMessageBox.Show(Application.Current.MainWindow, Res.Strings.Scanner_ClearHistoryConfirm, "Scanner",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            History.Clear();
            _rowsById.Clear();
            SaveHistory();
        }

        private void ExportHistory()
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"cronologia_scanner_{DateTime.Now:yyyyMMdd_HHmm}.csv" };
            if (dlg.ShowDialog(Application.Current.MainWindow) != true) return;
            var sb = new StringBuilder(Res.Strings.Scanner_HistoryCsvHeader + "\r\n");
            foreach (var r in History.Reverse())
            {
                var h = r.Hit;
                sb.Append(string.Join(';', r.DateText, r.TimeText, r.FrequencyText, Csv(h.Name), h.PeakSnrDb.ToString("0", Inv),
                    h.CtcssHz?.ToString("0.0", Inv) ?? "", h.DcsCode is int c ? ToneTables.DcsText(c) : "",
                    h.DcsCode == null ? "" : h.DcsInverted ? Res.Strings.Scanner_PolarityInverse : Res.Strings.Scanner_PolarityNormal,
                    h.CtcssHz != null ? h.CtcssConfidence.ToString("0", Inv) : "", h.DcsCode != null ? h.DcsConfidence.ToString("0", Inv) : "",
                    h.DurationSeconds.ToString("0", Inv))).Append("\r\n");
            }
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            Message = string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_HistoryExportedMsg, dlg.FileName);
        }

        // ------------------------------------------------------------------ devices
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
