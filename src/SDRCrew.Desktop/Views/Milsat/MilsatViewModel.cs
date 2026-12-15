using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Views.Satellite;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Milsat
{
    /// <summary>A signal the sweep found, as a row of the list.</summary>
    public class MilsatDetectionItem
    {
        public MilsatDetectionItem(MilsatDetection d) { Detection = d; }
        public MilsatDetection Detection { get; }
        public long FrequencyHz => Detection.FrequencyHz;
        public string TimeText => Detection.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string FreqText => (Detection.FrequencyHz / 1e6).ToString("0.000", CultureInfo.InvariantCulture);
        public string LevelText => $"{Detection.LevelDb:0} dB";
        public string Known => Detection.Known;
    }

    public class MilsatFavoriteItem
    {
        public MilsatFavoriteItem(MilsatFavorite f) { Favorite = f; }
        public MilsatFavorite Favorite { get; }
        public string FreqText => (Favorite.FrequencyHz / 1e6).ToString("0.000", CultureInfo.InvariantCulture);
        public string Label => Favorite.Label;
    }

    /// <summary>The Milsat tab's fixed texts, in the language the user picked.</summary>
    public sealed class MilsatTexts
    {
        public string Subtitle => Loc.T("Ascolto dei satelliti militari UHF (243-270 MHz, FM).", "Listening to UHF military satellites (243-270 MHz, FM).");
        public string Listening => Loc.T("In ascolto", "Listening");
        public string Sweep => Loc.T("Scansione della banda", "Band sweep");
        public string ScanFrom => Loc.T("Da", "From");
        public string ScanTo => Loc.T("A", "To");
        public string Sensitivity => Loc.T("Sensibilità", "Sensitivity");
        public string SensitivityTip => Loc.T("Di quanti dB sopra il rumore deve stare un segnale perché la scansione lo controlli. Più basso = più sensibile.", "How many dB above the noise a signal must be for the sweep to check it. Lower = more sensitive.");
        public string Detections => Loc.T("Segnali trovati", "Signals found");
        public string NoDetections => Loc.T("Premi «Scansiona la banda»: i segnali che si aprono compaiono qui, con il canale noto più vicino.", "Press \"Sweep the band\": the signals that open appear here, with the nearest known channel.");
        public string Zoom => Loc.T("Zoom sulla frequenza sintonizzata (2 MHz)", "Zoom on the tuned frequency (2 MHz)");
        public string Favorites => Loc.T("Preferiti", "Favourites");
        public string AddFavorite => Loc.T("★ Salva questa frequenza", "★ Save this frequency");
        public string LabelHint => Loc.T("Nome (es. QSO italiani)", "Name (e.g. Italian QSOs)");
        public string Remove => Loc.T("Rimuovi", "Remove");
        public string NoFavorites => Loc.T("Nessun preferito: sintonizza una frequenza dove senti traffico e salvala.", "No favourites yet: tune a frequency where you hear traffic and save it.");
        public string Disclaimer => Loc.T("Molti canali sono cifrati o vuoti e i transponder attivi cambiano nel tempo. Antenna consigliata: elica o yagi a 260 MHz in polarizzazione circolare destra, con LNA.",
                                           "Many channels are encrypted or idle and the active transponders change over time. Suggested antenna: a 260 MHz helix or yagi, right-hand circular, with an LNA.");
        public string AutoRecord => Loc.T("Registra quando lo squelch si apre", "Record when the squelch opens");
        public string AutoRecordHint => Loc.T("Salva l'audio in un file WAV solo mentre c'è traffico (squelch aperto più 3 secondi). I fruscii sotto i 2 secondi si scartano.", "Saves the audio to a WAV file only while there is traffic (squelch open plus 3 seconds). Blips under 2 seconds are discarded.");
        public string Recordings => Loc.T("Registrazioni", "Recordings");
        public string RecordingsHeader => Recordings.ToUpper();
        public string Play => Loc.T("Ascolta / ferma", "Play / stop");
        public string NoteLabel => Loc.T("Nota su questa frequenza", "Note on this frequency");
        public string NoteHint => Loc.T("Chi c'è, che lingua, che traffico (es. «italiani, CB»)", "Who is on it, which language, what traffic (e.g. 'Italians, CB')");
        public string SaveNote => Loc.T("Salva nota", "Save note");
        public string WindowLeft => Loc.T("◀ −2 MHz", "◀ −2 MHz");
        public string WindowRight => Loc.T("+2 MHz ▶", "+2 MHz ▶");
        public string FromGrid => Loc.T("da", "from");
        public string KnownChannel => Loc.T("Canale noto: ", "Known channel: ");
    }

    public class MilsatViewModel : ObservableObject, INowPlayingSource
    {
        private readonly ModuleManager _manager;
        private readonly SpectrumEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly MilsatSettingsStore _store = new();
        private readonly MilsatSettings _s;
        private readonly DispatcherTimer _clock;
        private readonly MilsatSweeper _sweeper = new();
        private bool _sweepTuning;

        private PcmAudioPlayer? _player;
        private Guid _subscription;
        private bool _running, _busy;
        private string _statusText = Res.Strings.Common_NotStarted;
        private DeviceInfo? _selectedDevice;
        private long _frequencyHz;
        private DemodMode _mode;
        private int _gainIndex;
        private string _ppmText;
        private string _favLabel = "";

        // ---- spectrum around the tuned frequency (2 MHz) with the known channels marked, and the whole-band map
        public event Action<SpectrumRow>? RowReady;
        private IReadOnlyList<PanMarker>? _markers;
        public IReadOnlyList<PanMarker>? Markers { get => _markers; private set => Set(ref _markers, value); }
        public double WindowHz => SpectrumEngine.CaptureSampleRateHz;
        public ICommand WindowLeftCommand { get; }
        public ICommand WindowRightCommand { get; }
        public ICommand SaveNoteCommand { get; }
        private string _noteText = "";
        public string NoteText { get => _noteText; set => Set(ref _noteText, value ?? ""); }
        public string SpectrumHint => Loc.T("Clic per sintonizzare · bandierine arancioni: canali segnalati · trattini grigi: canali noti · verde: le tue note · ▼ rosso: segnali trovati", "Click to tune · orange flags: reported channels · grey ticks: known channels · green: your notes · red ▼: signals found");

        private void RebuildMarkers()
        {
            var list = new List<PanMarker>();
            foreach (var c in MilsatCatalog.All) list.Add(new PanMarker(c.FrequencyHz, c.Group == "reported" ? c.FreqMHz.ToString("0.000", CultureInfo.InvariantCulture) : "", c.Group == "reported" ? 1 : 0));
            foreach (var n in _s.Notes) list.Add(new PanMarker(n.FrequencyHz, n.Text.Length > 14 ? n.Text[..14] + "…" : n.Text, 2));
            Markers = list;
        }

        private MilsatNote? NoteNear(long hz) => _s.Notes.OrderBy(n => Math.Abs(n.FrequencyHz - hz)).FirstOrDefault(n => Math.Abs(n.FrequencyHz - hz) <= 7500);

        private void SaveNote()
        {
            var text = _noteText.Trim();
            var hz = (long)Math.Round(_frequencyHz / 1000.0) * 1000;
            _s.Notes.RemoveAll(n => Math.Abs(n.FrequencyHz - hz) <= 2500);
            if (text.Length > 0) _s.Notes.Add(new MilsatNote { FrequencyHz = hz, Text = text });
            _s.Notes = _s.Notes.OrderBy(n => n.FrequencyHz).ToList();
            Save(); RebuildMarkers();
        }

        // ---- automatic recording of what the squelch lets through
        private WavWriter? _wav;
        private DateTime _lastOpenUtc;
        private const double HangSeconds = 3, MinSeconds = 2;
        private System.Threading.CancellationTokenSource? _playCts;
        private string _playingPath = "";
        public static string AudioFolder => System.IO.Path.Combine(SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir, "milsat_audio");
        public System.Collections.ObjectModel.ObservableCollection<HamRecItem> Recordings { get; } = new();
        public bool HasRecordings => Recordings.Count > 0;
        public string PlayingPath => _playingPath;
        public ICommand PlayCommand { get; }
        public ICommand DeleteRecCommand { get; }
        public ICommand OpenAudioFolderCommand { get; }
        public bool AutoRecord
        {
            get => _s.AutoRecord;
            set
            {
                if (_s.AutoRecord == value) return;
                _s.AutoRecord = value; Save(); OnPropertyChanged();
                if (value && _s.SquelchPercent == 0) SquelchPercent = 20;      // with the squelch off the gate is always open: it would record everything
                if (!value) StopAutoWav();
            }
        }

        public MilsatTexts Txt { get; } = new();

        public MilsatViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager; _engine = manager.Milsat; _enumerator = enumerator; _dispatcher = dispatcher;
            _s = _store.Load();
            _frequencyHz = _s.FrequencyHz; _mode = _s.Mode;
            _gainIndex = NearestGainIndex(_s.ManualGainTenthsDb);
            _ppmText = _s.FrequencyCorrectionPpm.ToString(CultureInfo.InvariantCulture);
            _running = _engine.IsRunning;

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_running && !_busy);
            StopCommand = new RelayCommand(Stop, () => _running);
            SMeterCalUpCommand = new RelayCommand(() => SMeterCalDb += 1);
            SMeterCalDownCommand = new RelayCommand(() => SMeterCalDb -= 1);
            TuneChannelCommand = new RelayCommand(p => { if (p is MilsatDetectionItem d) UserTune(d.FrequencyHz); else if (p is MilsatFavoriteItem f) UserTune(f.Favorite.FrequencyHz); });
            StepDownCommand = new RelayCommand(() => TuneTo(_frequencyHz - _s.StepHz));
            StepUpCommand = new RelayCommand(() => TuneTo(_frequencyHz + _s.StepHz));
            ToggleScanCommand = new RelayCommand(() => _ = ToggleScanAsync());
            PauseCommand = new RelayCommand(PauseSweep, () => _sweeper.Active && !_sweeper.Paused);
            ResumeCommand = new RelayCommand(() => { _sweeper.Resume(); OnSweepState(); }, () => _sweeper.Active);
            AddFavoriteCommand = new RelayCommand(AddFavorite);
            SaveNoteCommand = new RelayCommand(SaveNote);
            WindowLeftCommand = new RelayCommand(() => TuneTo(_frequencyHz - 2_000_000));
            WindowRightCommand = new RelayCommand(() => TuneTo(_frequencyHz + 2_000_000));
            PlayCommand = new RelayCommand(p => { if (p is HamRecItem r) TogglePlay(r); });
            DeleteRecCommand = new RelayCommand(p => { if (p is HamRecItem r) DeleteRec(r); });
            OpenAudioFolderCommand = new RelayCommand(() => { try { Directory.CreateDirectory(AudioFolder); Process.Start(new ProcessStartInfo(AudioFolder) { UseShellExecute = true }); } catch { } });
            RemoveFavoriteCommand = new RelayCommand(p => { if (p is MilsatFavoriteItem f) RemoveFavorite(f); });

            _engine.SetSquelch(_s.SquelchPercent);
            PushSourceSettings();
            NowPlaying.Register(this);
            _ = LoadDevicesAsync();
            LoadFavorites(); ReloadRecordings(); RebuildMarkers();
            _sweeper.ThresholdDb = _s.ScanThresholdDb;
            _sweeper.Band.Reset((long)(_s.ScanLowMHz * 1e6), (long)(_s.ScanHighMHz * 1e6));
            _sweeper.Hop = hz => { try { _manager.RetuneMilsat(hz); } catch { } };
            _sweeper.Tune = hz => { _sweepTuning = true; try { TuneTo(hz); } finally { _sweepTuning = false; } };
            _sweeper.SquelchOpen = () => _engine.SquelchIsOpen;
            _sweeper.Snap = hz => MilsatCatalog.Nearest(hz, 10_000)?.FrequencyHz ?? (long)Math.Round(hz / 5000.0) * 5000;
            _sweeper.Describe = DescribeFrequency;
            _sweeper.Detected += OnDetected;
            _sweeper.StateChanged += OnSweepState;
            _engine.RowUpdated += row => _dispatcher.BeginInvoke(() =>
            {
                if (_sweeper.Active)
                {
                    try { _sweeper.OnRow(row); }
                    catch (Exception ex) { Console.WriteLine("[sweep] " + ex); SDRCrew.Web.Services.AppLog.Write("Milsat", "scansione: " + ex.Message); _sweeper.Stop(); OnSweepState(); }
                }
                // while hopping the rows belong to windows nobody tuned: only the averaged measurement is kept (by the sweeper)
                if (Hopping) return;
                RowReady?.Invoke(row);
                if (!_sweeper.Active || _sweeper.State is MilsatSweeper.Phase.Verifying or MilsatSweeper.Phase.Holding or MilsatSweeper.Phase.Paused)
                    _sweeper.Band.Write(row.CenterFrequencyHz, row.Bins, row.SampleRateHz, 900_000);
            });
            _noteText = NoteNear(_frequencyHz)?.Text ?? "";

            _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();
        }

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand TuneChannelCommand { get; }
        public ICommand StepDownCommand { get; }
        public ICommand StepUpCommand { get; }
        public ICommand ToggleScanCommand { get; }
        public ICommand PauseCommand { get; }
        public ICommand ResumeCommand { get; }
        public ICommand SMeterCalUpCommand { get; }
        public ICommand SMeterCalDownCommand { get; }
        public ICommand AddFavoriteCommand { get; }
        public ICommand RemoveFavoriteCommand { get; }

        public ObservableCollection<DeviceInfo> Devices { get; } = new();
        public ObservableCollection<MilsatFavoriteItem> Favorites { get; } = new();

        public long VfoSmallStepHz => _s.StepHz;
        public long VfoMedStepHz => _s.StepHz * 10;
        public long VfoBigStepHz => _s.StepHz * 100;

        // ----- favourites -----
        private void LoadFavorites()
        {
            Favorites.Clear();
            foreach (var f in _s.Favorites) Favorites.Add(new MilsatFavoriteItem(f));
            OnPropertyChanged(nameof(NoFavorites));
        }

        public bool NoFavorites => Favorites.Count == 0;
        public string FavLabel { get => _favLabel; set => Set(ref _favLabel, value ?? ""); }

        private void AddFavorite()
        {
            var label = string.IsNullOrWhiteSpace(_favLabel) ? (MilsatCatalog.Nearest(_frequencyHz)?.Note ?? "") : _favLabel.Trim();
            _s.Favorites.RemoveAll(f => f.FrequencyHz == _frequencyHz);
            _s.Favorites.Add(new MilsatFavorite { FrequencyHz = _frequencyHz, Label = label });
            _s.Favorites = _s.Favorites.OrderBy(f => f.FrequencyHz).ToList();
            FavLabel = ""; Save(); LoadFavorites();
        }

        private void RemoveFavorite(MilsatFavoriteItem item)
        {
            _s.Favorites.Remove(item.Favorite); Save(); LoadFavorites();
        }

        public string KnownChannelText
        {
            get
            {
                var c = MilsatCatalog.Nearest(_frequencyHz);
                if (c == null) return "";
                var off = _frequencyHz - c.FrequencyHz;
                return Txt.KnownChannel + c.FreqMHz.ToString("0.000", CultureInfo.InvariantCulture) + " MHz" + (off != 0 ? $" ({off / 1000.0:+0.0;-0.0} kHz)" : "") + (c.Note.Length > 0 ? " · " + c.Note : "");
            }
        }

        private (double Lat, double Lon, string Loc)? _home;
        private (double Lat, double Lon, string Loc) Home
        {
            get
            {
                if (_home == null)
                {
                    var loc = new AdsbSettingsStore().Load().ReceiverLocator ?? "";
                    _home = MaidenheadLocator.TryParse(loc, out var la, out var lo) ? (la, lo, loc.ToUpperInvariant()) : (double.NaN, double.NaN, "");
                }
                return _home.Value;
            }
        }

        /// <summary>The satellites probably behind the tuned frequency, judged from the user's own grid square.</summary>
        public string SatellitesText
        {
            get
            {
                var mhz = _frequencyHz / 1e6;
                if (mhz < 243 || mhz > 270) return "";
                var h = Home;
                if (double.IsNaN(h.Lat))
                    return Loc.T("Satellite: imposta il tuo locator (Mappa/ADS-B) per sapere quali sono visibili da te.", "Satellite: set your locator (Map/ADS-B) to see which ones you can see.");
                var c = MilsatSatellites.Candidates(mhz, h.Lat, h.Lon);
                var vis = c.Where(x => x.Visible).ToList();
                var head = c.Count > 0 && c[0].Exact ? Loc.T("Satellite probabile", "Probable satellite") : Loc.T("Satelliti USA candidati", "Candidate US satellites");
                var body = vis.Count == 0 ? Loc.T("nessuno sopra l'orizzonte", "none above the horizon") : string.Join(" · ", vis.Select(x => x.Text));
                var hidden = c.Count - vis.Count;
                return $"{head} ({Txt.FromGrid} {h.Loc}): {body}" + (hidden > 0 && vis.Count > 0 ? "  [" + Loc.T($"{hidden} non visibili", $"{hidden} not visible") + "]" : "");
            }
        }

        // ----- squelch / S-meter -----
        public int SquelchPercent
        {
            get => _s.SquelchPercent;
            set
            {
                var v = Math.Clamp(value, 0, 100);
                if (_s.SquelchPercent == v) return;
                _s.SquelchPercent = v; OnPropertyChanged(); OnPropertyChanged(nameof(SquelchLabel));
                _engine.SetSquelch(v); Save();
            }
        }
        public string SquelchLabel => _s.SquelchPercent == 0 ? "off" : $"{_s.SquelchPercent * 0.30:0} dB";

        private const double FullScaleDbmAtZeroGain = -45, AssumedAgcGainDb = 30;
        private double _signalDbm = -150;
        public double SignalDbm
        {
            get => _signalDbm;
            private set { if (Set(ref _signalDbm, value)) { OnPropertyChanged(nameof(SMeterReadingText)); OnPropertyChanged(nameof(SMeterDbmText)); } }
        }
        public double SMeterS9Dbm => -93;     // VHF/UHF convention
        public bool SMeterActive => _running;
        public bool SMeterApprox => _s.TunerAgc;
        public string SMeterReadingText => SMeterActive ? (SMeterApprox ? "≈" : "") + SMeter.SText(_signalDbm, SMeterS9Dbm) : "–";
        public string SMeterDbmText => SMeterActive ? _signalDbm.ToString("0", CultureInfo.InvariantCulture).Replace('-', '−') + " dBm" : "";
        public int SMeterCalDb
        {
            get => _s.SMeterCalDb;
            set { var v = Math.Clamp(value, -60, 60); if (_s.SMeterCalDb == v) return; _s.SMeterCalDb = v; OnPropertyChanged(); OnPropertyChanged(nameof(SMeterCalText)); Save(); }
        }
        public string SMeterCalText => _s.SMeterCalDb == 0 ? "Taratura: 0 dB" : $"Taratura: {_s.SMeterCalDb:+0;-0} dB";

        private void UpdateSignal()
        {
            var gain = SDRCrew.Desktop.Infrastructure.SignalGain.Effective(_selectedDevice?.Index ?? _s.DeviceIndex, 0, _s.TunerAgc, _engine.ManualGainTenthsDb / 10.0);
            SignalDbm = SDRCrew.Desktop.Infrastructure.SignalGain.Dbm(_selectedDevice?.Index ?? _s.DeviceIndex, _engine.ChannelPowerDbfs, _engine.ChannelBandwidthHz, _engine.ChannelSampleRateHz, gain, out var atLimit) + _s.SMeterCalDb;
        }

        // ----- state -----
        private System.Windows.Input.ICommand? _identify;
        public System.Windows.Input.ICommand IdentifyCommand => _identify ??= new RelayCommand(() => _ = Infrastructure.IdentifyAction.RunAsync(_engine, FrequencyHz, _running, 0));
        public string IdentifyText => SDRCrew.Web.Loc.T("🔎 Identifica", "🔎 Identify");
        public string IdentifyTip => SDRCrew.Web.Loc.T("Misura il segnale sintonizzato e lo cerca nell'archivio dei segnali (Signal Identification Wiki)", "Measure the tuned signal and look it up in the signal database (Signal Identification Wiki)");
        public bool IsRunning => _running;
        public string StatusLabel => _running ? Txt.Listening : _statusText;

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _s.DeviceIndex = value.Index; Save(); } }
        }

        public long FrequencyHz
        {
            get => _frequencyHz;
            set { if (Set(ref _frequencyHz, value)) { OnPropertyChanged(nameof(FrequencyLabel)); OnPropertyChanged(nameof(KnownChannelText)); OnPropertyChanged(nameof(SatellitesText)); NoteText = NoteNear(value)?.Text ?? ""; OnPropertyChanged(nameof(Tuned)); } }
        }

        public long Tuned => _frequencyHz;
        public DemodMode Mode { get => _mode; set { if (Set(ref _mode, value)) OnPropertyChanged(nameof(FrequencyLabel)); } }
        public string FrequencyLabel => $"{(_frequencyHz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture)} MHz · {_mode.ToString().ToUpperInvariant()}";

        public bool OffsetTuning { get => _s.OffsetTuning; set { if (_s.OffsetTuning != value) { _s.OffsetTuning = value; OnPropertyChanged(); _engine.SetOffsetTuning(value); Save(); } } }
        public bool RtlAgc { get => _s.RtlAgc; set { if (_s.RtlAgc != value) { _s.RtlAgc = value; OnPropertyChanged(); _engine.SetRtlAgc(value); Save(); } } }
        public bool TunerAgc
        {
            get => _s.TunerAgc;
            set
            {
                if (_s.TunerAgc == value) return;
                _s.TunerAgc = value; OnPropertyChanged(); OnPropertyChanged(nameof(GainEnabled)); OnPropertyChanged(nameof(SMeterApprox));
                _engine.SetGain(value, _s.ManualGainTenthsDb); Save();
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
                OnPropertyChanged(nameof(GainLabel)); _engine.SetGain(_s.TunerAgc, _s.ManualGainTenthsDb); Save();
            }
        }
        public string GainLabel => (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";
        public string PpmText
        {
            get => _ppmText;
            set
            {
                if (!Set(ref _ppmText, value ?? "")) return;
                if (int.TryParse(_ppmText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ppm)) { _s.FrequencyCorrectionPpm = ppm; _engine.SetFrequencyCorrection(ppm); Save(); }
            }
        }

        public int Volume
        {
            get => _s.VolumePercent;
            set { if (_s.VolumePercent == value) return; _s.VolumePercent = Math.Clamp(value, 0, 100); OnPropertyChanged(); if (_player != null) _player.Volume = _s.VolumePercent / 100f; Save(); }
        }
        public bool Muted
        {
            get => _s.Muted;
            set { if (_s.Muted == value) return; _s.Muted = value; OnPropertyChanged(); if (_player != null) _player.Muted = value; Save(); }
        }
        public string AudioInfo => _player == null ? "—" : $"{_player.SampleRate / 1000.0:0.#} kHz · buffer {_player.BufferedMilliseconds:0} ms";

        // ----- tuning -----
        private void TuneTo(long hz)
        {
            FrequencyHz = Math.Clamp(hz, 200_000_000, 320_000_000);
            OnVfoChanged(_frequencyHz, _frequencyHz, "A");
        }

        public void OnVfoChanged(long slotA, long slotB, string activeSlot)
        {
            if (_sweeper.Active && !_sweepTuning && !_sweeper.Paused) { _sweeper.Pause(); OnSweepState(); }   // the user took the dial: the sweep waits for Resume
            _s.FrequencyHz = _frequencyHz; _s.Mode = _mode; Save();
            OnPropertyChanged(nameof(KnownChannelText));
            if (!_running) return;
            try { _manager.RetuneMilsat(_frequencyHz); _manager.SetMilsatAudioMode(_mode); EnsurePlayerRate(); }
            catch (Exception ex) { _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_RetuneErrorPrefix, ex.Message); OnPropertyChanged(nameof(StatusLabel)); }
        }

        // ----- sweep over the whole band, scanner style -----
        public MilsatSweeper Sweeper => _sweeper;
        public BandSpectrum Band => _sweeper.Band;
        public bool Scanning => _sweeper.Active;
        public string PauseTip => Loc.T("Ferma la scansione dove si trova: se stai ascoltando un segnale resti su quella frequenza. Un clic sullo spettro o su un segnale trovato mette in pausa da solo.", "Stops the sweep where it is: if you are listening to a signal you stay on that frequency. A click on the spectrum or on a signal found pauses by itself.");
        public string ResumeTip => Loc.T("Va avanti con la scansione: da una pausa, o se si è fermato troppo su una frequenza. Quella frequenza non viene ricontrollata per 2 minuti.", "Goes on with the sweep: from a pause, or when it stays too long on one frequency. That frequency is not checked again for 2 minutes.");

        private void PauseSweep()
        {
            var onSignal = _sweeper.State is MilsatSweeper.Phase.Holding or MilsatSweeper.Phase.Verifying;
            _sweeper.Pause();
            // between two windows there is nothing to listen to: park on the frequency of the dial
            if (!onSignal && _running) { try { _manager.RetuneMilsat(_frequencyHz); } catch { } }
            OnSweepState();
        }

        public long ScanCenterHz => _sweeper.CenterHz;
        private bool Hopping => _sweeper.Active && _sweeper.State is MilsatSweeper.Phase.Hopping or MilsatSweeper.Phase.Measuring;
        public string ScanButtonText => _sweeper.Active ? Loc.T("■ Ferma la scansione", "■ Stop the sweep") : Loc.T("▶ Scansiona la banda", "▶ Sweep the band");

        public string ScanLowText
        {
            get => _s.ScanLowMHz.ToString("0.###", CultureInfo.InvariantCulture);
            set { if (double.TryParse((value ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) SetRange(v, _s.ScanHighMHz); OnPropertyChanged(); }
        }
        public string ScanHighText
        {
            get => _s.ScanHighMHz.ToString("0.###", CultureInfo.InvariantCulture);
            set { if (double.TryParse((value ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) SetRange(_s.ScanLowMHz, v); OnPropertyChanged(); }
        }

        private void SetRange(double low, double high)
        {
            low = Math.Clamp(low, 200, 318); high = Math.Clamp(high, low + 1.5, 320);
            if (Math.Abs(low - _s.ScanLowMHz) < 1e-9 && Math.Abs(high - _s.ScanHighMHz) < 1e-9) return;
            if (_sweeper.Active) StopSweep();
            _s.ScanLowMHz = low; _s.ScanHighMHz = high; Save();
            _sweeper.Band.Reset((long)(low * 1e6), (long)(high * 1e6));
            OnPropertyChanged(nameof(ScanLowText)); OnPropertyChanged(nameof(ScanHighText)); OnPropertyChanged(nameof(ScanStatusText));
        }

        public double ThresholdDb
        {
            get => _s.ScanThresholdDb;
            set { var v = Math.Clamp(Math.Round(value), 4, 20); if (Math.Abs(_s.ScanThresholdDb - v) < 0.5) return; _s.ScanThresholdDb = v; _sweeper.ThresholdDb = v; Save(); OnPropertyChanged(); OnPropertyChanged(nameof(ThresholdLabel)); }
        }
        public string ThresholdLabel => $"+{_s.ScanThresholdDb:0} dB";

        public string ScanStatusText
        {
            get
            {
                var mhz = (_sweeper.CenterHz / 1e6).ToString("0.000", CultureInfo.InvariantCulture);
                if (_sweeper.Paused)
                {
                    var f = (_frequencyHz / 1e6).ToString("0.000", CultureInfo.InvariantCulture);
                    return Loc.T($"In pausa su {f} MHz: premi Riprendi per andare avanti", $"Paused on {f} MHz: press Resume to go on");
                }
                if (!_sweeper.Active)
                    return _sweeper.Sweeps > 0 ? Loc.T($"Scansione ferma · {_sweeper.Sweeps} passate complete", $"Sweep stopped · {_sweeper.Sweeps} passes done")
                                               : Loc.T($"Scansione ferma · banda {_s.ScanLowMHz:0.###}-{_s.ScanHighMHz:0.###} MHz", $"Sweep stopped · band {_s.ScanLowMHz:0.###}-{_s.ScanHighMHz:0.###} MHz");
                return _sweeper.State switch
                {
                    MilsatSweeper.Phase.Verifying => Loc.T($"Controllo un segnale su {mhz} MHz…", $"Checking a signal on {mhz} MHz…"),
                    MilsatSweeper.Phase.Holding => Loc.T($"In ascolto su {mhz} MHz", $"Listening on {mhz} MHz"),
                    _ => Loc.T($"Scansione · passata {_sweeper.Sweeps + 1} · finestra {mhz} MHz", $"Sweeping · pass {_sweeper.Sweeps + 1} · window {mhz} MHz"),
                };
            }
        }

        private async Task ToggleScanAsync()
        {
            if (_sweeper.Active) { StopSweep(); return; }
            if (!_running) { await StartAsync(); if (!_running) return; }
            if (_s.SquelchPercent == 0) SquelchPercent = 20;
            _sweeper.ThresholdDb = _s.ScanThresholdDb;
            _sweeper.Start((long)(_s.ScanLowMHz * 1e6), (long)(_s.ScanHighMHz * 1e6));
            OnSweepState();
        }

        private void StopSweep()
        {
            _sweeper.Stop();
            if (_running) { try { _manager.RetuneMilsat(_frequencyHz); } catch { } }
            OnSweepState();
        }

        private void OnSweepState()
        {
            if (_player != null) _player.Muted = _s.Muted || Hopping;          // the noise of the windows in between is not for the ears
            OnPropertyChanged(nameof(Scanning)); OnPropertyChanged(nameof(ScanButtonText)); OnPropertyChanged(nameof(ScanCenterHz)); OnPropertyChanged(nameof(ScanStatusText));
            CommandManager.InvalidateRequerySuggested();
        }

        // the signals the sweep confirmed, newest first
        private readonly List<MilsatDetection> _detections = new();
        public ObservableCollection<MilsatDetectionItem> DetectionItems { get; } = new();
        public IReadOnlyList<MilsatDetection> DetectionList => _detections.ToArray();
        public bool NoDetections => DetectionItems.Count == 0;

        private void OnDetected(MilsatDetection d)
        {
            _detections.Insert(0, d); if (_detections.Count > 40) _detections.RemoveAt(_detections.Count - 1);
            DetectionItems.Insert(0, new MilsatDetectionItem(d)); while (DetectionItems.Count > 40) DetectionItems.RemoveAt(DetectionItems.Count - 1);
            OnPropertyChanged(nameof(DetectionList)); OnPropertyChanged(nameof(NoDetections));
        }

        /// <summary>What a frequency is: the nearest known channel and the user's note, for the hover readout and the list.</summary>
        public string DescribeFrequency(long hz)
        {
            var parts = new List<string>();
            var c = MilsatCatalog.Nearest(hz, 7500);
            if (c != null) parts.Add($"{c.FreqMHz.ToString("0.000", CultureInfo.InvariantCulture)} · {c.Note}");
            var n = NoteNear(hz);
            if (n != null) parts.Add("✎ " + n.Text);
            return string.Join("   ", parts);
        }

        // a frequency the user picked (a click, a list row): it stops the sweep and tunes there
        public void UserTune(long hz) { if (_sweeper.Active && !_sweeper.Paused) { _sweeper.Pause(); OnSweepState(); } TuneTo(hz); }

        // ----- lifecycle -----
        private async Task StartAsync()
        {
            if (_running || _busy) return;
            _busy = true; RaiseRunning();
            try
            {
                await LoadDevicesAsync();   // fresh receiver list (only refilled on status changes: a swapped dongle left the old index)
                var device = _selectedDevice?.Index ?? _s.DeviceIndex;
                _s.DeviceIndex = device; _s.FrequencyHz = _frequencyHz; _s.Mode = _mode; Save();
                PushSourceSettings();
                await _manager.StartMilsatAsync(device, _frequencyHz, _mode);
                CreatePlayer();
                var (id, reader) = _engine.SubscribeAudio();
                _subscription = id;
                _ = Task.Run(() => PumpAsync(reader));
                _running = true; PlayingSince = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message);
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.CitizenBand_StartupErrorDialog, ex.Message), "Milsat UHF", MessageBoxButton.OK, MessageBoxImage.Warning);
                try { _manager.StopMilsat(); } catch { }
                DisposePlayer();
            }
            finally { _busy = false; }
            RaiseRunning();
            _ = LoadDevicesAsync();
        }

        private void Stop()
        {
            if (_sweeper.Active) _sweeper.Stop();
            StopAutoWav();
            try { _manager.StopMilsat(); } catch { }
            _engine.UnsubscribeAudio(_subscription);
            DisposePlayer();
            _running = false; _statusText = Res.Strings.Common_Stopped;
            RaiseRunning(); _ = LoadDevicesAsync();
        }

        private async Task PumpAsync(ChannelReader<byte[]> reader)
        {
            try
            {
                await foreach (var chunk in reader.ReadAllAsync())
                {
                    _player?.Write(chunk, chunk.Length);
                    if (_s.AutoRecord && !Hopping) AutoRecordChunk(chunk);
                }
            }
            catch { }
        }

        // ----- automatic recording
        private void AutoRecordChunk(byte[] chunk)
        {
            var open = _engine.SquelchIsOpen;
            if (open) { _lastOpenUtc = DateTime.UtcNow; if (_wav == null) StartAutoWav(); }
            if (_wav == null) return;
            _wav.Write(chunk);
            if (!open && (DateTime.UtcNow - _lastOpenUtc).TotalSeconds > HangSeconds) StopAutoWav();
        }

        private void StartAutoWav()
        {
            try
            {
                var name = $"Milsat_{(_frequencyHz / 1e6).ToString("0.000", CultureInfo.InvariantCulture)}_{DateTime.Now:yyyyMMdd_HHmmss}.wav";
                _wav = new WavWriter(System.IO.Path.Combine(AudioFolder, name), _engine.AudioSampleRateHz);
            }
            catch { _wav = null; }
        }

        private void StopAutoWav()
        {
            var w = _wav; _wav = null;
            if (w == null) return;
            var tooShort = w.Seconds < MinSeconds;                   // a blip of noise, not traffic
            w.Close();
            if (tooShort) { try { File.Delete(w.Path); } catch { } }
            _dispatcher.BeginInvoke(ReloadRecordings);
        }

        private void ReloadRecordings()
        {
            Recordings.Clear();
            try
            {
                if (Directory.Exists(AudioFolder))
                    foreach (var f in new DirectoryInfo(AudioFolder).GetFiles("*.wav").OrderByDescending(x => x.CreationTimeUtc).Take(40))
                        Recordings.Add(new HamRecItem(f.FullName, f.Length));
            }
            catch { }
            OnPropertyChanged(nameof(HasRecordings));
        }

        private void DeleteRec(HamRecItem r)
        {
            if (_playingPath == r.Path) StopPlay();
            try { File.Delete(r.Path); } catch { }
            ReloadRecordings();
        }

        private void TogglePlay(HamRecItem r)
        {
            var same = _playingPath == r.Path;
            StopPlay();
            if (same) return;
            _playingPath = r.Path; OnPropertyChanged(nameof(PlayingPath));
            _playCts = new System.Threading.CancellationTokenSource();
            var token = _playCts.Token; var path = r.Path;
            _ = Task.Run(async () =>
            {
                try { await WavPlayer.PlayAsync(path, _s.VolumePercent / 100f, token); } catch { }
                finally { _dispatcher.BeginInvoke(() => { if (_playingPath == path) { _playingPath = ""; OnPropertyChanged(nameof(PlayingPath)); } }); }
            });
        }

        private void StopPlay()
        {
            try { _playCts?.Cancel(); } catch { }
            _playingPath = ""; OnPropertyChanged(nameof(PlayingPath));
        }

        private void CreatePlayer() { DisposePlayer(); Player = new PcmAudioPlayer(_engine.AudioSampleRateHz) { Volume = _s.VolumePercent / 100f, Muted = _s.Muted || Hopping }; }
        private void EnsurePlayerRate() { if (_player == null || _player.SampleRate == _engine.AudioSampleRateHz) return; CreatePlayer(); }
        private void DisposePlayer() { var p = _player; Player = null; p?.Dispose(); }
        public PcmAudioPlayer? Player { get => _player; private set => Set(ref _player, value); }

        private void RaiseRunning() { OnPropertyChanged(nameof(IsRunning)); OnPropertyChanged(nameof(StatusLabel)); CommandManager.InvalidateRequerySuggested(); }

        private void Tick()
        {
            if (_running && !_engine.IsRunning)
            {
                _engine.UnsubscribeAudio(_subscription); DisposePlayer();
                try { _manager.StopMilsat(); } catch { }
                _running = false; _statusText = Res.Strings.Common_StreamLost; RaiseRunning();
            }
            if (_running) UpdateSignal();
            OnPropertyChanged(nameof(AudioInfo)); OnPropertyChanged(nameof(SMeterActive));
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
            return new NowPlayingInfo(mhz + " MHz", "Milsat UHF · " + mode, string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_SourceLabel, "Milsat UHF"), mode, mhz + " MHz", mode, null, true, null);
        }

        private void PushSourceSettings()
        {
            _engine.SetGain(_s.TunerAgc, _s.ManualGainTenthsDb);
            _engine.SetRtlAgc(_s.RtlAgc);
            _engine.SetOffsetTuning(_s.OffsetTuning);
            _engine.SetDirectSampling(0);
            _engine.SetFrequencyCorrection(_s.FrequencyCorrectionPpm);
        }

        private static int NearestGainIndex(int tenths) =>
            Array.IndexOf(SpectrumEngine.TunerGainStepsTenthsDb, SpectrumEngine.TunerGainStepsTenthsDb.OrderBy(g => Math.Abs(g - tenths)).First());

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
