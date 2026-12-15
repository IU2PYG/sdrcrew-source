using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Kiwi;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Kiwi
{
    public sealed class KiwiStationRow
    {
        public KiwiStationRow(KiwiStation s) { Station = s; }
        public KiwiStation Station { get; }
        public string Name => Station.Name;
        public string Location => Station.Location;
        public string UsersText => Station.UsersText;
        public int FreeSlots => Station.FreeSlots;
        public string BandText => Station.BandText;
        public string Antenna => Station.Antenna;
        public string Hardware => Station.IsFlydog ? "Web-888/FlyDog" : "KiwiSDR";
        public string Url => Station.Url;
        public string SubtitleText => (Station.BandText + " " + Hardware).Trim();
        public double OccupancyFraction => Station.UsersMax > 0 ? Math.Clamp((double)Station.Users / Station.UsersMax, 0, 1) : 0;
    }


    public sealed record KiwiMode(string Label, string Id, int LowCut, int HighCut)
    {
        public override string ToString() => Label;
    }

    public sealed record KiwiBand(string Label, double FrequencyKHz, string ModeId);

    /// <summary>
    /// Remote receiver tab: listens to any public KiwiSDR / Web-888 (or your own) through its websocket interface. The
    /// receiver does the radio work (0-30 MHz, AGC, filtering, demodulation); this side gets 12 kHz audio and the
    /// waterfall of the zoomed band, and re-centres the waterfall on the tuned frequency like a local dongle would.
    /// </summary>
    public class KiwiViewModel : ObservableObject, INowPlayingSource, SDRCrew.Desktop.Views.Spectrum.IDecodeSource
    {
        public static readonly KiwiMode[] Modes =
        {
            new("USB", "usb", 300, 2700),
            new("LSB", "lsb", -2700, -300),
            new("CW", "cw", 300, 700),
            new("AM", "am", -4900, 4900),
            new(Loc.T("AM stretta", "AM narrow"), "amn", -2500, 2500),
            new("FM", "nbfm", -6000, 6000),
        };

        public static readonly KiwiBand[] Bands =
        {
            new("160 m", 1900, "lsb"), new("80 m", 3700, "lsb"), new("40 m", 7100, "lsb"), new("30 m", 10125, "usb"),
            new("20 m", 14200, "usb"), new("17 m", 18120, "usb"), new("15 m", 21200, "usb"), new("12 m", 24950, "usb"), new("10 m", 28500, "usb"),
            new("FT8 40 m", 7074, "usb"), new("FT8 20 m", 14074, "usb"), new("FT8 15 m", 21074, "usb"),
            new("WWV 10 MHz", 10000, "am"), new("MW", 1000, "am"), new("49 m", 6100, "am"), new("31 m", 9600, "am"), new("25 m", 11800, "am"),
        };

        private readonly Dispatcher _dispatcher;
        private readonly KiwiSettingsStore _store = new();
        private readonly KiwiSettings _s;
        private readonly KiwiDirectory _directory = new();
        private readonly DispatcherTimer _ui;

        private KiwiClient? _client;
        private CancellationTokenSource? _cts;
        private PcmAudioPlayer? _player;
        private double _latestDbm = -127;   // written by the audio thread
        private double _shownDbm = -127;    // what the S-meter shows
        private long _audioBytes;
        private DateTime _audioStart;
        private List<KiwiStationRow> _all = new();
        private string _address, _password = "", _status, _search, _frequencyText;
        private bool _connected, _busy, _loadingList, _onlyFree;
        private double _frequencyKHz, _stepKHz;
        private KiwiMode _mode;
        private int _zoom, _volume;
        private bool _muted;
        private string _stationName = "";
        private string _audioInfo = "";

        // The sentence the top bar shows while this tab is connected to a remote receiver (null when it is not)
        private string? StatusLine()
        {
            if (_busy && !_connected) return Loc.T("Connessione al ricevitore remoto KiwiSDR in corso", "Connecting to the remote KiwiSDR receiver");
            if (!_connected) return null;
            var name = _stationName.Length > 0 ? $" «{_stationName}»" : "";
            var f = FormatFrequency(_frequencyKHz);
            return Loc.T($"Ricezione con KiwiSDR{name} (ricevitore remoto via internet), frequenza {f} MHz in {_mode.Label}",
                         $"Receiving with KiwiSDR{name} (remote receiver over the internet), frequency {f} MHz in {_mode.Label}");
        }

        public KiwiViewModel(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            _s = _store.Load();
            _address = _s.Address;
            _password = _s.PasswordFor(_address) ?? "";
            _frequencyKHz = _s.FrequencyKHz;
            _frequencyText = FormatFrequency(_frequencyKHz);
            _mode = Modes.FirstOrDefault(m => m.Id == _s.Mode) ?? Modes[0];
            _zoom = Math.Clamp(_s.Zoom, 0, 14);
            _volume = Math.Clamp(_s.VolumePercent, 0, 100);
            _muted = _s.Muted;
            _search = _s.Search;
            _onlyFree = _s.OnlyFreeSlots;
            _stepKHz = _s.StepKHz > 0 ? _s.StepKHz : 1;
            _status = Loc.T("Non connesso. Scegli un ricevitore dall'elenco e fai doppio clic.", "Not connected. Pick a receiver from the list and double-click it.");
            SDRCrew.Desktop.Infrastructure.StatusSummary.Remote.Add(StatusLine);

            Stations = new ListCollectionView(_all) { Filter = FilterStation };
            // places with a real name first (many receivers publish raw GPS coordinates instead), then alphabetical
            Stations.CustomSort = new StationComparer();

            ConnectCommand = new RelayCommand(() => _ = ConnectAsync(_address), () => !_connected && !_busy);
            DisconnectCommand = new RelayCommand(Disconnect, () => _connected || _busy);
            RefreshCommand = new RelayCommand(() => _ = LoadDirectoryAsync(true), () => !_loadingList);
            StepUpCommand = new RelayCommand(() => SetFrequency(_frequencyKHz + _stepKHz));
            StepDownCommand = new RelayCommand(() => SetFrequency(_frequencyKHz - _stepKHz));
            SetModeCommand = new RelayCommand(p => { if (p is KiwiMode m) Mode = m; });
            ZoomInCommand = new RelayCommand(() => Zoom = Math.Min(14, _zoom + 1));
            ZoomOutCommand = new RelayCommand(() => Zoom = Math.Max(0, _zoom - 1));
            GoToBandCommand = new RelayCommand(p =>
            {
                if (p is not string label) return;
                var b = Bands.FirstOrDefault(x => x.Label == label);
                if (b == null) return;
                _mode = Modes.FirstOrDefault(m => m.Id == b.ModeId) ?? _mode;
                OnPropertyChanged(nameof(Mode));
                SetFrequency(b.FrequencyKHz);
            });
            ConnectStationCommand = new RelayCommand(p =>
            {
                if (p is not KiwiStationRow r) return;
                _stationName = r.Name; OnPropertyChanged(nameof(SourceName));
                Address = r.Url;
                _ = ConnectAsync(r.Url);
            }, p => !_busy);
            ClearSearchCommand = new RelayCommand(() => Search = "");

            _ui = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, (_, _) => UiTick(), dispatcher);
            _ui.Start();
            NowPlaying.Register(this);
            _ = LoadDirectoryAsync(false);
        }


        // ----- texts (Loc.T picks Italian or English at start-up) -----
        public string Subtitle => Loc.T("Ricevitori remoti: ascolta HF da tutto il mondo", "Remote receivers: listen to HF from all over the world");
        public string DisconnectTooltip => Loc.T("Disconnetti", "Disconnect");
        public string ConnectSectionTitle => Loc.T("CONNESSIONE MANUALE", "MANUAL CONNECTION");
        public string AddressLabel => Loc.T("Indirizzo", "Address");
        public string ConnectLabel => Loc.T("Connetti", "Connect");
        public string PasswordPlaceholder => Loc.T("Password (solo se richiesta)", "Password (only if required)");
        public string ListSectionTitle => Loc.T("RICEVITORI PUBBLICI (kiwisdr.com)", "PUBLIC RECEIVERS (kiwisdr.com)");
        public string SearchPlaceholder => Loc.T("Cerca per luogo, nome, antenna (es. Italy)", "Search by place, name, antenna (e.g. Italy)");
        public string RefreshTooltip => Loc.T("Aggiorna l'elenco", "Refresh the list");
        public string OnlyFreeLabel => Loc.T("Solo con posti liberi", "Only with free slots");
        public string DoubleClickNote => Loc.T("Doppio clic su un ricevitore per ascoltarlo. Ogni ricevitore ha pochi posti (utenti contemporanei): se è pieno scegline un altro.", "Double-click a receiver to listen to it. Each receiver has only a few slots (simultaneous users): if it is full pick another one.");
        public string ModeLabel => Loc.T("Modo", "Mode");
        public string StepLabel => Loc.T("Passo (kHz)", "Step (kHz)");
        public string WaterfallHint => Loc.T("Scegli un ricevitore dall'elenco: qui vedrai la cascata. Clic o trascina sulla cascata per sintonizzare.", "Pick a receiver from the list: the waterfall appears here. Click or drag on the waterfall to tune.");
        public string VolumeLabel => Loc.T("Volume", "Volume");
        public string MuteLabel => Loc.T("Muto", "Mute");
        public string ZoomLabel => Loc.T("Zoom cascata", "Waterfall zoom");
        public string BandsSectionTitle => Loc.T("BANDE & PRESET", "BANDS & PRESETS");
        public string SMeterSectionTitle => Loc.T("S-METER", "S-METER");

        // The digital modes (FT8/FT4/FT2/WSPR/JS8..., SSTV, ...) are decoded by the shared digital-modes window (DigitalHub): this tab only
        // gives it its audio and lets it tune and switch to USB (IDecodeSource, below).
        public string TabReceiversLabel => Loc.T("Ricevitori", "Receivers");
        public string OpenDigitalLabel => Loc.T("Modi digitali ↗", "Digital modes ↗");
        public string OpenDigitalTooltip => Loc.T("Apre la finestra dei decodificatori (FT8/FT4/FT2, WSPR, SSTV...) sull'audio di questo ricevitore remoto, con log, mappa e statistiche.",
            "Opens the decoders' window (FT8/FT4/FT2, WSPR, SSTV...) on this remote receiver's audio, with log, map and statistics.");
        public bool ShowReceivers => true;

        // ----- IDecodeSource -----
        private KiwiMode? _preDecodeMode;
        public string SourceName => "KiwiSDR" + (_stationName.Length > 0 ? " · " + _stationName : "");
        public bool IsSdr => false;
        public long DecodeFrequencyHz => (long)Math.Round(_frequencyKHz * 1000);
        public long MaxFrequencyHz => 30_000_000;
        public string FrequencyLabel => $"{(_frequencyKHz / 1000).ToString("0.0000", CultureInfo.InvariantCulture)} MHz · {_mode.Label}";
        ICommand SDRCrew.Desktop.Views.Spectrum.IDecodeSource.StartCommand => ConnectCommand;
        ICommand SDRCrew.Desktop.Views.Spectrum.IDecodeSource.StopCommand => DisconnectCommand;

        public void BeginDecode(bool sstv)
        {
            if (_preDecodeMode == null) _preDecodeMode = _mode;
            if (_mode.Id != "usb") Mode = Modes[0];
        }

        public void EndDecode()
        {
            if (_preDecodeMode == null) return;
            Mode = _preDecodeMode; _preDecodeMode = null;
        }

        public void TuneTo(long hz, bool sstv) { if (_connected) SetFrequency(hz / 1000.0); }

        // ----- bindable state -----
        public ListCollectionView Stations { get; }
        public ICommand ConnectCommand { get; }
        public ICommand DisconnectCommand { get; }
        public ICommand RefreshCommand { get; }
        public ICommand StepUpCommand { get; }
        public ICommand StepDownCommand { get; }
        public ICommand ZoomInCommand { get; }
        public ICommand ZoomOutCommand { get; }
        public ICommand GoToBandCommand { get; }
        public ICommand SetModeCommand { get; }
        public ICommand ConnectStationCommand { get; }
        public ICommand ClearSearchCommand { get; }
        public IReadOnlyList<double> Steps { get; } = new[] { 0.1, 0.5, 1, 5, 9, 10, 100 };

        public string Address
        {
            get => _address;
            set
            {
                if (!Set(ref _address, value)) return;
                _s.Address = value; OnPropertyChanged(nameof(ConnectedUrl));
                // a receiver that needed a password before gets it back
                if (!_connected && _s.PasswordFor(value) is { Length: > 0 } saved) Password = saved;
            }
        }
        // The station list highlights whichever row's Url matches this (empty while disconnected).
        public string ConnectedUrl => _connected ? _address : "";
        public string Password { get => _password; set => Set(ref _password, value); }
        public string StatusText { get => _status; private set => Set(ref _status, value); }
        public bool IsConnected { get => _connected; private set { if (Set(ref _connected, value)) { OnPropertyChanged(nameof(IsDisconnected)); OnPropertyChanged(nameof(StatusLabel)); OnPropertyChanged(nameof(SpectrumLabel)); OnPropertyChanged(nameof(ConnectedUrl)); } } }
        public bool IsDisconnected => !_connected;
        public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) OnPropertyChanged(nameof(StatusLabel)); } }
        public bool LoadingList { get => _loadingList; private set => Set(ref _loadingList, value); }
        public string StatusLabel => _connected ? Loc.T("Connesso", "Connected") + (_stationName.Length > 0 ? " · " + _stationName : "") : _busy ? Loc.T("Connessione…", "Connecting…") : Loc.T("Non connesso", "Not connected");
        public string AudioInfo { get => _audioInfo; private set { if (Set(ref _audioInfo, value)) OnPropertyChanged(nameof(SpectrumInfoText)); } }
        public string ListCountText => Loc.T($"{Stations.Count} ricevitori su {_all.Count}", $"{Stations.Count} receivers of {_all.Count}");

        public string Search { get => _search; set { if (Set(ref _search, value)) { _s.Search = value; Stations.Refresh(); OnPropertyChanged(nameof(ListCountText)); } } }
        public bool OnlyFreeSlots { get => _onlyFree; set { if (Set(ref _onlyFree, value)) { _s.OnlyFreeSlots = value; Stations.Refresh(); OnPropertyChanged(nameof(ListCountText)); } } }

        public string FrequencyText
        {
            get => _frequencyText;
            set
            {
                // Shown and parsed in MHz, like every other tab (SDR's VFO, TETRA) - it used to be raw kHz
                // here (e.g. "14074"), which was both hard to read and a trap: typing a frequency the way
                // every other tab expects it ("14.074") got silently read as 14.074 kHz instead of MHz.
                if (!double.TryParse((value ?? "").Replace(',', '.').Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz)) { OnPropertyChanged(); return; }
                SetFrequency(mhz * 1000);
            }
        }
        public double FrequencyKHz => _frequencyKHz;
        public long FrequencyHz => (long)Math.Round(_frequencyKHz * 1000);

        public KiwiMode Mode
        {
            get => _mode;
            set { if (value != null && Set(ref _mode, value)) { _s.Mode = value.Id; Retune(); OnPropertyChanged(nameof(PassbandLowHz)); OnPropertyChanged(nameof(PassbandHighHz)); OnPropertyChanged(nameof(SpectrumLabel)); OnPropertyChanged(nameof(FrequencyLabel)); } }
        }
        public double PassbandLowHz => _mode.LowCut;
        public double PassbandHighHz => _mode.HighCut;

        public double StepKHz { get => _stepKHz; set { if (value > 0 && Set(ref _stepKHz, value)) { _s.StepKHz = value; OnPropertyChanged(nameof(StepHz)); } } }
        public long StepHz => (long)Math.Round(_stepKHz * 1000);

        public int Zoom
        {
            get => _zoom;
            set { if (Set(ref _zoom, Math.Clamp(value, 0, 14))) { _s.Zoom = _zoom; OnPropertyChanged(nameof(ZoomText)); Retune(); ZoomChanged?.Invoke(); } }
        }
        public string ZoomText
        {
            get
            {
                var span = KiwiClient.FullBandKHz / Math.Pow(2, _zoom);
                return span >= 1000 ? $"{span / 1000:0.#} MHz" : span >= 10 ? $"{span:0} kHz" : $"{span:0.##} kHz";
            }
        }

        public int Volume { get => _volume; set { if (Set(ref _volume, value)) { _s.VolumePercent = value; ApplyVolume(); } } }
        public bool Muted { get => _muted; set { if (Set(ref _muted, value)) { _s.Muted = value; ApplyVolume(); } } }

        public double SignalDbm
        {
            get => _shownDbm;
            private set { if (Set(ref _shownDbm, value)) { OnPropertyChanged(nameof(SMeterReadingText)); OnPropertyChanged(nameof(SMeterDbmText)); } }
        }
        public bool SMeterActive => _connected;
        public string SMeterReadingText => SMeterActive ? SMeter.SText(_shownDbm, -73) : "–";
        public string SMeterDbmText => SMeterActive ? _shownDbm.ToString("0", CultureInfo.InvariantCulture).Replace('-', '−') + " dBm" : "";

        // "USB 7074"-style tag floating over the tuned-frequency marker on the spectrum/waterfall.
        public string SpectrumLabel => _connected ? $"{_mode.Label.ToUpperInvariant()} {_frequencyKHz:0}" : "";
        public string SpectrumInfoText => Loc.T("Spettro", "Spectrum") + (_audioInfo.Length > 0 ? " · " + _audioInfo : "");

        /// <summary>Raised on the UI thread for each waterfall row (centre/span in Hz, bins in dBm).</summary>
        public event Action<SpectrumRow>? RowReady;
        public event Action? ZoomChanged;

        // ----- station list -----
        private bool FilterStation(object o)
        {
            var r = (KiwiStationRow)o;
            if (_onlyFree && r.FreeSlots == 0) return false;
            var q = (_search ?? "").Trim();
            if (q.Length == 0) return true;
            foreach (var word in q.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (r.Name.IndexOf(word, StringComparison.CurrentCultureIgnoreCase) < 0 && r.Location.IndexOf(word, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                    r.Antenna.IndexOf(word, StringComparison.CurrentCultureIgnoreCase) < 0) return false;
            return true;
        }

        private async Task LoadDirectoryAsync(bool force)
        {
            LoadingList = true;
            try
            {
                var list = await Task.Run(() => _directory.LoadAsync(force, CancellationToken.None));
                _all = list.Select(s => new KiwiStationRow(s)).ToList();
                _dispatcher.Invoke(() =>
                {
                    Stations.CommandsReplace(_all);
                    OnPropertyChanged(nameof(ListCountText));
                });
            }
            catch (Exception ex)
            {
                AppLog.Write("Kiwi", "Elenco ricevitori non disponibile: " + ex.Message);
                _dispatcher.Invoke(() => StatusText = Loc.T("Elenco dei ricevitori non disponibile (", "Receiver list not available (") + ex.Message + Loc.T("): puoi comunque digitare un indirizzo.", "): you can still type an address."));
            }
            finally { LoadingList = false; }
        }

        // ----- connection -----
        public async Task ConnectAsync(string address)
        {
            if (_busy || _connected) return;
            if (string.IsNullOrWhiteSpace(address)) { StatusText = Loc.T("Inserisci l'indirizzo di un ricevitore (per esempio host:8073).", "Enter a receiver address (for example host:8073)."); return; }
            IsBusy = true;
            StatusText = Loc.T("Connessione a ", "Connecting to ") + address.Trim() + "…";
            var client = new KiwiClient();
            var cts = new CancellationTokenSource();
            try
            {
                client.Audio += OnAudio;
                client.WaterfallRow += OnWaterfallRow;
                client.Status += st => AppLog.Write("Kiwi", st);
                client.Closed += reason => _dispatcher.BeginInvoke(() => OnClosed(client, reason));
                _cts = cts;
                await client.ConnectAsync(address, _password, _frequencyKHz, _mode.Id, _mode.LowCut, _mode.HighCut, true, cts.Token);
                if (cts.IsCancellationRequested) { client.Dispose(); return; }

                _client = client;
                _player = new PcmAudioPlayer(client.AudioSampleRateHz, 1, 250);
                ApplyVolume();
                _audioBytes = 0; _audioStart = DateTime.UtcNow;
                PlayingSince = DateTime.UtcNow;
                client.SetWaterfallView(_zoom, _frequencyKHz);
                IsConnected = true;
                OnPropertyChanged(nameof(SMeterActive));
                var name = _stationName.Length > 0 ? _stationName : client.Version.Length > 0 ? "Kiwi v" + client.Version : address.Trim();
                StatusText = Loc.T("Connesso a ", "Connected to ") + name;
                AppLog.Write("Kiwi", $"Connesso a {address.Trim()} (v{client.Version}, {client.RxChannels} canali, audio {client.AudioSampleRateHz} Hz, cascata={client.HasWaterfall})");
                _s.Address = address.Trim();
                if (!string.IsNullOrEmpty(_password)) _s.RememberPassword(address, _password);      // it worked: keep it for the next time
                Save();
            }
            catch (Exception ex)
            {
                client.Dispose();
                StatusText = ex.Message;
                AppLog.Write("Kiwi", "Connessione non riuscita: " + ex.Message);
                AppMessageBox.Show(Application.Current?.MainWindow, ex.Message, "KiwiSDR", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally { IsBusy = false; _stationName = IsConnected ? _stationName : ""; }
        }

        private void OnClosed(KiwiClient client, string? reason)
        {
            if (!ReferenceEquals(client, _client)) return;
            TearDown();
            StatusText = reason ?? Loc.T("Connessione chiusa.", "Connection closed.");
        }

        public void Disconnect()
        {
            _cts?.Cancel();
            TearDown();
            StatusText = Loc.T("Disconnesso.", "Disconnected.");
        }

        private void TearDown()
        {
            SDRCrew.Desktop.Views.Spectrum.DigitalHub.Shared.SourceStopped(this);
            var c = _client; _client = null;
            try { c?.Dispose(); } catch { }
            var p = _player; _player = null;
            try { p?.Dispose(); } catch { }
            IsConnected = false;
            IsBusy = false;
            SignalDbm = -127;
            AudioInfo = "";
            OnPropertyChanged(nameof(SMeterActive));
            OnPropertyChanged(nameof(IsPlaying));
        }

        // ----- tuning -----
        public void SetFrequency(double khz)
        {
            khz = Math.Clamp(Math.Round(khz, 3), 1, 29_999);
            _frequencyKHz = khz;
            _s.FrequencyKHz = khz;
            _frequencyText = FormatFrequency(khz);
            OnPropertyChanged(nameof(FrequencyText));
            OnPropertyChanged(nameof(FrequencyKHz));
            OnPropertyChanged(nameof(FrequencyHz));
            OnPropertyChanged(nameof(SpectrumLabel));
            OnPropertyChanged(nameof(FrequencyLabel));
            Retune();
        }

        /// <summary>Tuning from the waterfall (click / drag).</summary>
        public void TuneToHz(long hz) => SetFrequency(hz / 1000.0);

        private void Retune()
        {
            var c = _client;
            if (c == null || !_connected) return;
            c.SetTune(_frequencyKHz, _mode.Id, _mode.LowCut, _mode.HighCut);
            c.SetWaterfallView(_zoom, _frequencyKHz);
            Save();
        }

        private static string FormatFrequency(double khz) => (khz / 1000).ToString("0.00000", CultureInfo.InvariantCulture);

        private void ApplyVolume()
        {
            var p = _player;
            if (p == null) return;
            p.Volume = _volume / 100f;
            p.Muted = _muted;
        }

        private void Save() => _store.Save(_s);

        // ----- streams -----
        private void OnAudio(short[] pcm, double rssi)
        {
            _latestDbm = rssi;
            var p = _player;
            if (p == null) return;
            var bytes = new byte[pcm.Length * 2];
            Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);   // little-endian shorts = 16-bit PCM
            _audioBytes += bytes.Length;
            p.Write(bytes, bytes.Length);
            SDRCrew.Desktop.Views.Spectrum.DigitalHub.Shared.Feed(this, bytes, _client?.AudioSampleRateHz ?? 12_000);   // decoded only while the digital window listens to this receiver
        }

        private void OnWaterfallRow(byte[] raw)
        {
            var c = _client;
            if (c == null) return;
            var bins = new double[raw.Length];
            for (var i = 0; i < raw.Length; i++) bins[i] = raw[i] - 255.0;   // dBm
            var row = new SpectrumRow(bins, (long)Math.Round(c.WaterfallCenterKHz * 1000), (int)Math.Round(c.WaterfallSpanKHz * 1000));
            _dispatcher.BeginInvoke(DispatcherPriority.Background, () => RowReady?.Invoke(row));
        }

        private void UiTick()
        {
            if (!_connected) return;
            SignalDbm = _latestDbm;
            var secs = (DateTime.UtcNow - _audioStart).TotalSeconds;
            if (secs > 1 && _client != null) AudioInfo = $"{_client.AudioSampleRateHz / 1000.0:0.#} kHz · {_audioBytes / 2 / secs:0} sps";
        }

        // ----- INowPlayingSource (Hi-Fi tab) -----
        public DateTime PlayingSince { get; private set; }
        public bool IsPlaying => _connected && _player != null;
        public PcmAudioPlayer? Player => _player;
        public bool? SquelchGate => null;
        public void StopPlayback() => Disconnect();
        public NowPlayingInfo Describe()
        {
            var mhz = (_frequencyKHz / 1000).ToString("0.000", CultureInfo.InvariantCulture);
            var station = _stationName.Length > 0 ? _stationName : _address;
            return new NowPlayingInfo(mhz + " MHz", "KiwiSDR · " + station, "KiwiSDR", _mode.Label, mhz + " MHz", _mode.Label, null, true, null);
        }
    }

    internal sealed class StationComparer : System.Collections.IComparer
    {
        public int Compare(object? x, object? y)
        {
            var a = (KiwiStationRow)x!; var b = (KiwiStationRow)y!;
            var an = Named(a.Location); var bn = Named(b.Location);
            if (an != bn) return an ? -1 : 1;
            return string.Compare(a.Location, b.Location, StringComparison.CurrentCultureIgnoreCase);
        }
        private static bool Named(string loc) => loc.Length > 0 && char.IsLetter(loc[0]);
    }

    internal static class ListCollectionViewExtensions
    {
        // ListCollectionView wraps the list it was created with: swap the content in place while keeping filter and sort
        public static void CommandsReplace(this ListCollectionView view, List<KiwiStationRow> items)
        {
            if (view.SourceCollection is List<KiwiStationRow> src)
            {
                src.Clear(); src.AddRange(items);
                view.Refresh();
            }
        }
    }
}
