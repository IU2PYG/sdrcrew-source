using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Dv
{
    public static class DvText
    {
        public static string ModeLabel(string mode) => mode switch
        {
            "DMR" => "DMR",
            "C4FM" => "Fusion",
            "DS" => "D-STAR",
            "PK" => "APRS",
            _ => mode,
        };

        public static string Mhz(long hz) => (hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture) + " MHz";
    }

    public record RepeaterOption(long FrequencyHz, string Mode, string Callsign, string Place = "")
    {
        public string Label => $"{Callsign}  ·  {DvText.Mhz(FrequencyHz)}  ·  {DvText.ModeLabel(Mode)}" + (Place.Length > 0 ? "  ·  " + Place : "");
    }

    public class HeardStation : ObservableObject
    {
        private DateTime _lastHeard;
        private int _count;
        private string _talkgroup = "";
        private string _dmrId = "";

        public string Callsign { get; init; } = "";
        public string Name { get; set; } = "";
        public string Location { get; set; } = "";
        public string Source { get; set; } = "";
        public string DmrId { get => _dmrId; set => Set(ref _dmrId, value); }
        public string Talkgroup { get => _talkgroup; set => Set(ref _talkgroup, value); }
        public DateTime LastHeard { get => _lastHeard; set { Set(ref _lastHeard, value); OnPropertyChanged(nameof(LastHeardText)); } }
        public int Count { get => _count; set => Set(ref _count, value); }
        public string LastHeardText => LastHeard.ToString("dd/MM HH:mm:ss", CultureInfo.GetCultureInfo("it-IT"));

        public void RaiseAll() => OnPropertyChanged(string.Empty);
    }

    public class ScanRow : ObservableObject
    {
        public ScanRow(DvChannelScanner.ScanResultEntry e) { Apply(e); }

        public long FrequencyHz { get; private set; }
        public string Mode { get; private set; } = "";
        public string Callsign { get; private set; } = "";
        public bool Heard { get; private set; }
        public string LastEventText { get; private set; } = "";
        public string LastHeardText { get; private set; } = "";
        public string Key => $"{Mode}|{Callsign}|{FrequencyHz}";
        public string FrequencyText => DvText.Mhz(FrequencyHz);
        public string ModeText => DvText.ModeLabel(Mode);

        public void Apply(DvChannelScanner.ScanResultEntry e)
        {
            FrequencyHz = e.FrequencyHz;
            Mode = e.Mode;
            Callsign = e.Callsign;
            Heard = e.Heard;
            LastEventText = e.LastEventText ?? "";
            LastHeardText = e.LastHeardAtUtc is DateTime t
                ? t.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.GetCultureInfo("it-IT")) : "";
            OnPropertyChanged(string.Empty);
        }
    }

    public record TalkgroupRow(uint Id, string Name);

    public record SweepHitRow(long FrequencyHz, string Text, string Time)
    {
        public string FrequencyText => DvText.Mhz(FrequencyHz);
    }

    public class DvViewModel : ObservableObject, INowPlayingSource
    {
        private const int MaxCalls = 300;
        // A transmission is over when nothing (decoded line or audio) has been seen for this long.
        private static readonly TimeSpan CallIdleGap = TimeSpan.FromSeconds(3);

        private static readonly Regex SrcRegex = new(@"SRC:\s*(\d{1,9})", RegexOptions.Compiled);
        private static readonly Regex TgtRegex = new(@"TGT:\s*(\d{1,9})", RegexOptions.Compiled);
        private static readonly Regex AliasRegex = new(@"Talker Alias:\s*(.+?)\s*;?\s*$", RegexOptions.Compiled);
        // amateur-style callsign: 1-2 letters/digits, one digit, 1-3 letters (IZ2GMK, IK4UNQ, F4ABC, 9A1AA)
        private static readonly Regex CallsignRegex = new(@"^[A-Z0-9]{1,2}\d[A-Z]{1,4}$", RegexOptions.Compiled);

        private readonly ModuleManager _manager;
        private readonly DigitalVoiceEngine _engine;
        private readonly DmrUserDirectory _dmr;
        private readonly FusionRepeaterDirectory _fusion;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly DvSettingsStore _store = new();
        private readonly DvSettings _s;
        private readonly DispatcherTimer _clock;
        private readonly DispatcherTimer _retuneDebounce;
        private readonly Dictionary<string, ScanRow> _scanRows = new();
        private readonly Dictionary<string, HeardStation> _heard = new();
        private readonly Dictionary<string, DvCallRow> _openCalls = new(); // by slot
        private readonly Dictionary<(long Hz, string Cc, string Callsign), (string Id, string Callsign)> _repeaterCache = new();
        private long _lastAudioTicks; // UTC ticks of the last voice packet (written from the audio pump thread)

        private PcmAudioPlayer? _player;
        private Guid _subscription;
        private bool _running;
        private string _statusText = Res.Strings.Common_NotStarted;
        private DeviceInfo? _selectedDevice;
        private RepeaterOption? _selectedRepeater;
        private long _frequencyHz;
        private int _gainIndex;
        private string _ppmText;
        private string _repeaterSearch = "";
        private string _lastEventText = Res.Strings.Dv_WaitingForTransmission;
        private string _lastEventTime = "";
        private (uint Id, string Tg, DateTime At)? _lastSrc;
        private string _scanStatus = "";
        private string _sweepStatus = "";
        // See DabViewModel's identical fields for why: ScanStatus.StartsWith("Errore") breaks once
        // the text is localizable, so a flag tracks the error state instead of sniffing the string.
        private bool _scanHadError;
        private bool _sweepHadError;
        private string _sweepStartText, _sweepEndText, _sweepStepText;
        private string _directoryStatus = "-";
        private bool _busy;
        private (int, DateTime?, int, DateTime?, int) _savedFingerprint;
        private int _historyTicks;

        public DvViewModel(ModuleManager manager, DmrUserDirectory dmr, FusionRepeaterDirectory fusion, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.DigitalVoice;
            _dmr = dmr;
            _fusion = fusion;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _s = _store.Load();

            _frequencyHz = _s.FrequencyHz;
            if (!_s.GainMigrated)
            {
                // before 2.0 the gain was a number (0 = AGC): carry a manual value over to the new controls
                if (_s.Gain > 0) { _s.TunerAgc = false; _s.ManualGainTenthsDb = _s.Gain * 10; }
                _s.GainMigrated = true;
                _store.Save(_s);
            }
            _gainIndex = NearestGainIndex(_s.ManualGainTenthsDb);
            _selectedCountry = _s.ListCountry.Length == 0 ? AllCountriesLabel : _s.ListCountry;
            _ppmText = _s.PpmError.ToString(CultureInfo.InvariantCulture);
            _sweepStartText = _s.SweepStartMHz.ToString("0.####", CultureInfo.InvariantCulture);
            _sweepEndText = _s.SweepEndMHz.ToString("0.####", CultureInfo.InvariantCulture);
            _sweepStepText = _s.SweepStepKHz.ToString("0.###", CultureInfo.InvariantCulture);
            _running = _engine.IsRunning;

            _italianTable = DigitalRepeaterTable.All.Select(r => new RepeaterOption(r.FrequencyHz, r.Mode, r.Callsign)).ToList();
            _repeaters = _italianTable;
            _repeatersView = new ListCollectionView(_repeaters) { Filter = FilterRepeater };

            StartCommand = new RelayCommand(() => _ = StartLiveAsync(), () => !_running && !_busy);
            StopCommand = new RelayCommand(() => StopLive(), () => _running);
            ScanStartCommand = new RelayCommand(() => _ = StartScanAsync(), () => !ScanRunning && !_busy);
            ScanStopCommand = new RelayCommand(() => _manager.StopDvScan(), () => ScanRunning);
            ScanClearCommand = new RelayCommand(ClearScanResults);
            SweepStartCommand = new RelayCommand(() => _ = StartSweepAsync(), () => !SweepRunning && !_busy);
            SweepStopCommand = new RelayCommand(() => _manager.StopDvFreqScan(), () => SweepRunning);
            TuneCommand = new RelayCommand(p => { if (p is long hz) _ = TuneToAsync(hz); else if (p is ScanRow r) _ = TuneToAsync(r.FrequencyHz); else if (p is SweepHitRow h) _ = TuneToAsync(h.FrequencyHz); });
            ClearEventsCommand = new RelayCommand(() => { Calls.Clear(); _openCalls.Clear(); StopCallRecording(); });
            ClearHeardCommand = new RelayCommand(() => { _heard.Clear(); Heard.Clear(); });
            RefreshDevicesCommand = new RelayCommand(() => _ = LoadDevicesAsync());
            RefreshListsCommand = new RelayCommand(() => _ = RefreshListsAsync(), () => !_listsRefreshing);
            OpenPersonalListCommand = new RelayCommand(() =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_dmr.EnsurePersonalList()) { UseShellExecute = true }); }
                catch (Exception ex) { ListsStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message); }
            });
            OpenDatabaseCommand = new RelayCommand(() => new PersonalListsWindow(_dmr) { Owner = System.Windows.Application.Current?.MainWindow }.ShowDialog());
            ReloadPersonalListCommand = new RelayCommand(() =>
                ListsStatus = string.Format(CultureInfo.CurrentCulture, Res.Strings.Dv_PersonalLoaded, _dmr.ReloadPersonal()));
            _dmr.Refreshed += () => _dispatcher.BeginInvoke(RebuildLists);
            _fusion.Refreshed += () => _dispatcher.BeginInvoke(RebuildLists);

            _selectedRepeater = Repeaters.FirstOrDefault(r => r.FrequencyHz == _frequencyHz);

            _engine.EventReceived += OnEngineEvent;
            _engine.DmrActivity += OnDmrActivity;
            _engine.DmrSlotHeard += OnDmrSlotHeard;
            _manager.DvScanner.Tuning += OnScanTuning;
            _manager.DvScanner.ProgressChanged += OnScanProgress;
            _manager.DvScanner.RoundCompleted += OnScanRound;
            _manager.DvScanner.Finished += OnScannerFinished;
            _manager.DvScanner.Failed += OnScannerFailed;
            _manager.DvFreqScanner.Tuning += OnSweepTuning;
            _manager.DvFreqScanner.StatusChanged += OnSweepStatus;
            _manager.DvFreqScanner.ProgressChanged += OnSweepProgress;
            _manager.DvFreqScanner.RoundCompleted += OnSweepRound;
            _manager.DvFreqScanner.Finished += OnSweepFinished;
            _manager.DvFreqScanner.Failed += OnSweepFailed;

            LoadHistory();
            _savedFingerprint = HistoryFingerprint();
            if (System.Windows.Application.Current != null) System.Windows.Application.Current.Exit += (_, __) => SaveHistory();
            LoadSavedScanResults();
            _ = LoadDevicesAsync();
            NowPlaying.Register(this);
            Infrastructure.RemoteListen.Dv = this;   // the phone page drives this receiver too

            _retuneDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, __) => { _retuneDebounce!.Stop(); _ = RestartLiveAsync(); }, dispatcher);
            _retuneDebounce.Stop();
            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();
        }

        // ----- collections / commands -----
        // The list in the right-hand RIPETITORE card follows the country menu: Italy = our hand-kept digital table (with
        // DMR/Fusion/D-STAR modes) plus the RadioID directory's Italian DMR repeaters; any other country = RadioID's DMR repeaters.
        private readonly List<RepeaterOption> _italianTable;
        private List<RepeaterOption> _repeaters;
        private ListCollectionView _repeatersView;
        public IReadOnlyList<RepeaterOption> Repeaters => _repeaters;
        public ListCollectionView RepeatersView { get => _repeatersView; private set => Set(ref _repeatersView, value); }

        private void RebuildRepeaterOptions()
        {
            var country = _selectedCountry == AllCountriesLabel || _selectedCountry.Length == 0 ? null : _selectedCountry;
            var list = new List<RepeaterOption>();
            if (country == null || country.Equals("Italy", StringComparison.OrdinalIgnoreCase)) list.AddRange(_italianTable);
            var known = list.Select(r => (r.Callsign.ToUpperInvariant(), r.FrequencyHz)).ToHashSet();
            foreach (var r in _dmr.Repeaters
                         .Where(r => r.FrequencyMHz > 0 && (country == null || r.Country.Equals(country, StringComparison.OrdinalIgnoreCase)))
                         .OrderBy(r => r.Country).ThenBy(r => r.Callsign))
            {
                var hz = (long)Math.Round(r.FrequencyMHz * 1e6);
                if (!known.Add((r.Callsign.ToUpperInvariant(), hz))) continue;
                list.Add(new RepeaterOption(hz, "DMR", r.Callsign, country == null ? $"{r.City}, {r.Country}".Trim(' ', ',') : r.City));
            }
            foreach (var r in _fusion.Repeaters
                         .Where(r => country == null || r.Country.Equals(country, StringComparison.OrdinalIgnoreCase)))
            {
                if (!known.Add((r.Callsign.ToUpperInvariant(), r.FrequencyHz))) continue;
                list.Add(new RepeaterOption(r.FrequencyHz, "C4FM", r.Callsign, country == null && r.Country.Length > 0 ? $"{r.City}, {r.Country}".Trim(' ', ',') : r.City));
            }
            _repeaters = list;
            var view = new ListCollectionView(list) { Filter = FilterRepeater };
            view.MoveCurrentTo(null); // a fresh view makes its first item "current": the list box would select it and retune the receiver
            RepeatersView = view;
            OnPropertyChanged(nameof(Repeaters));
            var match = list.FirstOrDefault(r => r.FrequencyHz == _frequencyHz);
            if (!Equals(_selectedRepeater, match)) { _selectedRepeater = match; OnPropertyChanged(nameof(SelectedRepeater)); }
        }
        public ObservableCollection<DeviceInfo> Devices { get; } = new();
        public ObservableCollection<DvCallRow> Calls { get; } = new();
        public ObservableCollection<HeardStation> Heard { get; } = new();
        public ObservableCollection<ScanRow> ScanResults { get; } = new();
        public ObservableCollection<SweepHitRow> SweepHits { get; } = new();

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ScanStartCommand { get; }
        public ICommand ScanStopCommand { get; }
        public ICommand ScanClearCommand { get; }
        public ICommand RefreshListsCommand { get; }
        public ICommand OpenDatabaseCommand { get; }
        public string DatabaseLabel => SDRCrew.Web.Loc.T("Il mio database", "My database");
        public string DatabaseTooltip => SDRCrew.Web.Loc.T("Modifica in una tabella i tuoi ponti, talkgroup, nominativi DMR e le sigle TETRA", "Edit your repeaters, talkgroups, DMR callsigns and TETRA names in a table");
        public ICommand OpenPersonalListCommand { get; }
        public ICommand ReloadPersonalListCommand { get; }
        public ICommand SweepStartCommand { get; }
        public ICommand SweepStopCommand { get; }
        public ICommand TuneCommand { get; }
        public ICommand ClearEventsCommand { get; }
        public ICommand ClearHeardCommand { get; }
        public ICommand RefreshDevicesCommand { get; }

        public DvSettings Settings => _s;
        public PcmAudioPlayer? Player { get => _player; private set => Set(ref _player, value); }

        // ----- state -----
        public bool IsRunning => _running;
        public bool ScanRunning => _manager.DvScanner.IsRunning;
        public bool SweepRunning => _manager.DvFreqScanner.IsRunning;
        public bool CanEditSource => !_running && !ScanRunning && !SweepRunning;

        public string StatusLabel => _running ? Res.Strings.Dv_StatusListening
            : ScanRunning ? Res.Strings.Dv_StatusScanningRepeaters
            : SweepRunning ? Res.Strings.Dv_StatusSweeping
            : _statusText;

        public string FrequencyLabel => DvText.Mhz(_frequencyHz);
        public string LastEventText { get => _lastEventText; private set => Set(ref _lastEventText, value); }
        public string LastEventTime { get => _lastEventTime; private set => Set(ref _lastEventTime, value); }
        public string DirectoryStatus { get => _directoryStatus; private set => Set(ref _directoryStatus, value); }
        public string ScanStatus { get => _scanStatus; private set => Set(ref _scanStatus, value); }
        public string SweepStatus { get => _sweepStatus; private set => Set(ref _sweepStatus, value); }
        public int HeardScanCount => ScanResults.Count(r => r.Heard);
        public string AudioInfo => _player == null ? "—" : $"buffer {_player.BufferedMilliseconds:0} ms";

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _s.DeviceIndex = value.Index; Save(); } }
        }

        public long FrequencyHz
        {
            get => _frequencyHz;
            set
            {
                if (!Set(ref _frequencyHz, value)) return;
                OnPropertyChanged(nameof(FrequencyLabel));
                var match = Repeaters.FirstOrDefault(r => r.FrequencyHz == value);
                if (!Equals(_selectedRepeater, match)) { _selectedRepeater = match; OnPropertyChanged(nameof(SelectedRepeater)); }
            }
        }

        public RepeaterOption? SelectedRepeater
        {
            get => _selectedRepeater;
            set
            {
                if (value == null || Equals(_selectedRepeater, value)) return;
                _selectedRepeater = value;
                OnPropertyChanged();
                FrequencyHz = value.FrequencyHz;
                OnFrequencyChosen();
            }
        }

        public string RepeaterSearch
        {
            get => _repeaterSearch;
            set { if (Set(ref _repeaterSearch, value ?? "")) RepeatersView.Refresh(); }
        }

        public bool TunerAgc
        {
            get => _s.TunerAgc;
            set { if (_s.TunerAgc == value) return; _s.TunerAgc = value; OnPropertyChanged(); OnPropertyChanged(nameof(GainEnabled)); Save(); }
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
                Save();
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

        // dsd-neo's own scale: 0 = tuner AGC, 1-49 = manual dB
        private int EffectiveGain() => _s.TunerAgc ? 0 : Math.Clamp((int)Math.Round(_s.ManualGainTenthsDb / 10.0), 1, 49);

        public string PpmText
        {
            get => _ppmText;
            set { if (Set(ref _ppmText, value ?? "") && int.TryParse(_ppmText.Trim(), out var p)) { _s.PpmError = p; Save(); } }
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

        // ----- plain FM listening of the channel: what the Panadapter in NFM would play (the buzz of a digital signal, or silence) -----
        private bool _monitorFm; private PcmAudioPlayer? _monPlayer; private Guid _monSub;
        public bool MonitorFm
        {
            get => _monitorFm;
            set { if (!Set(ref _monitorFm, value)) return; if (value) StartMonitor(); else StopMonitor(); }
        }
        public string MonitorText => Loc.T("📻 Ascolta il canale (FM, come il Panadapter)", "📻 Listen to the channel (FM, like the Panadapter)");
        public string MonitorTip => Loc.T("Accende e spegne l'audio FM semplice della frequenza, quello che sentiresti nel Panadapter in NFM: se c'è una trasmissione digitale si sente il suo rumore, altrimenti il fruscio del canale libero. L'audio decodificato della voce digitale resta separato.",
                                         "Turns the plain FM audio of the frequency on and off, what you would hear in the Panadapter in NFM: a digital transmission is heard as its noise, an empty channel as hiss. The decoded digital voice stays separate.");

        private void StartMonitor()
        {
            StopMonitor(keepFlag: true);
            if (!_running) return;                      // starts with the session
            _monPlayer = new PcmAudioPlayer(DigitalVoiceEngine.SampleRateHz, DigitalVoiceEngine.Channels, prebufferMs: 160) { Volume = _s.VolumePercent / 100f, Muted = _s.Muted };
            var (id, reader) = _engine.SubscribeMonitor();
            _monSub = id;
            var player = _monPlayer;
            _ = Task.Run(async () => { try { await foreach (var chunk in reader.ReadAllAsync()) player.Write(chunk, chunk.Length); } catch { /* closed */ } });
        }

        private void StopMonitor(bool keepFlag = false)
        {
            if (_monSub != Guid.Empty) { _engine.UnsubscribeMonitor(_monSub); _monSub = Guid.Empty; }
            var p = _monPlayer; _monPlayer = null; p?.Dispose();
            if (!keepFlag && _monitorFm) { _monitorFm = false; OnPropertyChanged(nameof(MonitorFm)); }
        }

        // ----- per-call recording and activity log (the request of an English-speaking user: identifiers in the file name, a .txt of who was heard) -----
        private readonly AudioRecorder _callRec = new();
        public static RecordingFormat[] RecordFormats => SDRCrew.Desktop.Views.HiFi.HiFiViewModel.RecordingFormats;
        public bool RecordCalls { get => _s.RecordCalls; set { if (_s.RecordCalls == value) return; _s.RecordCalls = value; OnPropertyChanged(); if (!value) _callRec.Stop(); else _recordedCall = null; Save(); SyncCallRecording(); } }
        public RecordingFormat RecordFormat { get => (RecordingFormat)Math.Clamp(_s.RecordFormat, 0, 2); set { _s.RecordFormat = (int)value; OnPropertyChanged(); Save(); } }
        public bool LogActivity { get => _s.LogActivity; set { if (_s.LogActivity == value) return; _s.LogActivity = value; OnPropertyChanged(); Save(); } }
        public bool Trunking { get => _s.Trunking; set { if (_s.Trunking == value) return; _s.Trunking = value; _engine.TrunkingEnabled = value; OnPropertyChanged(); Save(); } }
        public string DmrChannelMap { get => _s.DmrChannelMap; set { value ??= ""; if (_s.DmrChannelMap == value) return; _s.DmrChannelMap = value; _engine.DmrChannelMap = value; OnPropertyChanged(); Save(); } }
        public string TrunkTalkgroups { get => _s.TrunkTalkgroups; set { value ??= ""; if (_s.TrunkTalkgroups == value) return; _s.TrunkTalkgroups = value; _engine.TrunkTalkgroups = value; OnPropertyChanged(); Save(); } }

        // ----- DMR time slot -----
        public static string[] DmrSlots { get; } = { "Auto", "Slot 1", "Slot 2" };
        public string DmrSlotLabel => SDRCrew.Web.Loc.T("Slot DMR da ascoltare", "DMR slot to listen to");
        public string DmrSlotTip => SDRCrew.Web.Loc.T("Un ripetitore DMR porta due conversazioni insieme. Auto: si ascolta chi parla per primo. Slot 1 o 2: solo quello. Con segnali deboli il numero dello slot a volte è letto male e può mancare un pezzo di audio.",
                                                    "A DMR repeater carries two conversations at once. Auto: you hear whoever talks first. Slot 1 or 2: only that one. On weak signals the slot number is sometimes misread and a bit of audio can be lost.");
        // not saved: every start is automatic again, so a forgotten choice never leaves the receiver silent
        public int DmrSlotIndex
        {
            get => _engine.DmrSlotChoice;
            set { if (value < 0 || value == _engine.DmrSlotChoice) return; _engine.DmrSlotChoice = value; _heardSlot = 0; OnPropertyChanged(); SyncCallRecording(); }
        }
        private int _heardSlot; private DvCallRow? _recordedCall;

        private void OnDmrSlotHeard(int slot) => _dispatcher.BeginInvoke(() => { _heardSlot = slot; SyncCallRecording(); });

        /// <summary>The recording follows the slot being heard: a call on the other slot must not take over the file.</summary>
        private void SyncCallRecording()
        {
            var choice = _engine.DmrSlotChoice;
            var slot = choice != 0 ? choice : _heardSlot;
            DvCallRow? target = null;
            if (slot != 0) _openCalls.TryGetValue(slot.ToString(CultureInfo.InvariantCulture), out target);
            if (target == null && choice == 0)
                target = _recordedCall != null && _openCalls.ContainsValue(_recordedCall) ? _recordedCall : _openCalls.Values.FirstOrDefault();
            if (target == _recordedCall) return;
            if (target == null) StopCallRecording(); else BeginCallRecording(target);
        }

        private void StopCallRecording() { _callRec.Stop(); _recordedCall = null; }

        private void BeginCallRecording(DvCallRow row)
        {
            _recordedCall = row;
            if (!_s.RecordCalls || _player == null) return;
            try { _callRec.Stop(); _callRec.Start(_player, "DMR", RecordFormat, CallLog.DmrBase(row.Start, row.TgId, row.OperatorIdText, row.ColorCode, row.Slot, row.Callsign)); }
            catch (Exception ex) { AppLog.Write("DV", "registrazione chiamata: " + ex.Message); }
        }

        /// <summary>A call is over (already out of the open list): its line goes to the day's log, and the recording stops when no other call is open.</summary>
        private void CallEnded(DvCallRow row, bool followRecording = true)
        {
            if (_s.LogActivity)
                CallLog.AppendActivity(AudioRecorder.RecordingsFolder, "DMR", row.Start, "time	TG	TG name	RID	callsign	name	CC	slot	repeater	duration",
                    CallLog.ActivityLine(row.Start, (row.LastActivity - row.Start).TotalSeconds, row.TgId, row.TgName, row.OperatorIdText, row.Callsign, row.Name, row.ColorCode, row.Slot, row.RepeaterCallsign));
            if (followRecording) SyncCallRecording();
        }

        public bool Muted
        {
            get => _s.Muted;
            set { if (_s.Muted != value) { _s.Muted = value; OnPropertyChanged(); if (_player != null) _player.Muted = value; Save(); } }
        }

        public string SweepStartText { get => _sweepStartText; set => Set(ref _sweepStartText, value ?? ""); }
        public string SweepEndText { get => _sweepEndText; set => Set(ref _sweepEndText, value ?? ""); }
        public string SweepStepText { get => _sweepStepText; set => Set(ref _sweepStepText, value ?? ""); }

        // ----- Hi-Fi tab -----
        public DateTime PlayingSince { get; private set; }
        public bool IsPlaying => _running && _player != null;
        public void StopPlayback() => StopLive();
        public bool? SquelchGate => null;
        public NowPlayingInfo Describe()
        {
            var r = _selectedRepeater;
            return new NowPlayingInfo(r?.Label ?? Res.Strings.Dv_ManualFrequency, _lastEventText,
                string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_SourceLabel, Res.Strings.Dv_Title), r != null ? DvText.ModeLabel(r.Mode) : "–", DvText.Mhz(_frequencyHz), "DV", null, true, null);
        }

        // ----- VFO / repeater selection -----
        // MEMORIE card (group "DIG"): recalling retunes like typing the frequency, restarting the session if listening
        public void SetFrequencyFromMemory(long hz) { FrequencyHz = hz; OnVfoChanged(); }
        public string? CurrentRepeaterCallsign => Repeaters.FirstOrDefault(r => r.FrequencyHz == _frequencyHz)?.Callsign;

        public void OnVfoChanged()
        {
            _s.FrequencyHz = _frequencyHz;
            Save();
            OnFrequencyChosen();
        }

        // dsd-neo has no live retune: a change while listening restarts the session (debounced, so several
        // quick steps cost one restart).
        private void OnFrequencyChosen()
        {
            _s.FrequencyHz = _frequencyHz;
            Save();
            if (!_running) return;
            _retuneDebounce.Stop();
            _retuneDebounce.Start();
        }

        private bool FilterRepeater(object o)
        {
            var r = (RepeaterOption)o;
            var q = _repeaterSearch.Trim();
            if (q.Length == 0) return true;
            return r.Callsign.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || r.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || DvText.ModeLabel(r.Mode).Contains(q, StringComparison.OrdinalIgnoreCase);
        }

        // The scans use the same gain and ppm as live listening (the fields of the tab), so a repeater is judged with the
        // settings you would listen with. An empty or invalid field falls back to the defaults (auto gain, 0 ppm).
        private (int Gain, int Ppm) ScanTuning()
        {
            var gain = EffectiveGain();
            var ppm = int.TryParse(_ppmText.Trim(), out var p) ? p : 0;
            return (gain, ppm);
        }

        // ----- live listening -----
        private async Task StartLiveAsync()
        {
            if (_running || _busy) return;
            _busy = true;
            RaiseState();
            try
            {
                if (ScanRunning) { _manager.StopDvScan(); await Task.Delay(1500); }
                if (SweepRunning) { _manager.StopDvFreqScan(); await Task.Delay(1500); }

                await LoadDevicesAsync();   // fresh receiver list (only refilled on status changes: a swapped dongle left the old index)
                var device = _selectedDevice?.Index ?? _s.DeviceIndex;
                int.TryParse(_ppmText.Trim(), out var ppm);
                _engine.TrunkingEnabled = _s.Trunking; _engine.TrunkTalkgroups = _s.TrunkTalkgroups; _engine.DmrChannelMap = _s.DmrChannelMap;
                await _manager.StartDigitalVoiceAsync(device, _frequencyHz, EffectiveGain(), ppm);

                if (_player == null)
                    Player = new PcmAudioPlayer(DigitalVoiceEngine.SampleRateHz, DigitalVoiceEngine.Channels, prebufferMs: 400)
                    {
                        Volume = _s.VolumePercent / 100f, Muted = _s.Muted,
                    };
                var (id, reader) = _engine.Subscribe();
                _subscription = id;
                _ = Task.Run(() => PumpAsync(reader));
                if (_monitorFm) StartMonitor();

                _running = true;
                PlayingSince = DateTime.UtcNow;
                LastEventText = Res.Strings.Dv_WaitingForTransmission;
                LastEventTime = "";
            }
            catch (Exception ex)
            {
                _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message);
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Dv_StartupErrorDialog, ex.Message), Res.Strings.Dv_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                try { _manager.StopDigitalVoice(); } catch { }
            }
            finally { _busy = false; }
            RaiseState();
            _ = LoadDevicesAsync();
        }

        private void StopLive(bool keepPlayer = false)
        {
            try { _manager.StopDigitalVoice(); } catch { }
            _engine.Unsubscribe(_subscription);
            StopCallRecording(); _heardSlot = 0;
            foreach (var kv in _openCalls.ToList()) { kv.Value.Close(); _openCalls.Remove(kv.Key); CallEnded(kv.Value, followRecording: false); }
            StopMonitor(keepFlag: true);
            if (!keepPlayer) DisposePlayer();
            _running = false;
            _statusText = Res.Strings.Common_Stopped;
            RaiseState();
            _ = LoadDevicesAsync();
        }

        private async Task RestartLiveAsync()
        {
            if (!_running) return;
            StopLive(keepPlayer: true);
            await Task.Delay(500);
            await StartLiveAsync();
        }

        private async Task TuneToAsync(long frequencyHz)
        {
            if (_busy) return;
            if (ScanRunning) { _manager.StopDvScan(); await Task.Delay(1500); }
            if (SweepRunning) { _manager.StopDvFreqScan(); await Task.Delay(1500); }
            if (_running) { StopLive(keepPlayer: true); await Task.Delay(500); }
            FrequencyHz = frequencyHz;
            _s.FrequencyHz = frequencyHz;
            Save();
            await StartLiveAsync();
        }

        // 16-bit PCM: a packet counts as voice when it is clearly louder than the vocoder's idle silence.
        private static bool HasVoice(byte[] chunk)
        {
            for (var i = 0; i + 1 < chunk.Length; i += 2)
                if (Math.Abs((int)(short)(chunk[i] | (chunk[i + 1] << 8))) > 300) return true;
            return false;
        }

        private async Task PumpAsync(ChannelReader<byte[]> reader)
        {
            try
            {
                await foreach (var chunk in reader.ReadAllAsync())
                {
                    _player?.Write(chunk, chunk.Length);
                    if (HasVoice(chunk)) System.Threading.Volatile.Write(ref _lastAudioTicks, DateTime.UtcNow.Ticks);
                }
            }
            catch { /* stream closed */ }
        }

        private void DisposePlayer()
        {
            var p = _player;
            Player = null;
            p?.Dispose();
        }

        // ----- DMR lists: talkgroups and repeaters (ponti) with their IDs -----
        private const int MaxListRows = 1500;
        private string _listFilter = "";
        private string _selectedCountry = "";
        private int _countriesBuilt = -1;
        private bool _listsRefreshing;
        private string _listsStatus = "";
        private int _shownTalkgroups = -1, _shownRepeaters = -1;
        private IReadOnlyList<TalkgroupRow> _talkgroupRows = Array.Empty<TalkgroupRow>();
        private IReadOnlyList<DmrRepeaterInfo> _repeaterRows = Array.Empty<DmrRepeaterInfo>();
        private string _listCounts = "";

        public IReadOnlyList<TalkgroupRow> TalkgroupRows { get => _talkgroupRows; private set => Set(ref _talkgroupRows, value); }
        public IReadOnlyList<DmrRepeaterInfo> RepeaterRows { get => _repeaterRows; private set => Set(ref _repeaterRows, value); }
        public string ListCounts { get => _listCounts; private set => Set(ref _listCounts, value); }
        public string ListsStatus { get => _listsStatus; private set => Set(ref _listsStatus, value); }
        public string ListFilter { get => _listFilter; set { if (Set(ref _listFilter, value)) RebuildLists(); } }
        public static string AllCountriesLabel => Res.Strings.Dv_AllCountries;
        public ObservableCollection<string> Countries { get; } = new();
        public string SelectedCountry
        {
            get => _selectedCountry;
            set
            {
                if (string.IsNullOrEmpty(value) || !Set(ref _selectedCountry, value)) return;
                _s.ListCountry = value == AllCountriesLabel ? "" : value;
                Save();
                RebuildLists();
            }
        }

        // The country list comes from the repeater directory, which can be (re)loaded after the tab is built.
        private void SyncCountries()
        {
            var names = _dmr.Repeaters.Select(r => r.Country).Concat(_fusion.Repeaters.Select(r => r.Country)).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.CurrentCultureIgnoreCase).ToList();
            if (names.Count == _countriesBuilt) return;
            _countriesBuilt = names.Count;
            var wanted = _selectedCountry;
            Countries.Clear();
            Countries.Add(AllCountriesLabel);
            foreach (var n in names) Countries.Add(n);
            if (wanted != AllCountriesLabel && !Countries.Contains(wanted)) wanted = AllCountriesLabel;
            _selectedCountry = wanted;
            OnPropertyChanged(nameof(SelectedCountry));
        }
        public bool ListsRefreshing => _listsRefreshing;

        private async Task RefreshListsAsync()
        {
            _listsRefreshing = true;
            OnPropertyChanged(nameof(ListsRefreshing));
            ListsStatus = Res.Strings.Dv_ListsDownloading;
            int repBefore = _dmr.RepeaterCount, tgBefore = _dmr.TalkgroupCount, usersBefore = _dmr.Count;
            var failed = false;
            try
            {
                ListsStatus = await _dmr.RefreshAllAsync();
                try { ListsStatus += " " + string.Format(CultureInfo.InvariantCulture, Loc.T("Ponti C4FM {0}.", "C4FM repeaters {0}."), await _fusion.RefreshAsync()); }
                catch (Exception fx) { ListsStatus += " " + Loc.T("Ponti C4FM: errore (", "C4FM repeaters: error (") + fx.Message + ")."; }
            }
            catch (Exception ex) { failed = true; ListsStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message); }
            finally
            {
                _listsRefreshing = false;
                OnPropertyChanged(nameof(ListsRefreshing));
                RebuildLists();
            }
            ShowRefreshResult(failed, _dmr.RepeaterCount - repBefore, _dmr.TalkgroupCount - tgBefore, _dmr.Count - usersBefore);
        }

        // The difference the update made: "Added 10 repeaters, 5 talkgroups, 143 users" (a negative number says removed)
        private void ShowRefreshResult(bool failed, int repeaters, int talkgroups, int users)
        {
            var it = CultureInfo.GetCultureInfo(Loc.T("it-IT", "en-US"));
            string Part(int n, string oneIt, string manyIt, string oneEn, string manyEn)
            {
                var abs = Math.Abs(n).ToString("N0", it);
                var noun = Loc.T(Math.Abs(n) == 1 ? oneIt : manyIt, Math.Abs(n) == 1 ? oneEn : manyEn);
                return n >= 0 ? Loc.T($"Aggiunti {abs} {noun}", $"Added {abs} {noun}") : Loc.T($"Rimossi {abs} {noun}", $"Removed {abs} {noun}");
            }
            var lines = new[]
            {
                Part(repeaters, "ponte", "ponti", "repeater", "repeaters"),
                Part(talkgroups, "talkgroup", "talkgroup", "talkgroup", "talkgroups"),
                Part(users, "utente", "utenti", "user", "users"),
            };
            var totals = Loc.T($"Ora in elenco: {_dmr.RepeaterCount.ToString("N0", it)} ponti, {_dmr.TalkgroupCount.ToString("N0", it)} talkgroup, {_dmr.Count.ToString("N0", it)} utenti.",
                               $"Now in the lists: {_dmr.RepeaterCount.ToString("N0", it)} repeaters, {_dmr.TalkgroupCount.ToString("N0", it)} talkgroups, {_dmr.Count.ToString("N0", it)} users.");
            var none = repeaters == 0 && talkgroups == 0 && users == 0;
            var text = failed || none && ListsStatus.Length > 0 && ListsStatus.Contains("rror", StringComparison.OrdinalIgnoreCase)
                ? ListsStatus
                : (none ? Loc.T("Gli elenchi erano già aggiornati: nessuna differenza.", "The lists were already up to date: no difference.") : string.Join(Environment.NewLine, lines)) + Environment.NewLine + Environment.NewLine + totals;
            AppMessageBox.Show(Application.Current?.MainWindow, text, Loc.T("Elenchi DMR aggiornati", "DMR lists updated"), MessageBoxButton.OK, failed ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }

        private void RebuildLists()
        {
            SyncCountries();
            RebuildRepeaterOptions();
            var country = _selectedCountry == AllCountriesLabel || _selectedCountry.Length == 0 ? null : _selectedCountry;
            var q = _listFilter.Trim();
            bool Has(string s) => s.Contains(q, StringComparison.OrdinalIgnoreCase);

            var tgAll = _dmr.Talkgroups.OrderBy(t => t.Key)
                .Where(t => q.Length == 0 || t.Key.ToString(CultureInfo.InvariantCulture).StartsWith(q) || Has(t.Value)).ToList();
            var rpAll = _dmr.Repeaters
                .Where(r => country == null || r.Country.Equals(country, StringComparison.OrdinalIgnoreCase))
                .Where(r => q.Length == 0 || Has(r.Callsign) || Has(r.City) || Has(r.State) || Has(r.Country) || Has(r.Network)
                            || r.Id.ToString(CultureInfo.InvariantCulture).StartsWith(q)
                            || r.FrequencyMHz.ToString("F4", CultureInfo.InvariantCulture).StartsWith(q))
                .Concat(_fusion.Repeaters
                    .Where(r => country == null || r.Country.Equals(country, StringComparison.OrdinalIgnoreCase))
                    .Select(r => new DmrRepeaterInfo(uint.TryParse(r.Node, out var nodeId) ? nodeId : 0, r.Callsign, r.FrequencyHz / 1e6, r.OffsetHz / 1e6, 0, r.City, "", r.Country, r.Network.Length > 0 ? "C4FM · " + r.Network : "C4FM", ""))
                    .Where(r => q.Length == 0 || Has(r.Callsign) || Has(r.City) || Has(r.Country) || Has(r.Network)
                                || r.FrequencyMHz.ToString("F4", CultureInfo.InvariantCulture).StartsWith(q)))
                .OrderBy(r => r.Country).ThenBy(r => r.Callsign).ToList();

            TalkgroupRows = tgAll.Take(MaxListRows).Select(t => new TalkgroupRow(t.Key, t.Value)).ToList();
            RepeaterRows = rpAll.Take(MaxListRows).ToList();
            _shownTalkgroups = _dmr.TalkgroupCount;
            _shownRepeaters = _dmr.RepeaterCount + _fusion.Count;
            var it = CultureInfo.GetCultureInfo("it-IT");
            ListCounts = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dv_ListCountsTalkgroups, tgAll.Count.ToString("N0", it), _dmr.TalkgroupCount.ToString("N0", it))
                         + (tgAll.Count > MaxListRows ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Dv_ListCountsShown, MaxListRows) : "")
                         + string.Format(CultureInfo.InvariantCulture, Res.Strings.Dv_ListCountsRepeaters, rpAll.Count.ToString("N0", it), _dmr.RepeaterCount.ToString("N0", it))
                         + (rpAll.Count > MaxListRows ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Dv_ListCountsShownNarrow, MaxListRows) : "")
                         + (_fusion.Count > 0 ? Environment.NewLine + string.Format(CultureInfo.InvariantCulture,
                             Loc.T("Ponti C4FM (Fusion): {0} in elenco. Fonte: {1}.", "C4FM (Fusion) repeaters: {0} listed. Source: {1}."),
                             _fusion.Count.ToString("N0", it), FusionRepeaterDirectory.Credit) : "");
        }

        // ----- decoded events -----
        // Only real transmissions reach the table: dsd-neo's own housekeeping lines (start-up banner, "IP ID" data-network
        // frames, idle "TGT: 0; SRC: 0" frames) are dropped. Events of other modes (D-STAR, Fusion, ...) have no call
        // structure to tabulate, so they only update the "ultima trasmissione" card.
        private void OnEngineEvent(string timestamp, string text) =>
            _dispatcher.BeginInvoke(() =>
            {
                if (DigitalVoiceEngine.StartupBannerTexts.Contains(text) || text.StartsWith("IP ID:", StringComparison.Ordinal)) return;
                TrackStation(text);

                if (DvCallParser.TryParse(text, out var call)) { TrackCall(call, timestamp); return; }
                if (AliasRegex.IsMatch(text)) { ApplyAliasToCurrentCall(text); return; }
                // "DMR slot ..." lines are what a data call or the voice call itself carries (text message, position): they are shown; the other DMR lines are idle or technical
                if (text.StartsWith("DMR", StringComparison.Ordinal) && !text.StartsWith("DMR slot ", StringComparison.Ordinal)) return;

                LastEventText = text;
                LastEventTime = timestamp;
            });

        // The decoder reports the call about every 170 ms while it lasts: that keeps the duration true to the air time.
        private void OnDmrActivity(int slot, uint tgt, uint src) =>
            _dispatcher.BeginInvoke(() =>
            {
                if (_openCalls.TryGetValue(slot.ToString(CultureInfo.InvariantCulture), out var open) && open.OperatorId == src
                    && open.TgId == tgt.ToString(CultureInfo.InvariantCulture)) open.Touch(DateTime.Now);
            });

        private void TrackCall(DvCallParser.ParsedCall call, string timestamp)
        {
            var now = DateTime.Now;
            var tgId = call.TargetId.ToString(CultureInfo.InvariantCulture);

            // same station, same talkgroup, still within the idle gap: the same transmission, decoded again
            if (_openCalls.TryGetValue(call.Slot, out var open))
            {
                if (open.OperatorId == call.SourceId && open.TgId == tgId && now - open.LastActivity <= CallIdleGap)
                {
                    open.Touch(now);
                    return;
                }
                open.Close();
                _openCalls.Remove(call.Slot);
                CallEnded(open, followRecording: false);      // the new call below takes over
            }

            _dmr.TryLookup(call.SourceId, out var info);
            var (repeaterId, repeaterCallsign) = ResolveRepeater(call.ColorCode);
            var tgName = _dmr.TryLookupTalkgroup(call.TargetId, out var tn) ? tn?.Trim() ?? "" : "";
            var row = new DvCallRow(now)
            {
                RepeaterId = repeaterId,
                RepeaterCallsign = repeaterCallsign,
                Slot = call.Slot,
                ColorCode = call.ColorCode,
                TgId = tgId,
                TgName = tgName,
                OperatorId = call.SourceId,
                Callsign = info.Callsign ?? "",
                Name = $"{info.FirstName} {info.LastName}".Trim(),
                City = string.IsNullOrEmpty(info.Country) || info.Country.Equals("Italy", StringComparison.OrdinalIgnoreCase)
                    ? info.City ?? "" : $"{info.City}, {info.Country}".Trim(' ', ','),
            };
            _openCalls[call.Slot] = row;
            Calls.Insert(0, row);
            while (Calls.Count > MaxCalls) Calls.RemoveAt(Calls.Count - 1);
            SyncCallRecording();

            var who = row.Callsign.Length > 0 ? row.Callsign : $"ID {row.OperatorIdText}";
            LastEventText = string.Join(" · ", new[] { who, row.Name, row.City }.Where(s => s.Length > 0))
                            + $"   —   TG {tgId}{(tgName.Length > 0 ? " " + tgName : "")}"
                            + (call.Slot.Length > 0 ? $"  ·  Slot {call.Slot}" : "");
            LastEventTime = timestamp;
        }

        // "Talker Alias: IZ2GMK  ALL" arrives just after the call line: it names the operator when the RadioID directory
        // does not know the ID.
        private void ApplyAliasToCurrentCall(string text)
        {
            var alias = AliasRegex.Match(text).Groups[1].Value.Trim();
            var token = alias.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToUpperInvariant() ?? "";
            if (!CallsignRegex.IsMatch(token)) return;
            var current = _openCalls.Values.OrderByDescending(c => c.LastActivity).FirstOrDefault();
            if (current != null && current.Callsign.Length == 0) current.Callsign = token;
        }

        // The repeater being listened to: its callsign comes from the local repeater table (by frequency), its ID from
        // RadioID.net's repeater list, matching the same frequency (downlink) and - to tell apart several repeaters on one
        // frequency - the callsign or, failing that, the colour code of the call.
        private (string Id, string Callsign) ResolveRepeater(string colorCode)
        {
            var hz = _engine.IsRunning && _engine.FrequencyHz > 0 ? _engine.FrequencyHz : _frequencyHz;
            var listed = Repeaters.FirstOrDefault(r => r.FrequencyHz == hz && r.Mode == "DMR")
                         ?? Repeaters.FirstOrDefault(r => r.FrequencyHz == hz);
            var listedCallsign = listed?.Callsign ?? "";
            var key = (hz, colorCode, listedCallsign);
            if (_repeaterCache.TryGetValue(key, out var cached) && _dmr.RepeaterCount > 0) return cached;

            var mhz = hz / 1e6;
            var near = _dmr.Repeaters.Where(r => Math.Abs(r.FrequencyMHz - mhz) < 0.0065).ToList();
            DmrRepeaterInfo? pick = null;
            if (listedCallsign.Length > 0)
                pick = near.FirstOrDefault(r => r.Callsign.Equals(listedCallsign, StringComparison.OrdinalIgnoreCase));
            else
            {
                var withCc = near.Where(r => r.ColorCode.ToString(CultureInfo.InvariantCulture) == colorCode).ToList();
                if (withCc.Count == 1) pick = withCc[0];
                else if (withCc.Count == 0 && near.Count == 1) pick = near[0];
            }
            var result = pick is { } p ? (p.Id.ToString(CultureInfo.InvariantCulture), p.Callsign) : ("", listedCallsign);
            if (_dmr.RepeaterCount > 0) _repeaterCache[key] = result; // not cached while the directory is still loading
            return result;
        }

        // Called every 500 ms: voice activity extends the live call, and a call with nothing seen for CallIdleGap ends.
        private void UpdateCalls()
        {
            if (_openCalls.Count == 0) return;
            var now = DateTime.Now;
            var ticks = System.Threading.Volatile.Read(ref _lastAudioTicks);
            if (ticks > 0)
            {
                var audioAt = new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();
                var newest = _openCalls.Values.OrderByDescending(c => c.LastActivity).First();
                if (now - audioAt < TimeSpan.FromSeconds(1.5) && now - newest.LastActivity <= CallIdleGap) newest.Touch(audioAt);
            }
            foreach (var kv in _openCalls.ToList())
            {
                if (now - kv.Value.LastActivity <= CallIdleGap) continue;
                kv.Value.Close();
                _openCalls.Remove(kv.Key);
                CallEnded(kv.Value);
            }
        }

        // Builds the "nominativi uditi" list from the decoder's lines: the source radio ID resolved through
        // the RadioID.net directory, and the DMR "Talker Alias" (what the operator's radio transmits as name).
        private void TrackStation(string text)
        {
            var srcMatch = SrcRegex.Match(text);
            if (srcMatch.Success && uint.TryParse(srcMatch.Groups[1].Value, out var id) && id != 0)
            {
                var tg = TgtRegex.Match(text) is { Success: true } t ? t.Groups[1].Value.TrimStart('0') : "";
                _lastSrc = (id, tg.Length == 0 ? "0" : tg, DateTime.Now);
                if (_dmr.TryLookup(id, out var info) && !string.IsNullOrEmpty(info.Callsign))
                {
                    var name = $"{info.FirstName} {info.LastName}".Trim();
                    var location = string.Join(", ", new[] { info.City, info.Country }.Where(s => !string.IsNullOrEmpty(s)));
                    Register(info.Callsign, name, location, "RadioID", id.ToString(CultureInfo.InvariantCulture), tg);
                }
            }

            var aliasMatch = AliasRegex.Match(text);
            if (aliasMatch.Success)
            {
                var alias = aliasMatch.Groups[1].Value.Trim();
                var token = alias.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToUpperInvariant() ?? "";
                if (CallsignRegex.IsMatch(token))
                {
                    var recent = _lastSrc is { } l && (DateTime.Now - l.At).TotalSeconds < 15 ? l : ((uint, string, DateTime)?)null;
                    Register(token, "", "", "Talker alias",
                        recent?.Item1.ToString(CultureInfo.InvariantCulture) ?? "", recent?.Item2 ?? "");
                }
            }
        }

        private void Register(string callsign, string name, string location, string source, string dmrId, string tg)
        {
            callsign = callsign.Trim().ToUpperInvariant();
            if (!_heard.TryGetValue(callsign, out var st))
            {
                st = new HeardStation { Callsign = callsign, Name = name, Location = location, Source = source };
                _heard[callsign] = st;
                Heard.Insert(0, st);
            }
            else
            {
                if (name.Length > 0) st.Name = name;
                if (location.Length > 0) st.Location = location;
                if (source == "RadioID") st.Source = source;
                Heard.Move(Heard.IndexOf(st), 0);
            }
            if (dmrId.Length > 0) st.DmrId = dmrId;
            if (tg.Length > 0) st.Talkgroup = tg;
            st.LastHeard = DateTime.Now;
            st.Count++;
            st.RaiseAll();
        }

        // ----- history that survives closing the program (dv_history.json) -----
        private (int, DateTime?, int, DateTime?, int) HistoryFingerprint() =>
            (Calls.Count, Calls.FirstOrDefault()?.LastActivity, Heard.Count, Heard.FirstOrDefault()?.LastHeard, Heard.FirstOrDefault()?.Count ?? 0);

        private void LoadHistory()
        {
            var h = DvHistoryStore.Load();
            foreach (var c in h.Calls.Take(MaxCalls))
            {
                var row = new DvCallRow(c.Start)
                {
                    RepeaterId = c.RepeaterId, RepeaterCallsign = c.RepeaterCallsign, Slot = c.Slot, ColorCode = c.ColorCode,
                    TgId = c.TgId, TgName = c.TgName, OperatorId = c.OperatorId,
                    Callsign = c.Callsign, Name = c.Name, City = c.City,
                };
                row.Touch(c.LastActivity);
                row.Close();
                Calls.Add(row);
            }
            foreach (var d in h.Heard)
            {
                if (d.Callsign.Length == 0 || _heard.ContainsKey(d.Callsign)) continue;
                var st = new HeardStation
                {
                    Callsign = d.Callsign, Name = d.Name, Location = d.Location, Source = d.Source,
                    DmrId = d.DmrId, Talkgroup = d.Talkgroup, LastHeard = d.LastHeard, Count = d.Count,
                };
                _heard[d.Callsign] = st;
                Heard.Add(st);
            }
        }

        private void SaveHistory()
        {
            var h = new DvHistory();
            foreach (var c in Calls)
                h.Calls.Add(new DvCallDto
                {
                    Start = c.Start, LastActivity = c.LastActivity, RepeaterId = c.RepeaterId, RepeaterCallsign = c.RepeaterCallsign,
                    Slot = c.Slot, ColorCode = c.ColorCode, TgId = c.TgId, TgName = c.TgName, OperatorId = c.OperatorId,
                    Callsign = c.Callsign, Name = c.Name, City = c.City,
                });
            foreach (var d in Heard.Take(2000))
                h.Heard.Add(new DvHeardDto
                {
                    Callsign = d.Callsign, Name = d.Name, Location = d.Location, Source = d.Source,
                    DmrId = d.DmrId, Talkgroup = d.Talkgroup, LastHeard = d.LastHeard, Count = d.Count,
                });
            DvHistoryStore.Save(h);
            _savedFingerprint = HistoryFingerprint();
        }

        // ----- repeater directory scan -----
        private async Task StartScanAsync()
        {
            if (_busy) return;
            _busy = true;
            RaiseState();
            try
            {
                if (_running) { StopLive(); await Task.Delay(1500); }
                if (SweepRunning) { _manager.StopDvFreqScan(); await Task.Delay(1500); }
                var (scanGain, scanPpm) = ScanTuning();
                _manager.StartDvScan(_selectedDevice?.Index ?? _s.DeviceIndex, scanGain, scanPpm);
                _scanHadError = false;
                ScanStatus = Res.Strings.Dv_ScanInProgress;
            }
            catch (Exception ex)
            {
                _scanHadError = true;
                ScanStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message);
            }
            finally { _busy = false; }
            RaiseState();
        }

        private void ClearScanResults()
        {
            _manager.DvScanner.ClearResults();
            ScanResults.Clear();
            _scanRows.Clear();
            OnPropertyChanged(nameof(HeardScanCount));
            ScanStatus = Res.Strings.Dab_ResultsCleared;
        }

        private void LoadSavedScanResults()
        {
            foreach (var e in _manager.DvScanner.GetSavedResultList()) UpsertScanRow(e);
            if (ScanResults.Count > 0)
                ScanStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dv_LastScanSaved, HeardScanCount);
        }

        private void UpsertScanRow(DvChannelScanner.ScanResultEntry e)
        {
            var key = $"{e.Mode}|{e.Callsign}|{e.FrequencyHz}";
            if (_scanRows.TryGetValue(key, out var row))
            {
                row.Apply(e);
                if (e.Heard) ScanResults.Move(ScanResults.IndexOf(row), 0);
            }
            else
            {
                row = new ScanRow(e);
                _scanRows[key] = row;
                // heard first, then by frequency - the same order the scanner persists them in
                var index = 0;
                while (index < ScanResults.Count &&
                       (ScanResults[index].Heard && !e.Heard || ScanResults[index].Heard == e.Heard && ScanResults[index].FrequencyHz <= e.FrequencyHz)) index++;
                ScanResults.Insert(index, row);
            }
            OnPropertyChanged(nameof(HeardScanCount));
        }

        private void OnScanTuning(long freq, string mode, string callsign) =>
            _dispatcher.BeginInvoke(() =>
                ScanStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dv_ScanVerifying, callsign, DvText.Mhz(freq), DvText.ModeLabel(mode), HeardScanCount));

        private void OnScanProgress(DvChannelScanner.ScanResultEntry e, bool heardNow) =>
            _dispatcher.BeginInvoke(() => UpsertScanRow(e));

        private void OnScanRound() =>
            _dispatcher.BeginInvoke(() =>
                ScanStatus = HeardScanCount > 0
                    ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Dv_ScanLoopWithHits, HeardScanCount)
                    : Res.Strings.Dv_ScanLoopNoHits);

        private void OnScannerFinished() =>
            _dispatcher.BeginInvoke(() => { if (!_scanHadError) ScanStatus = Res.Strings.Dv_ScanStoppedStatus; RaiseState(); });

        private void OnScannerFailed(string message) =>
            _dispatcher.BeginInvoke(() => { _scanHadError = true; ScanStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, message); RaiseState(); });

        // ----- raw frequency sweep -----
        private async Task StartSweepAsync()
        {
            if (_busy) return;
            if (!TryParseSweep(out var startHz, out var endHz, out var stepHz, out var error))
            {
                SweepStatus = error;
                return;
            }
            _busy = true;
            RaiseState();
            try
            {
                if (_running) { StopLive(); await Task.Delay(1500); }
                if (ScanRunning) { _manager.StopDvScan(); await Task.Delay(1500); }
                SweepHits.Clear();
                var (scanGain, scanPpm) = ScanTuning();
                _manager.StartDvFreqScan(_selectedDevice?.Index ?? _s.DeviceIndex, startHz, endHz, stepHz, scanGain, scanPpm);
                _sweepHadError = false;
                SweepStatus = Res.Strings.Dv_SweepInProgress;
            }
            catch (Exception ex) { _sweepHadError = true; SweepStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message); }
            finally { _busy = false; }
            RaiseState();
        }

        private bool TryParseSweep(out long startHz, out long endHz, out long stepHz, out string error)
        {
            startHz = endHz = stepHz = 0;
            error = "";
            double Num(string s) => double.TryParse(s.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
            var a = Num(_sweepStartText);
            var b = Num(_sweepEndText);
            var c = Num(_sweepStepText);
            if (double.IsNaN(a) || double.IsNaN(b) || double.IsNaN(c) || a <= 0 || b <= 0 || c <= 0)
            {
                error = Res.Strings.Dv_SweepRangeError;
                return false;
            }
            if (b < a) { error = Res.Strings.Dv_SweepRangeOrderError; return false; }
            startHz = (long)Math.Round(a * 1e6);
            endHz = (long)Math.Round(b * 1e6);
            stepHz = (long)Math.Round(c * 1e3);
            _s.SweepStartMHz = a; _s.SweepEndMHz = b; _s.SweepStepKHz = c;
            Save();
            return true;
        }

        private void OnSweepTuning(long freq) =>
            _dispatcher.BeginInvoke(() => SweepStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dv_SweepCarrierStatus, DvText.Mhz(freq), SweepHits.Count));

        // `text` comes straight from DvFrequencySweepScanner (SDRCrew.Web) - that engine layer has no
        // access to the Desktop project's resx strings, so its own phase text ("Misura della potenza...")
        // stays Italian-only for now; only the suffix this ViewModel appends is localized.
        private void OnSweepStatus(string text) =>
            _dispatcher.BeginInvoke(() => SweepStatus = SDRCrew.Web.Loc.T($"{text} trovate finora: {SweepHits.Count}", $"{text} found so far: {SweepHits.Count}"));

        private void OnSweepProgress(long freq, bool heardNow, string? text)
        {
            if (!heardNow) return;
            _dispatcher.BeginInvoke(() =>
            {
                // one row per frequency, the freshest: a frequency heard again replaces its older row (different frequencies are all kept)
                var older = SweepHits.Where(h => h.FrequencyHz == freq).ToList();
                foreach (var o in older) SweepHits.Remove(o);
                var row = new SweepHitRow(freq, text ?? "", DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                var index = 0;
                while (index < SweepHits.Count && SweepHits[index].FrequencyHz < freq) index++;
                SweepHits.Insert(index, row);
            });
        }

        private void OnSweepRound() =>
            _dispatcher.BeginInvoke(() => SweepStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Dv_SweepLoopStatus, SweepHits.Count));

        private void OnSweepFinished() =>
            _dispatcher.BeginInvoke(() => { if (!_sweepHadError) SweepStatus = Res.Strings.Dv_SweepStoppedStatus; RaiseState(); });

        private void OnSweepFailed(string message) =>
            _dispatcher.BeginInvoke(() => { _sweepHadError = true; SweepStatus = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, message); RaiseState(); });

        // ----- plumbing -----
        private void RaiseState()
        {
            OnPropertyChanged(nameof(IsRunning)); OnPropertyChanged(nameof(SMeterActive));
            OnPropertyChanged(nameof(ScanRunning));
            OnPropertyChanged(nameof(SweepRunning));
            OnPropertyChanged(nameof(CanEditSource));
            OnPropertyChanged(nameof(StatusLabel));
            CommandManager.InvalidateRequerySuggested();
        }

        // ----- S-meter: the level the hub measures on the dongle's I/Q at the channel (the dongle is tuned 100 kHz away from it), same convention as the other tabs -----
        private const double FullScaleDbmAtZeroGain = -45;
        private double _signalDbm = -150; private bool _smApprox;
        private DateTime _calReadAt = DateTime.MinValue; private int _sdrTabCalDb;
        public double SignalDbm { get => _signalDbm; private set => Set(ref _signalDbm, value); }
        public double SMeterS9Dbm => -93;      // VHF/UHF convention
        public bool SMeterActive => _running;
        public bool SMeterApprox { get => _smApprox; private set => Set(ref _smApprox, value); }

        private void UpdateSMeter()
        {
            var device = _engine.IsRunning ? _engine.DeviceIndex : -1;
            var r = device >= 0 ? RtlTcpHub.Instance.GetReading(device) : null;
            if (r == null) return;
            var gain = SDRCrew.Desktop.Infrastructure.SignalGain.Effective(device, r.DirectSampling, r.GainAuto, r.GainTenthsDb / 10.0);
            // the same calibration offset the user set on the SDR tab's S-meter (read again every few seconds): without it the same signal read lower here than there
            if ((DateTime.UtcNow - _calReadAt).TotalSeconds > 3)
            {
                _calReadAt = DateTime.UtcNow;
                try { _sdrTabCalDb = new SDRCrew.Web.Services.SpectrumSettingsStore().Load().SMeterCalDb; } catch { }
            }
            SignalDbm = SDRCrew.Desktop.Infrastructure.SignalGain.Dbm(device, r.ChannelDbfsAt(_engine.FrequencyHz - r.CenterHz), 25_000, r.SampleRate, gain, out _) + _sdrTabCalDb;
            SMeterApprox = r.GainAuto && r.DirectSampling == 0 && !SDRCrew.Web.Services.Sdrplay.SdrplayStages.IsSdrplayIndex(device);
        }

        private void Tick()
        {
            UpdateSMeter();
            if (_running && !_engine.IsRunning && !_busy)
            {
                _engine.Unsubscribe(_subscription);
                StopMonitor(keepFlag: true);
                DisposePlayer();
                _running = false;
                _statusText = Res.Strings.Dv_DecoderStopped;
            }
            RaiseState();
            UpdateCalls();
            if (++_historyTicks >= 10) { _historyTicks = 0; if (HistoryFingerprint() != _savedFingerprint) SaveHistory(); }
            OnPropertyChanged(nameof(AudioInfo));
            var it = CultureInfo.GetCultureInfo("it-IT");
            DirectoryStatus = (_dmr.Count > 0
                ? SDRCrew.Web.Loc.T($"{_dmr.Status} - {_dmr.Count.ToString("N0", it)} nominativi", $"{_dmr.Status} - {_dmr.Count.ToString("N0", it)} callsigns")
                : _dmr.Status)
                + SDRCrew.Web.Loc.T($", {_dmr.RepeaterCount.ToString("N0", it)} ponti, {_dmr.TalkgroupCount.ToString("N0", it)} talkgroup", $", {_dmr.RepeaterCount.ToString("N0", it)} repeaters, {_dmr.TalkgroupCount.ToString("N0", it)} talkgroups");
            // the lists finish loading in the background after start-up
            if (_dmr.TalkgroupCount != _shownTalkgroups || _dmr.RepeaterCount + _fusion.Count != _shownRepeaters) RebuildLists();
        }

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
