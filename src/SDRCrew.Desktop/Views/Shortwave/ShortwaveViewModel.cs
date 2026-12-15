using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Shortwave
{
    // One schedule entry, ready for the results grid: names resolved from EiBi's codes, times in both UTC (as
    // published) and the user's local zone (what they'll actually be listening at), refreshed by RefreshOnAir()
    // every clock tick since "on air now" changes as time passes even while the list itself doesn't.
    public class ShortwaveResultRow : ObservableObject
    {
        private bool _onAir;

        public ShortwaveResultRow(ShortwaveBroadcast b, ShortwaveScheduleTable table)
        {
            Broadcast = b;
            FrequencyMHz = b.FrequencyKhz / 1000.0;
            Station = b.Station;
            Language = table.LanguageName(b.LanguageCode);
            Target = table.TargetName(b.TargetCode);
            Country = table.CountryName(b.CountryCode);
            Remarks = b.Remarks;
            DaysText = DaysLabel(b);
            UtcText = $"{b.StartMinutesUtc / 60:00}:{b.StartMinutesUtc % 60:00}–{(b.EndMinutesUtc % 1440) / 60:00}:{b.EndMinutesUtc % 1440 % 60:00} UTC";
            var localStart = DateTime.UtcNow.Date.AddMinutes(b.StartMinutesUtc).ToLocalTime();
            var localEnd = DateTime.UtcNow.Date.AddMinutes(b.EndMinutesUtc % 1440).ToLocalTime();
            LocalText = $"{localStart:HH:mm}–{localEnd:HH:mm}";
        }

        public ShortwaveBroadcast Broadcast { get; }
        public double FrequencyMHz { get; }
        public string FrequencyText => FrequencyMHz.ToString("0.000", CultureInfo.InvariantCulture);
        public string Station { get; }
        public string Language { get; }
        public string Target { get; }
        public string Country { get; }
        public string Remarks { get; }
        public string DaysText { get; }
        public string UtcText { get; }
        public string LocalText { get; }
        public bool OnAir { get => _onAir; private set => Set(ref _onAir, value); }
        private bool _isFavorite;
        public bool IsFavorite { get => _isFavorite; set => Set(ref _isFavorite, value); }

        public void RefreshOnAir(DateTime utcNow) => OnAir = Broadcast.IsOnAirAt(utcNow);

        private static string DaysLabel(ShortwaveBroadcast b)
        {
            if (b.Days.All(d => d)) return b.DaysRaw.Length == 0 ? Res.Strings.Shortwave_EveryDay : b.DaysRaw; // DaysRaw carries e.g. "irr"/"tent" when Days[] couldn't model it
            var names = Res.Strings.Shortwave_DayInitials; // Mon Tue Wed Thu Fri Sat Sun, one letter each
            return string.Concat(Enumerable.Range(0, 7).Select(i => b.Days[i] ? names[i] : '·'));
        }
    }

    public class ShortwaveViewModel : ObservableObject, INowPlayingSource
    {
        private readonly ModuleManager _manager;
        private readonly SpectrumEngine _engine;
        private readonly ShortwaveScheduleTable _schedule;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly ShortwaveSettingsStore _store = new();
        private readonly ShortwaveSettings _s;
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
        private string _searchStation, _searchLanguage;
        private bool _onAirNowOnly;

        public ShortwaveViewModel(ModuleManager manager, ShortwaveScheduleTable schedule, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Shortwave;
            _schedule = schedule;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _s = _store.Load();

            _frequencyHz = _s.FrequencyHz;
            _mode = _s.Mode;
            _gainIndex = NearestGainIndex(_s.ManualGainTenthsDb);
            _ppmText = _s.FrequencyCorrectionPpm.ToString(CultureInfo.InvariantCulture);
            _searchStation = _s.SearchStation;
            _searchLanguage = _s.SearchLanguage;
            _onAirNowOnly = _s.OnAirNowOnly;
            _running = _engine.IsRunning;

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_running && !_busy);
            StopCommand = new RelayCommand(Stop, () => _running);
            SMeterCalUpCommand = new RelayCommand(() => SMeterCalDb += 1);
            SMeterCalDownCommand = new RelayCommand(() => SMeterCalDb -= 1);
            TuneToResultCommand = new RelayCommand(p => { if (p is ShortwaveResultRow r) TuneTo(r.Broadcast.FrequencyHz); });
            foreach (var f in _s.Favorites) Favorites.Add(f);
            ToggleFavoriteCommand = new RelayCommand(p =>
            {
                if (p is not ShortwaveResultRow r) return;
                var existing = Favorites.FirstOrDefault(f => f.FrequencyHz == r.Broadcast.FrequencyHz && f.Name == r.Station);
                if (existing != null) RemoveFavorite(existing);
                else
                {
                    Favorites.Add(new ShortwaveFavorite { Name = r.Station, FrequencyHz = r.Broadcast.FrequencyHz });
                    _s.Favorites = Favorites.ToList();
                    Save();
                    RefreshFavoriteFlags();
                }
            });
            TuneFavoriteCommand = new RelayCommand(p => { if (p is ShortwaveFavorite f) TuneTo(f.FrequencyHz); });
            RemoveFavoriteCommand = new RelayCommand(p => { if (p is ShortwaveFavorite f) RemoveFavorite(f); });
            ClearSearchCommand = new RelayCommand(() => { SearchStation = ""; SearchLanguage = ""; });
            GoToBandCommand = new RelayCommand(p =>
            {
                if (p is not string label) return;
                var band = Bands.FirstOrDefault(b => b.Label == label);
                if (band.Label == null) return;
                TuneTo((band.StartHz + band.EndHz) / 2);
            });

            AllResults = _schedule.All.Select(b => new ShortwaveResultRow(b, _schedule)).ToList();
            Languages = AllResults.Select(r => r.Language).Distinct().OrderBy(l => l, StringComparer.CurrentCultureIgnoreCase).ToList();
            ResultsView = new ListCollectionView(AllResults) { Filter = FilterResult };
            foreach (var r in AllResults) r.RefreshOnAir(DateTime.UtcNow);
            RefreshFavoriteFlags();
            UpdateScheduleCommand = new RelayCommand(() => _ = SDRCrew.Desktop.Infrastructure.EibiUpdateCheck.RunManualAsync(Application.Current?.MainWindow));
            // a new season downloaded while the tab is open: the list is rebuilt from it
            _schedule.Changed += () => dispatcher.BeginInvoke(RefreshSchedule);

            _bandwidthHz = _s.BandwidthHz;
            _engine.SetBandwidth(_bandwidthHz);
            _engine.FineRowUpdated += OnEngineRow;
            _engine.SetSquelch(_s.SquelchPercent);
            PushSourceSettings();
            NowPlaying.Register(this);
            _ = LoadDevicesAsync();

            _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();
        }

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand SMeterCalUpCommand { get; }
        public ICommand SMeterCalDownCommand { get; }
        public ICommand TuneToResultCommand { get; }

        // ----- passband view: the receiver's bandwidth, set by dragging the edges -----
        private const int MinBandwidthHz = 100, MaxBandwidthHz = 250_000, BandwidthStepHz = 50;
        private int _bandwidthHz;
        private int BandwidthHz => _bandwidthHz > 0 ? _bandwidthHz : Demodulator.DefaultBandwidthHz(_mode);
        public double PassbandLowHz => _mode == DemodMode.Lsb ? -BandwidthHz : _mode == DemodMode.Usb ? 0 : -BandwidthHz / 2.0;
        public double PassbandHighHz => _mode == DemodMode.Lsb ? 0 : _mode == DemodMode.Usb ? BandwidthHz : BandwidthHz / 2.0;
        public string PassbandTitle => SDRCrew.Web.Loc.T("Banda passante", "Passband").ToUpperInvariant();
        public string PassbandHint => SDRCrew.Web.Loc.T("Trascina i bordi arancioni per allargare o stringere la banda e togliere i disturbi vicini al segnale.", "Drag the orange edges to widen or narrow the band and cut interference next to the signal.");
        public event Action<SpectrumRow>? RowReady;
        public event Action? Cleared;
        private volatile SpectrumRow? _pendingRow;
        private int _rowScheduled;

        public void SetPassbandEdge(bool high, double hz)
        {
            double bw;
            if (_mode == DemodMode.Usb) { if (!high) return; bw = hz; }
            else if (_mode == DemodMode.Lsb) { if (high) return; bw = -hz; }
            else bw = 2 * Math.Abs(hz);
            var v = Math.Clamp((int)(Math.Round(bw / BandwidthStepHz) * BandwidthStepHz), MinBandwidthHz, MaxBandwidthHz);
            if (v == BandwidthHz) return;
            _bandwidthHz = v;
            _s.BandwidthHz = v;
            _engine.SetBandwidth(v);
            Save();
            OnPropertyChanged(nameof(PassbandLowHz)); OnPropertyChanged(nameof(PassbandHighHz));
        }

        private void OnEngineRow(SpectrumRow row)
        {
            _pendingRow = row;
            if (Interlocked.Exchange(ref _rowScheduled, 1) == 1) return;
            _dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _rowScheduled, 0);
                var r = _pendingRow;
                if (r != null && _running) RowReady?.Invoke(r);
            });
        }
        public ICommand ToggleFavoriteCommand { get; }
        public ICommand TuneFavoriteCommand { get; }
        public ICommand RemoveFavoriteCommand { get; }
        public ObservableCollection<ShortwaveFavorite> Favorites { get; } = new();
        public bool HasFavorites => Favorites.Count > 0;
        public bool NoFavorites => Favorites.Count == 0;
        public string FavoritesTitle => SDRCrew.Web.Loc.T("Preferiti", "Favourites").ToUpperInvariant();
        public string FavoritesEmpty => SDRCrew.Web.Loc.T("Premi la stella accanto a una stazione dell'elenco per aggiungerla qui; un clic la sintonizza.", "Press the star next to a station in the list to add it here; one click tunes it.");

        private void RefreshFavoriteFlags()
        {
            foreach (var r in AllResults)
                r.IsFavorite = Favorites.Any(f => f.FrequencyHz == r.Broadcast.FrequencyHz && f.Name == r.Station);
            OnPropertyChanged(nameof(HasFavorites)); OnPropertyChanged(nameof(NoFavorites));
        }

        private void RemoveFavorite(ShortwaveFavorite f)
        {
            Favorites.Remove(f);
            _s.Favorites = Favorites.ToList();
            Save();
            RefreshFavoriteFlags();
        }
        public ICommand ClearSearchCommand { get; }
        public ICommand GoToBandCommand { get; }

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
        public double SMeterS9Dbm => -73; // shortwave broadcast is always below 30 MHz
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
        public string[] SampleRates { get; } = { "2.048 MS/s", "1.024 MS/s" };
        public int SampleRateIndex
        {
            get => _s.SampleRateIndex;
            set { if (_s.SampleRateIndex != value && value is 0 or 1) { _s.SampleRateIndex = value; OnPropertyChanged(); _engine.ReceiveRateHz = value == 1 ? 1_024_000 : 2_048_000; Save(); } }
        }
        public string SampleRateLabel => SDRCrew.Web.Loc.T("Frequenza di campionamento", "Sample rate");
        public string SampleRateNote => SDRCrew.Web.Loc.T("1,024 MS/s: meno traffico USB e meno lavoro per il PC, ma la finestra di spettro è larga la metà. Vale dal prossimo avvio della scheda (ferma e riavvia). Non provato dal vivo.", "1.024 MS/s: less USB traffic and less work for the PC, but the spectrum window is half as wide. Takes effect when the tab is next started (stop and start again). Not tested live.");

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
        public string StatusLabel => _running ? Res.Strings.Shortwave_Listening : _statusText;

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _s.DeviceIndex = value.Index; Save(); } }
        }

        public long FrequencyHz
        {
            get => _frequencyHz;
            set { if (Set(ref _frequencyHz, value)) OnPropertyChanged(nameof(FrequencyLabel)); }
        }

        public DemodMode Mode
        {
            get => _mode;
            set { if (Set(ref _mode, value)) { OnPropertyChanged(nameof(FrequencyLabel)); OnPropertyChanged(nameof(PassbandLowHz)); OnPropertyChanged(nameof(PassbandHighHz)); } }
        }

        public string FrequencyLabel => $"{(_frequencyHz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture)} MHz · {_mode.ToString().ToUpperInvariant()}";

        // ----- band presets: the standard shortwave broadcast meter bands (same ranges short-wave.info itself lists) -----
        public sealed record BandPreset(string Label, long StartHz, long EndHz);
        public static readonly BandPreset[] Bands =
        {
            new("120m", 2_300_000, 2_500_000), new("90m", 3_200_000, 3_400_000), new("75m", 3_900_000, 4_050_000),
            new("60m", 4_700_000, 5_100_000), new("49m", 5_800_000, 6_300_000), new("41m", 7_200_000, 7_600_000),
            new("31m", 9_300_000, 9_995_000), new("25m", 11_500_000, 12_200_000), new("22m", 13_500_000, 13_900_000),
            new("19m", 15_000_000, 15_900_000), new("16m", 17_400_000, 17_995_000), new("15m", 18_800_000, 19_100_000),
            new("13m", 21_450_000, 21_995_000), new("11m", 25_500_000, 26_200_000),
        };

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

        // ----- station search (EiBi schedule - see ShortwaveSchedule.cs) -----
        public System.Collections.Generic.List<ShortwaveResultRow> AllResults { get; }
        public System.Collections.Generic.List<string> Languages { get; private set; }
        public ListCollectionView ResultsView { get; private set; }
        public System.Windows.Input.ICommand UpdateScheduleCommand { get; }
        public string UpdateScheduleText => SDRCrew.Web.Loc.T("Aggiorna l'elenco", "Update the list");
        public string UpdateScheduleTip => SDRCrew.Web.Loc.T("Scarica da eibispace.de l'elenco della stagione in corso (estiva o invernale), se il tuo è di un'altra stagione.", "Downloads from eibispace.de the schedule of the current season (summer or winter), if yours is of another season.");

        private void RefreshSchedule()
        {
            AllResults.Clear();
            AllResults.AddRange(_schedule.All.Select(b => new ShortwaveResultRow(b, _schedule)));
            Languages = AllResults.Select(r => r.Language).Distinct().OrderBy(l => l, StringComparer.CurrentCultureIgnoreCase).ToList();
            ResultsView = new ListCollectionView(AllResults) { Filter = FilterResult };
            foreach (var r in AllResults) r.RefreshOnAir(DateTime.UtcNow);
            OnPropertyChanged(nameof(Languages)); OnPropertyChanged(nameof(ResultsView)); OnPropertyChanged(nameof(ScheduleSourceText)); OnPropertyChanged(nameof(ResultCountText));
        }
        public string ScheduleSourceText => (_schedule.SourceDate is { } d
            ? string.Format(CultureInfo.CurrentCulture, Res.Strings.Shortwave_ScheduleSourceWithDate, d, AllResults.Count.ToString("N0", CultureInfo.CurrentCulture))
            : string.Format(CultureInfo.CurrentCulture, Res.Strings.Shortwave_ScheduleSourceNoDate, AllResults.Count.ToString("N0", CultureInfo.CurrentCulture)))
            + (_schedule.Season is { } season ? " · " + SDRCrew.Web.Loc.T("stagione ", "season ") + season.ToUpperInvariant() : "");

        public string SearchStation
        {
            get => _searchStation;
            set { if (Set(ref _searchStation, value ?? "")) { _s.SearchStation = _searchStation; Save(); ResultsView.Refresh(); OnPropertyChanged(nameof(ResultCountText)); } }
        }

        public string SearchLanguage
        {
            get => _searchLanguage;
            set { if (Set(ref _searchLanguage, value ?? "")) { _s.SearchLanguage = _searchLanguage; Save(); ResultsView.Refresh(); OnPropertyChanged(nameof(ResultCountText)); } }
        }

        public bool OnAirNowOnly
        {
            get => _onAirNowOnly;
            set { if (Set(ref _onAirNowOnly, value)) { _s.OnAirNowOnly = value; Save(); ResultsView.Refresh(); OnPropertyChanged(nameof(ResultCountText)); } }
        }

        public string ResultCountText => string.Format(CultureInfo.CurrentCulture, Res.Strings.Shortwave_ResultCount, ResultsView.Cast<object>().Count().ToString("N0", CultureInfo.CurrentCulture));

        private bool FilterResult(object o)
        {
            var r = (ShortwaveResultRow)o;
            if (_onAirNowOnly && !r.OnAir) return false;
            if (_searchLanguage.Length > 0 && !string.Equals(r.Language, _searchLanguage, StringComparison.CurrentCultureIgnoreCase)) return false;
            if (_searchStation.Length > 0 && !r.Station.Contains(_searchStation, StringComparison.CurrentCultureIgnoreCase)) return false;
            return true;
        }

        private void TuneTo(long hz)
        {
            FrequencyHz = hz;
            Mode = DemodMode.Am;
            OnVfoChanged(hz, hz, "A");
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
                _manager.RetuneShortwave(_frequencyHz);
                _manager.SetShortwaveAudioMode(_mode);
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

                await _manager.StartShortwaveAsync(device, _frequencyHz, _mode);

                CreatePlayer();
                var (id, reader) = _engine.SubscribeAudio();
                _subscription = id;
                _ = Task.Run(() => PumpAsync(reader));

                _running = true;
                PlayingSince = DateTime.UtcNow;
                _statusText = Res.Strings.Shortwave_Listening;
            }
            catch (Exception ex)
            {
                _statusText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message);
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Shortwave_StartupErrorDialog, ex.Message), Res.Strings.Shortwave_Title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                try { _manager.StopShortwave(); } catch { }
                DisposePlayer();
            }
            finally { _busy = false; }
            RaiseRunning();
            _ = LoadDevicesAsync();
        }

        private void Stop()
        {
            try { _manager.StopShortwave(); } catch { }
            _engine.UnsubscribeAudio(_subscription);
            DisposePlayer();
            Cleared?.Invoke();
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
                try { _manager.StopShortwave(); } catch { }
                _running = false;
                _statusText = Res.Strings.Common_StreamLost;
                RaiseRunning();
            }
            if (_running) UpdateSignal();
            OnPropertyChanged(nameof(AudioInfo));
            OnPropertyChanged(nameof(SMeterActive));
            OnPropertyChanged(nameof(SMeterReadingText)); OnPropertyChanged(nameof(SMeterDbmText));

            var now = DateTime.UtcNow;
            foreach (var r in AllResults) r.RefreshOnAir(now);
            if (_onAirNowOnly) { ResultsView.Refresh(); OnPropertyChanged(nameof(ResultCountText)); }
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
            return new NowPlayingInfo(mhz + " MHz", string.Format(CultureInfo.InvariantCulture, Res.Strings.Shortwave_NowPlaying, mode),
                string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_SourceLabel, Res.Strings.Shortwave_Title), mode, mhz + " MHz", mode, null, true, null);
        }

        private void PushSourceSettings()
        {
            _engine.ReceiveRateHz = _s.SampleRateIndex == 1 ? 1_024_000 : 2_048_000;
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
