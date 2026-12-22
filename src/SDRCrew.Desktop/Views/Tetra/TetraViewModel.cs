using System;
using System.IO;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Tetra;
using SDRCrew.Web.Models;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Tetra
{
    public sealed class TetraCandidateRow
    {
        public TetraCandidateRow(TetraCandidate c) { Candidate = c; }
        public TetraCandidate Candidate { get; }
        public string FrequencyText => (Candidate.FrequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture) + " MHz";
        public string LevelText => Candidate.LevelDb.ToString("0.0", CultureInfo.InvariantCulture) + " dB";
        public string EncryptionText => Candidate.AirEncryption switch
        {
            true => Loc.T("🔒 cifrata", "🔒 encrypted"),
            false => Loc.T("🔓 in chiaro", "🔓 clear"),
            null => Loc.T("cifratura ?", "encryption ?"),
        };
        public string EncryptionHint => Candidate.AirEncryption switch
        {
            true => Loc.T("La cella annuncia la cifratura radio: di norma voce e messaggi non sono leggibili.", "The cell announces air interface encryption: speech and messages are normally not readable."),
            false => Loc.T("La cella non usa la cifratura radio. Alcuni utenti possono comunque cifrare da capo a capo.", "The cell does not use air interface encryption. Some users may still encrypt end to end."),
            null => Loc.T("Durante la verifica non è arrivata l'informazione sulla cifratura: ascolta la portante per saperlo.", "The check did not receive the encryption information: listen to the carrier to find out."),
        };
    }

    public sealed class TetraSsiRow
    {
        public TetraSsiRow(TetraSsiActivity a) { A = a; }
        public TetraSsiActivity A { get; }
        public string Ssi => A.Ssi.ToString(CultureInfo.InvariantCulture);
        public string Name => TetraPersonalList.NameOf(A.Ssi);
        public string Usage => A.Usage;
        public string Status => A.Encrypted ? Loc.T("cifrato", "encrypted") : Loc.T("in chiaro", "clear");
        public string LastSeen => A.LastSeenUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public int Count => A.Count;
    }

    /// <summary>
    /// A neighbour cell of the table. The table keeps one row object per cell and updates it in place (the rows used to be thrown away and rebuilt at every refresh, which
    /// dropped the selection and any double click in progress), so the object is observable.
    /// </summary>
    public sealed class TetraCellRow : ObservableObject
    {
        public TetraCellRow(TetraCellInfo c) { _c = c; }
        private TetraCellInfo _c;
        public TetraCellInfo C { get => _c; private set => Set(ref _c, value); }
        public int Id => _c.CellId;
        public string CellId => C.CellId.ToString(CultureInfo.InvariantCulture);
        /// <summary>The downlink carrier in Hz (band x 100 MHz + carrier number x 25 kHz + the offset of the cell), or 0 when the network has not said which band the cell is in.</summary>
        public long CarrierHz => C.CarrierHz;
        public bool HasFrequency => C.CarrierHz > 0;
        public string Frequency => HasFrequency ? (C.CarrierHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture) + " MHz" : "—";
        public string LocationArea => C.LocationArea.ToString(CultureInfo.InvariantCulture);
        private bool _tuned;
        /// <summary>The receiver is tuned to this cell's carrier now.</summary>
        public bool Tuned { get => _tuned; set { if (Set(ref _tuned, value)) OnPropertyChanged(nameof(Marker)); } }
        public string Marker => _tuned ? "▶" : "";

        public void Update(TetraCellInfo c) { if (c == _c) return; C = c; OnPropertyChanged(nameof(CellId)); OnPropertyChanged(nameof(CarrierHz)); OnPropertyChanged(nameof(HasFrequency)); OnPropertyChanged(nameof(Frequency)); OnPropertyChanged(nameof(LocationArea)); }
    }

    public sealed class TetraSdsRow
    {
        public TetraSdsRow(TetraSdsMessage m) { M = m; }
        public TetraSdsMessage M { get; }
        public string Time => M.ReceivedUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string From => TetraPersonalList.Label(M.CallingSsi);
        public string To => TetraPersonalList.Label(M.CalledSsi, preferGroup: true);
        public string MessageType => M.MessageType;
        public string Text => M.Text;
        public string Status => M.Encrypted ? Loc.T("cifrato", "encrypted") : Loc.T("in chiaro", "clear");
    }

    /// <summary>
    /// TETRA tab: tunes to any frequency the dongle covers (TETRA is deployed on different bands depending on
    /// country - 380-400 MHz is the common European public-safety allocation, not a hard limit) and shows network,
    /// cell, neighbour-cell and per-address (SSI) activity decoded from the air. Voice is played back automatically
    /// only for traffic the network itself does not flag as encrypted - see TetraEngine's doc comment.
    /// </summary>
    public class TetraViewModel : ObservableObject, INowPlayingSource
    {
        private readonly ModuleManager _manager;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly TetraSettingsStore _store = new();
        private readonly TetraSettings _s;
        private readonly TetraEngine _engine;
        private readonly DispatcherTimer _ui;

        private PcmAudioPlayer? _player;
        private CancellationTokenSource? _scanCts;
        private bool _running, _busy, _scanning;
        private DeviceInfo? _selectedDevice;
        private long _frequencyHz;
        private string _frequencyText;
        private int _gainIndex;
        private string _scanLowText, _scanHighText;
        private string _statusText;

        /// <summary>Whisper subtitles of the decoded (unencrypted) voice. No AI noise slider here: the vocoder output has no hiss to remove.</summary>
        public Spectrum.TranscriptPanel Transcript { get; private set; } = null!;

        public TetraViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _engine = new TetraEngine();
            _manager.RegisterOutside(SDRCrew.Web.Models.ModuleKind.Tetra, () => (_running || _busy) && _selectedDevice != null ? _selectedDevice.Index : -1, () => _dispatcher.Invoke(Stop));
            _s = _store.Load();
            // the receiver position the ADS-B tab already knows (Maidenhead locator in its settings): shown on the map as the listening place
            var adsb = new AdsbSettingsStore().Load(); ReceiverLat = adsb.ReceiverLat; ReceiverLon = adsb.ReceiverLon;

            _frequencyHz = _s.FrequencyHz;
            _frequencyText = FormatMHz(_frequencyHz);
            _gainIndex = NearestGainIndex(_s.ManualGainTenthsDb);
            _scanLowText = FormatMHz(_s.ScanLowHz);
            _scanHighText = FormatMHz(_s.ScanHighHz);
            _statusText = Loc.T("Non in ascolto.", "Not listening.");

            Transcript = new Spectrum.TranscriptPanel(() => new SDRCrew.Web.Services.Whisper.SpeechTranscriber(
                () => _frequencyHz,
                handler =>
                {
                    Action<byte[], int> a = (buf, n) => { var c = new byte[n]; Buffer.BlockCopy(buf, 0, c, 0, n); handler(c, TetraEngine.PcmSampleRateHz); };
                    _engine.Audio += a; return () => _engine.Audio -= a;
                }), dispatcher);
            _engine.StatusChanged += st => _dispatcher.BeginInvoke(() => { StatusText = st; AppLog.Write("Tetra", st); });
            _engine.InfoChanged += () => _dispatcher.BeginInvoke(RefreshInfo);
            _engine.Audio += OnAudio;

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_running && !_busy && _selectedDevice != null);
            StopCommand = new RelayCommand(Stop, () => _running);
            TetraPersonalList.Changed += () => _dispatcher.BeginInvoke(() => { MapVersion++; TetraMapHub.Publish(MapItems); });
            OpenDatabaseCommand = new RelayCommand(() => new Views.Dv.PersonalListsWindow(new DmrUserDirectory()) { Owner = Application.Current?.MainWindow }.ShowDialog());
            ScanCommand = new RelayCommand(() => { if (_scanning) StopScan(); else _ = ScanAsync(); }, () => _scanning || (!_running && _selectedDevice != null));
            TuneToNeighbourCommand = new RelayCommand(p => { if (p is TetraCellRow r) TuneToNeighbour(r); });
            TuneToCandidateCommand = new RelayCommand(p => { if (p is TetraCandidateRow r) { FrequencyHz = r.Candidate.FrequencyHz; if (!_running) _ = StartAsync(); } });

            _ui = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => RefreshCounters(), dispatcher);
            _ui.Start();
            NowPlaying.Register(this);
            Infrastructure.StatusSummary.Providers.Add(StatusLine);
            _ = LoadDevicesAsync();
        }

        // The sentence the top bar shows while this tab is working (null when it is idle)
        private string? StatusLine() =>
            _scanning ? Loc.T($"Scansione per ricerca portanti TETRA da {FormatMHz(_s.ScanLowHz)} a {FormatMHz(_s.ScanHighHz)} MHz", $"Scanning for TETRA carriers from {FormatMHz(_s.ScanLowHz)} to {FormatMHz(_s.ScanHighHz)} MHz")
            : _running ? Loc.T($"Ascolto del sistema TETRA a {FormatMHz(_frequencyHz)} MHz", $"Listening to the TETRA system at {FormatMHz(_frequencyHz)} MHz")
            : null;

        public ObservableCollection<DeviceInfo> Devices { get; } = new();
        public ObservableCollection<TetraCandidateRow> Candidates { get; } = new();
        public ObservableCollection<TetraSsiRow> SsiRows { get; } = new();
        public string NameHeader => Loc.T("Nome", "Name");
        public ObservableCollection<TetraCellRow> NeighbourRows { get; } = new();
        public ObservableCollection<TetraSdsRow> SdsRows { get; } = new();
        public bool NoSdsMessages => SdsRows.Count == 0;

        // ----- the Map tab: radios that sent their GPS position (Location Information Protocol) -----
        public ObservableCollection<TetraMapItem> MapItems { get; } = new();
        private int _mapVersion; private TetraMapItem? _selectedTrack;
        public int MapVersion { get => _mapVersion; private set => Set(ref _mapVersion, value); }
        public TetraMapItem? SelectedTrack { get => _selectedTrack; set { if (Set(ref _selectedTrack, value)) OnPropertyChanged(nameof(HasSelectedTrack)); } }
        public bool HasSelectedTrack => _selectedTrack != null;
        private int _selectedTabIndex;
        public int SelectedTabIndex { get => _selectedTabIndex; set => Set(ref _selectedTabIndex, value); }
        /// <summary>Dev aid (SDRCREW_DEMO=1): made-up positions and the Map tab in front, for screenshots.</summary>
        public void LoadDemo() { _engine.LoadDemoPositions(); SyncMap(); SelectedTabIndex = 1; }
        public bool NoPositions => MapItems.Count == 0;
        public double? ReceiverLat { get; }
        public double? ReceiverLon { get; }
        public string TabReceptionText => Loc.T("Ricezione", "Reception");
        public string TabMapText => Loc.T("Mappa", "Map");
        public string FitText => Loc.T("Adatta", "Fit");
        public string MapEmptyHint => Loc.T("Nessuna posizione ricevuta. Le radio che inviano la posizione GPS in chiaro (protocollo LIP) compaiono qui appena la trasmettono; i messaggi cifrati non si leggono.",
            "No position received yet. Radios that send their GPS position in the clear (LIP protocol) appear here as soon as they transmit it; encrypted messages cannot be read.");
        public string MapListTitle => Loc.T("Radio con posizione", "Radios with a position");
        public string MapSummary => Loc.T($"{MapItems.Count} radio con posizione", $"{MapItems.Count} radios with a position");

        public ICommand OpenDatabaseCommand { get; }
        public string DatabaseLabel => Loc.T("Il mio database", "My database");
        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ScanCommand { get; }
        public ICommand TuneToCandidateCommand { get; }
        public ICommand TuneToNeighbourCommand { get; }

        public string NeighbourHint => Loc.T("Doppio clic su una cella per sintonizzarla", "Double-click a cell to tune to it");
        private string _tunedNodeText = "";
        /// <summary>"▶ cell 7 · 392.4125 MHz" after a neighbour was tuned from the table; empty once the frequency is changed by other means.</summary>
        public string TunedNodeText { get => _tunedNodeText; private set { if (Set(ref _tunedNodeText, value)) OnPropertyChanged(nameof(HasTunedNode)); } }
        public bool HasTunedNode => _tunedNodeText.Length > 0;
        private string _neighbourNotice = "";
        private System.Windows.Threading.DispatcherTimer? _noticeTimer;
        /// <summary>A short message about a double click that could not tune (shown beside the table for a few seconds; the status line of the Receiver card may be folded away).</summary>
        public string NeighbourNotice { get => _neighbourNotice; private set { if (Set(ref _neighbourNotice, value)) OnPropertyChanged(nameof(HasNeighbourNotice)); } }
        public bool HasNeighbourNotice => _neighbourNotice.Length > 0;
        private void Notice(string text)
        {
            StatusText = text; NeighbourNotice = "⚠ " + text;
            _noticeTimer?.Stop();
            _noticeTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(6), System.Windows.Threading.DispatcherPriority.Background, (_, __) => { NeighbourNotice = ""; _noticeTimer?.Stop(); }, _dispatcher);
            _noticeTimer.Start();
        }
        private int _tunedCellId = -1; private long _tunedFrequencyHz;
        // true while the table of neighbours shown is the one of the cell we came from and the new cell has not told its own yet
        private bool _keepNeighboursUntilNew;

        /// <summary>
        /// Double click on a neighbour cell: the receiver goes to that cell's carrier by the same road as the scan candidates (FrequencyHz: it saves, shows the new frequency and,
        /// when listening, restarts on it; when not listening it starts). A cell whose band the network did not say has no frequency to go to.
        /// </summary>
        private void TuneToNeighbour(TetraCellRow r)
        {
            if (!r.HasFrequency) { Notice(Loc.T($"cella {r.CellId}: frequenza non nota", $"cell {r.CellId}: frequency not known")); return; }
            if (SelectedDevice == null) { Notice(Loc.T("scegli prima un ricevitore", "choose a receiver first")); return; }
            if (_scanning) { Notice(Loc.T("aspetta la fine della scansione", "wait for the scan to finish")); return; }
            if (r.CarrierHz == _frequencyHz && (_running || _busy)) { MarkTunedNeighbours(); return; }   // already there, or on its way: a second click changes nothing
            _keepNeighboursUntilNew = true; _tunedCellId = r.Id;
            _tunedFrequencyHz = r.CarrierHz; FrequencyHz = r.CarrierHz;
            TunedNodeText = "▶ " + Loc.T($"cella {r.CellId} · {FormatMHz(r.CarrierHz)} MHz", $"cell {r.CellId} · {FormatMHz(r.CarrierHz)} MHz");
            if (!_running && !_busy) _ = StartAsync();
        }

        private void MarkTunedNeighbours()
        {
            foreach (var r in NeighbourRows) r.Tuned = (_running || _busy) && r.HasFrequency && Math.Abs(r.CarrierHz - _frequencyHz) < 1000;   // only while the receiver is really on that carrier
        }

        public string Title => "TETRA";
        public string Subtitle => Loc.T("Rete trunked digitale: segnalazione e, se non cifrata, voce", "Trunked digital radio: signalling and, when not encrypted, voice");
        public string StatusLabel => _running ? Loc.T("In ascolto", "Listening") : _busy ? Loc.T("Connessione…", "Connecting…") : Loc.T("Fermo", "Idle");
        // the dongle this tab is streaming from, for the top-bar frequency/S-meter readout (-1 while stopped)
        public int ActiveDeviceIndex => _running && _selectedDevice != null ? _selectedDevice.Index : -1;
        public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _s.DeviceIndex = value.Index; Save(); } RaiseCanExec(); }
        }

        public string FrequencyText
        {
            get => _frequencyText;
            set
            {
                if (TryParseMHz(value, out var hz)) FrequencyHz = hz;
                else OnPropertyChanged();   // invalid text: redisplay the last valid frequency instead of leaving the bad input
            }
        }
        public long FrequencyHz { get => _frequencyHz; set { _frequencyHz = value; _frequencyText = FormatMHz(value); _s.FrequencyHz = value; Save(); OnPropertyChanged(nameof(FrequencyText)); MarkTunedNeighbours(); if (TunedNodeText.Length > 0 && !NeighbourRows.Any(r => r.Id == _tunedCellId && r.Tuned) && _tunedFrequencyHz != value) TunedNodeText = ""; if (_running) RetuneIfRunning(); } }

        public int GainIndex { get => _gainIndex; set { if (Set(ref _gainIndex, Math.Clamp(value, 0, GainMax))) { _s.ManualGainTenthsDb = GainSteps[_gainIndex]; Save(); _engine.SetGain(GainSteps[_gainIndex]); OnPropertyChanged(nameof(GainLabel)); } } }
        public int GainMax => GainSteps.Length - 1;
        public string GainLabel => (GainSteps[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";
        // the same RTL-SDR steps as every other tab, in tenths of a dB (0 ... 49,6 dB)
        private static readonly int[] GainSteps = SpectrumEngine.TunerGainStepsTenthsDb;

        public string ScanLowText { get => _scanLowText; set { if (TryParseMHz(value, out var hz)) { _scanLowText = FormatMHz(hz); _s.ScanLowHz = hz; Save(); } OnPropertyChanged(); } }
        public string ScanHighText { get => _scanHighText; set { if (TryParseMHz(value, out var hz)) { _scanHighText = FormatMHz(hz); _s.ScanHighHz = hz; Save(); } OnPropertyChanged(); } }

        public bool IsRunning { get => _running; private set { if (Set(ref _running, value)) { MarkTunedNeighbours(); OnPropertyChanged(nameof(StatusLabel)); OnPropertyChanged(nameof(ActiveDeviceIndex)); OnPropertyChanged(nameof(SMeterActive)); RaiseCanExec(); } } }
        public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) { MarkTunedNeighbours(); OnPropertyChanged(nameof(StatusLabel)); RaiseCanExec(); } } }
        public bool IsScanning { get => _scanning; private set { if (Set(ref _scanning, value)) { OnPropertyChanged(nameof(ScanButtonLabel)); RaiseCanExec(); } } }
        public string ScanButtonLabel => _scanning ? Loc.T("Ferma scansione", "Stop scan") : Loc.T("🔍 Cerca portanti TETRA", "🔍 Search TETRA carriers");

        public bool HasNetwork => _engine.Network != null;
        public string NetworkText => _engine.Network is { } n ? $"MCC {n.Mcc} · MNC {n.Mnc}" : Loc.T("sconosciuta", "unknown");
        public string CellText => _engine.Network is { } n && n.DownlinkHz > 0 ? $"DL {n.DownlinkHz / 1e6:0.000} / UL {n.UplinkHz / 1e6:0.000} MHz" : "-";
        public string EncryptionText => _engine.Network == null ? "-" : _engine.Network.AirEncryption ? Loc.T("rete cifrata (Air encryption)", "network encrypted (Air encryption)") : Loc.T("rete non cifrata", "network not encrypted");
        public string BurstsText => Loc.T($"{_engine.BurstCount:N0} burst, {_engine.CrcOkCount:N0} con CRC corretto", $"{_engine.BurstCount:N0} bursts, {_engine.CrcOkCount:N0} CRC OK");
        public string VoiceStatusText => !_running ? "" : !_engine.VoiceCodecAvailable ? Loc.T("codec vocale non installato (facoltativo, vedi tools/tetra)", "voice codec not installed (optional, see tools/tetra)") : _engine.VoiceActive ? Loc.T("voce in ascolto (traffico non cifrato)", "voice playing (unencrypted traffic)") : _engine.VoiceEncrypted ? Loc.T("traffico voce cifrato: non ascoltabile", "voice traffic encrypted: cannot be heard") : Loc.T("nessun traffico voce rilevato", "no voice traffic seen yet");

        public double Volume { get; set; } = 80;

        private async Task StartAsync()
        {
            if (_running || _busy || SelectedDevice == null) return;
            IsBusy = true; var startedHz = _frequencyHz;
            try
            {
                // Candidates (scan results) are independent of the listening session and must survive Start/Stop,
                // otherwise double-clicking one to tune to it would wipe the very list it came from.
                SsiRows.Clear(); if (!_keepNeighboursUntilNew) NeighbourRows.Clear(); MapItems.Clear(); SelectedTrack = null; MapVersion++; TetraMapHub.Publish(MapItems); OnPropertyChanged(nameof(NoPositions));
                _manager.ClaimOutside(SelectedDevice.Index, SDRCrew.Web.Models.ModuleKind.Tetra);       // another tab on the same dongle: the usual question, not a silent wait
                try { await _engine.StartAsync(SelectedDevice.Index, _frequencyHz, GainSteps[_gainIndex], _s.PpmError); }
                catch { _manager.ReleaseOutside(SelectedDevice.Index, SDRCrew.Web.Models.ModuleKind.Tetra); throw; }
                _player = new PcmAudioPlayer(TetraEngine.PcmSampleRateHz) { Volume = (float)(Volume / 100.0) };
                PlayingSince = DateTime.UtcNow;
                IsRunning = true;
                Transcript.ReceiverStateChanged(true);
            }
            catch (Exception ex)
            {
                StatusText = ex.Message;
                AppMessageBox.Show(Application.Current?.MainWindow, ex.Message, "TETRA", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                IsBusy = false;
                // another frequency was chosen while this start was in flight (a quick second double click): go there now
                if (_running && _frequencyHz != startedHz) RetuneIfRunning();
            }
        }

        private void RetuneIfRunning()
        {
            // tetra-demod has no live retune command (it is a short-lived process per frequency): restart.
            if (!_running) return;
            Stop();
            _ = StartAsync();
        }

        public void Stop()
        {
            Transcript.ReceiverStateChanged(false);
            EndVoiceCall();
            _engine.Stop();
            if (_selectedDevice != null) _manager.ReleaseOutside(_selectedDevice.Index, SDRCrew.Web.Models.ModuleKind.Tetra);
            _player?.Dispose(); _player = null;
            IsRunning = false;
            SyncTalking();      // no halo left blinking on the map after stopping
            OnPropertyChanged(nameof(VoiceStatusText));
        }

        private async Task ScanAsync()
        {
            if (_scanning || _running || SelectedDevice == null) return;
            if (!TryParseMHz(_scanLowText, out var lo) || !TryParseMHz(_scanHighText, out var hi) || hi <= lo)
            {
                StatusText = Loc.T("Intervallo di scansione non valido.", "Invalid scan range.");
                return;
            }
            IsScanning = true;
            Candidates.Clear();
            StatusText = Loc.T("Scansione avviata…", "Scan started…");
            _scanCts = new CancellationTokenSource();
            try
            {
                var list = await TetraScanner.ScanAsync(SelectedDevice.Index, lo, hi, GainSteps[_gainIndex],
                    st => _dispatcher.BeginInvoke(() => StatusText = st), _scanCts.Token, _s.PpmError);
                _dispatcher.Invoke(() => { foreach (var c in list) Candidates.Add(new TetraCandidateRow(c)); });
                StatusText = _scanCts.IsCancellationRequested
                    ? Loc.T($"Scansione interrotta: {list.Count} candidati trovati finora.", $"Scan stopped: {list.Count} candidates found so far.")
                    : Loc.T($"Scansione completata: {list.Count} candidati trovati.", $"Scan complete: {list.Count} candidates found.");
            }
            catch (OperationCanceledException)
            {
                StatusText = Loc.T("Scansione interrotta.", "Scan stopped.");
            }
            catch (Exception ex)
            {
                StatusText = ex.Message;
            }
            finally { IsScanning = false; _scanCts?.Dispose(); _scanCts = null; }
        }

        private void StopScan() => _scanCts?.Cancel();

        private void OnAudio(byte[] pcm, int count) => _player?.Write(pcm, count);

        /// <summary>
        /// Brings the table of neighbour cells in line with the engine's, row by row: a cell that is still there keeps its row (and so its selection), new cells are added, gone ones removed,
        /// all in order of cell number. After a tune to a neighbour the engine starts from nothing: the table of the old cell stays until the new cell tells its own.
        /// </summary>
        private void SyncNeighbours(System.Collections.Generic.IReadOnlyCollection<TetraCellInfo> cells)
        {
            if (cells.Count == 0 && _keepNeighboursUntilNew) { MarkTunedNeighbours(); return; }
            _keepNeighboursUntilNew = false;
            var want = cells.OrderBy(c => c.CellId).ToList();
            for (var i = NeighbourRows.Count - 1; i >= 0; i--) if (!want.Any(c => c.CellId == NeighbourRows[i].Id)) NeighbourRows.RemoveAt(i);
            for (var i = 0; i < want.Count; i++)
            {
                var row = NeighbourRows.FirstOrDefault(r => r.Id == want[i].CellId);
                if (row != null) { row.Update(want[i]); var at = NeighbourRows.IndexOf(row); if (at != i && i < NeighbourRows.Count) NeighbourRows.Move(at, i); }
                else NeighbourRows.Insert(Math.Min(i, NeighbourRows.Count), new TetraCellRow(want[i]));
            }
            MarkTunedNeighbours();
        }

        private void RefreshInfo()
        {
            OnPropertyChanged(nameof(HasNetwork)); OnPropertyChanged(nameof(NetworkText)); OnPropertyChanged(nameof(CellText)); OnPropertyChanged(nameof(EncryptionText));
            var ssi = _engine.SsiActivity.Select(a => new TetraSsiRow(a)).ToList();
            SsiRows.Clear(); foreach (var r in ssi) SsiRows.Add(r);
            SyncNeighbours(_engine.NeighbourCells);
            var sds = _engine.SdsMessages.Select(m => new TetraSdsRow(m)).ToList();
            SdsRows.Clear(); foreach (var r in sds) SdsRows.Add(r);
            OnPropertyChanged(nameof(NoSdsMessages));
            SyncMap();
        }

        // markers and rows are kept as objects (so the selection survives) and only updated in place
        private void SyncMap()
        {
            var tracks = _engine.Tracks;
            foreach (var t in tracks)
            {
                var item = MapItems.FirstOrDefault(i => i.Ssi == t.Ssi);
                if (item == null) MapItems.Add(new TetraMapItem(t)); else item.Update(t);
            }
            SyncTalking();
            MapVersion++; TetraMapHub.Publish(MapItems);
            OnPropertyChanged(nameof(NoPositions)); OnPropertyChanged(nameof(MapSummary));
        }

        // S-meter: the level the hub measures on the dongle's IQ at the TETRA channel (the dongle is tuned 500 kHz away from it), same convention as the other tabs
        private const double FullScaleDbmAtZeroGain = -45, ChannelOffsetHz = 500_000;
        private double _signalDbm = -150; private bool _smApprox;
        public double SignalDbm { get => _signalDbm; private set => Set(ref _signalDbm, value); }
        public double SMeterS9Dbm => -93;      // VHF/UHF convention
        public bool SMeterActive => _running;
        public bool SMeterApprox { get => _smApprox; private set => Set(ref _smApprox, value); }

        private void UpdateSMeter()
        {
            var device = _selectedDevice?.Index ?? -1;
            var r = device >= 0 ? RtlTcpHub.Instance.GetReading(device) : null;
            if (r == null) return;
            var gain = SignalGain.Effective(device, r.DirectSampling, r.GainAuto, r.GainTenthsDb / 10.0);
            SignalDbm = SDRCrew.Desktop.Infrastructure.SignalGain.Dbm(device, r.ChannelDbfsAt(ChannelOffsetHz), 25_000, r.SampleRate, gain, out _);
            SMeterApprox = r.GainAuto && r.DirectSampling == 0 && !SDRCrew.Web.Services.Sdrplay.SdrplayStages.IsSdrplayIndex(device);
        }

        private void RefreshCounters()
        {
            if (!_running) return;
            UpdateSMeter();
            OnPropertyChanged(nameof(BurstsText));
            var wasEncrypted = _engine.VoiceEncrypted;
            OnPropertyChanged(nameof(VoiceStatusText));
            TrackVoiceCall();
            SyncTalking();
        }

        // The radio that is transmitting now (the calling ISSI of the call in progress, while voice is being decoded) is drawn in red on the map.
        // Only a radio that also sends its position in the clear has a marker; for any other the map simply shows nobody talking.
        private void SyncTalking()
        {
            long talker = 0;
            if (IsRunning && _engine.VoiceActive && _engine.CurrentCall is { CallingIssi: > 0 } ci) talker = ci.CallingIssi;
            var changed = false;
            foreach (var m in MapItems) { var on = talker != 0 && m.Ssi == talker; if (m.Talking != on) { m.Talking = on; changed = true; } }
            if (changed) { MapVersion++; TetraMapHub.Publish(MapItems); }
        }

        // ----- per-call recording and activity log: a "call" is a stretch of decoded voice (the engine does not decode call set-up yet, so the addresses are the ones the cell addressed meanwhile) -----
        private readonly AudioRecorder _callRec = new();
        private DateTime _callStart, _callLastVoice; private bool _inCall; private readonly System.Collections.Generic.List<long> _callSsis = new(); private TetraCallInfo? _callInfo;
        public static RecordingFormat[] RecordFormats => SDRCrew.Desktop.Views.HiFi.HiFiViewModel.RecordingFormats;
        public bool RecordCalls { get => _s.RecordCalls; set { if (_s.RecordCalls == value) return; _s.RecordCalls = value; OnPropertyChanged(); if (!value) EndVoiceCall(); Save(); } }
        public RecordingFormat RecordFormat { get => (RecordingFormat)Math.Clamp(_s.RecordFormat, 0, 2); set { _s.RecordFormat = (int)value; OnPropertyChanged(); Save(); } }
        public bool LogActivity { get => _s.LogActivity; set { if (_s.LogActivity == value) return; _s.LogActivity = value; OnPropertyChanged(); Save(); } }

        private void TrackVoiceCall()
        {
            if (!_s.RecordCalls && !_s.LogActivity) { if (_inCall) EndVoiceCall(); return; }
            var voice = _engine.VoiceActive && _player != null;
            var now = DateTime.Now;
            if (voice)
            {
                _callLastVoice = now;
                if (!_inCall)
                {
                    _inCall = true; _callStart = now; _callSsis.Clear(); _callInfo = null;
                    if (_s.RecordCalls && _player != null)
                        try { _callRec.Start(_player, "TETRA", RecordFormat, CallLog.TetraBase(now, _engine.Network?.Mcc ?? 0, _engine.Network?.Mnc ?? 0, Array.Empty<long>())); }
                        catch (Exception ex) { AppLog.Write("Tetra", "registrazione chiamata: " + ex.Message); }
                }
                if (_engine.CurrentCall is { } ci && ci.LastSeenUtc >= _callStart.ToUniversalTime().AddSeconds(-3)) _callInfo = ci;
                // addresses the cell addressed since the call began (unencrypted MAC-RESOURCE PDUs), oldest first
                var since = _callStart.ToUniversalTime().AddSeconds(-2);
                foreach (var a in _engine.SsiActivity.Where(x => x.LastSeenUtc >= since && !x.Encrypted).OrderBy(x => x.LastSeenUtc))
                    if (!_callSsis.Contains(a.Ssi)) _callSsis.Add(a.Ssi);
            }
            else if (_inCall && (now - _callLastVoice).TotalSeconds > 2) EndVoiceCall();
        }

        private string CallName(int mcc, int mnc) => _callInfo is { } c ? CallLog.TetraCallBase(_callStart, mcc, mnc, c.AddressedSsi, c.CallingIssi, c.Kind) : CallLog.TetraBase(_callStart, mcc, mnc, _callSsis);

        private void EndVoiceCall()
        {
            if (!_inCall) return;
            _inCall = false;
            var mcc = _engine.Network?.Mcc ?? 0; var mnc = _engine.Network?.Mnc ?? 0;
            var path = _callRec.FilePath; var wasRecording = _callRec.IsRecording;
            _callRec.Stop();
            if (wasRecording && path != null && File.Exists(path))
            {
                try
                {
                    var target = CallLog.UniquePath(Path.GetDirectoryName(path)!, CallName(mcc, mnc), Path.GetExtension(path).TrimStart('.'));
                    if (!string.Equals(target, path, StringComparison.OrdinalIgnoreCase)) File.Move(path, target);
                }
                catch (Exception ex) { AppLog.Write("Tetra", "nome del file di chiamata: " + ex.Message); }
            }
            if (_s.LogActivity)
                CallLog.AppendActivity(AudioRecorder.RecordingsFolder, "TETRA", _callStart, "time	MCC	MNC	call type	called (GSSI or ISSI)	calling ISSI	call id	SSI seen	duration",
                    CallLog.ActivityLine(_callStart, (_callLastVoice - _callStart).TotalSeconds, mcc.ToString(CultureInfo.InvariantCulture), mnc.ToString(CultureInfo.InvariantCulture),
                        _callInfo?.Kind switch { 1 => "group", 2 => "individual", _ => "unknown" }, _callInfo?.AddressedSsi.ToString(CultureInfo.InvariantCulture) ?? "", (_callInfo?.CallingIssi ?? 0) > 0 ? _callInfo!.CallingIssi.ToString(CultureInfo.InvariantCulture) : "",
                        _callInfo?.CallId.ToString(CultureInfo.InvariantCulture) ?? "", string.Join(" ", _callSsis)));
        }

        private void RaiseCanExec() => Application.Current?.Dispatcher.InvokeAsync(() => CommandManager.InvalidateRequerySuggested());

        private static int NearestGainIndex(int tenths) => Array.IndexOf(GainSteps, GainSteps.OrderBy(g => Math.Abs(g - tenths)).First());
        private void Save() => _store.Save(_s);

        private static string FormatMHz(long hz) => (hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);
        private static bool TryParseMHz(string? text, out long hz)
        {
            hz = 0;
            if (!double.TryParse((text ?? "").Replace(',', '.').Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) || mhz <= 0) return false;
            hz = (long)Math.Round(mhz * 1e6);
            return true;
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
                RaiseCanExec();
            });
        }

        // ----- INowPlayingSource (Hi-Fi tab) -----
        public DateTime PlayingSince { get; private set; }
        public bool IsPlaying => _running && _engine.VoiceActive && _player != null;
        public PcmAudioPlayer? Player => _player;
        public bool Muted { get; set; }
        public bool? SquelchGate => _engine.VoiceActive;
        public void StopPlayback() => Stop();
        public NowPlayingInfo Describe()
        {
            var mhz = FormatMHz(_frequencyHz);
            return new NowPlayingInfo(mhz + " MHz", "TETRA", Loc.T("Rete TETRA", "TETRA network"), NetworkText, mhz + " MHz", null, null, true, null);
        }
    }
}
