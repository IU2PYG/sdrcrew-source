using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Hfdl;
using SDRCrew.Web.Services.Sonde;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Hfdl
{
    public record HfdlSourceOption(string Label, int Mode);

    public class HfdlMessageItem
    {
        public HfdlMessageItem(HfdlMessage m) { Message = m; }
        public HfdlMessage Message { get; }
        public bool IsBeacon => Message.Type == "Squitter";
        public string TimeText => Message.TimeUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string FrequencyText => Message.FrequencyKHz.ToString("0", CultureInfo.InvariantCulture);
        public string SourceText => Message.SrcName.Length > 0 ? Message.SrcName : (Message.FromAircraft && Message.Flight.Length > 0 ? Message.Flight : Message.Icao.Length > 0 && Message.FromAircraft ? Message.Icao : (Message.SrcId?.ToString(CultureInfo.InvariantCulture) ?? ""));
        public string DestText => Message.DstName.Length > 0 ? Message.DstName : (!Message.FromAircraft && Message.Flight.Length > 0 ? Message.Flight : Message.Icao.Length > 0 && !Message.FromAircraft ? Message.Icao : (Message.DstId?.ToString(CultureInfo.InvariantCulture) ?? ""));
        public string SummaryText => Message.AcarsText.Length > 0 ? Message.Summary + " · " + Message.AcarsText.Replace('\r', ' ').Replace('\n', ' ') : Message.Summary;
    }

    public class HfdlViewModel : ObservableObject
    {
        private const int MaxMessages = 1000;

        private readonly ModuleManager _manager;
        private readonly HfdlEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly HfdlSettings _settings;
        private readonly HashSet<string> _aircraft = new();
        private readonly DispatcherTimer _clock;

        private DeviceInfo? _selectedDevice;
        private HfdlBand _selectedBand;
        private HfdlSourceOption _selectedSource;
        private HfdlMessageItem? _selected;
        private string _ppmText;
        private int _gainIndex;
        private bool _wasRunning;
        private bool _hideBeacons;
        private int _beaconCount;
        private double _level;

        public HfdlViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Hfdl;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            Details = new Views.Adsb.AircraftDetails(dispatcher);
            Plot = AirPlotHub.Shared?.Hfdl ?? new AirPlot("HFDL", "", null, null);
            Plot.Picked += OnPlotPicked;
            _settings = _engine.SettingsStore.Load();

            Bands = HfdlBand.All;
            _selectedBand = Bands[Math.Clamp(_settings.BandIndex, 0, Bands.Count - 1)];
            Sources = new List<HfdlSourceOption>
            {
                new(Loc.T("Campionamento diretto, ingresso Q (dongle senza convertitore)", "Direct sampling, Q input (dongle without upconverter)"), 2),
                new(Loc.T("Campionamento diretto, ingresso I", "Direct sampling, I input"), 1),
                new(Loc.T("Sintonizzatore (RTL-SDR Blog V4 / con convertitore)", "Tuner (RTL-SDR Blog V4 / with upconverter)"), 0),
            };
            _selectedSource = Sources.FirstOrDefault(o => o.Mode == _settings.DirectSamplingMode) ?? Sources[0];
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_settings.GainTenthsDb);

            MessagesView = new ListCollectionView(Messages)
            {
                Filter = o =>
                {
                    var it = (HfdlMessageItem)o;
                    if (_hideBeacons && it.IsBeacon) return false;
                    var q = _search.Trim();
                    if (q.Length == 0) return true;
                    var m = it.Message;
                    return m.Icao.Contains(q, StringComparison.OrdinalIgnoreCase) || m.Flight.Contains(q, StringComparison.OrdinalIgnoreCase)
                           || m.Registration.Contains(q, StringComparison.OrdinalIgnoreCase) || it.SourceText.Contains(q, StringComparison.OrdinalIgnoreCase)
                           || it.DestText.Contains(q, StringComparison.OrdinalIgnoreCase) || it.SummaryText.Contains(q, StringComparison.OrdinalIgnoreCase);
                },
            };

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopHfdl(), () => _engine.IsRunning);
            ClearCommand = new RelayCommand(Clear);

            _wasRunning = _engine.IsRunning;
            _engine.MessageDecoded += m => _dispatcher.BeginInvoke(() => OnMessage(m));
            _engine.StatusChanged += () => _dispatcher.BeginInvoke(OnStatusChanged);

            _ = LoadDevicesAsync();
            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, __) =>
            {
                Level = _engine.IsRunning ? _engine.Level : 0;
                if (_wasRunning && !_engine.IsRunning) OnStatusChanged();
            }, dispatcher);
            _clock.Start();
        }

        // labels (the tab's own texts; chosen with the interface language at start-up)
        public string TitleText => Loc.T("HFDL · collegamento dati degli aerei", "HFDL · airliner data link");
        public string SubtitleText => Loc.T("Aerei di linea e stazioni a terra sulle onde corte, 3-22 MHz", "Airliners and ground stations on shortwave, 3-22 MHz");
        public string BandLabel => Loc.T("Banda", "Band");
        public string SourceLabel => Loc.T("Ingresso HF", "HF input");
        public string TimeLabel => Loc.T("UTC", "UTC");
        public string FromLabel => Loc.T("Da", "From");
        public string ToLabel => Loc.T("A", "To");
        public string TypeLabel => Loc.T("Tipo", "Type");
        public string DetailsLabel => Loc.T("Contenuto", "Content");
        public string MessagesLabel => Loc.T("Messaggi", "Messages");
        public string AircraftLabel => Loc.T("Aerei", "Aircraft");
        public string HintText => Loc.T(
            "Ogni banda raccoglie tutti i canali HFDL insieme. Servono un'antenna per onde corte e, con un dongle senza convertitore, il campionamento diretto: i segnali sono deboli e a 8 bit si perdono facilmente. Di sera e di notte si sente di più. I messaggi ACARS in chiaro (meteo, posizioni, richieste di rotta) compaiono nel contenuto.",
            "Each band takes all of its HFDL channels at once. You need a shortwave antenna and, on a dongle without an upconverter, direct sampling: the signals are weak and easily lost at 8 bits. There is more to hear in the evening and at night. Plain ACARS messages (weather, positions, route requests) show up in the content.");
        public string EmptyText => Loc.T("Nessun messaggio ricevuto. Lascia in ascolto qualche minuto: le stazioni a terra trasmettono un segnale ogni 32 secondi.", "No message received. Leave it listening for a few minutes: ground stations send a beacon every 32 seconds.");
        public string HideBeaconsText => string.Format(CultureInfo.InvariantCulture, Loc.T("Nascondi i segnali delle stazioni ({0})", "Hide ground station beacons ({0})"), _beaconCount);

        public IReadOnlyList<HfdlBand> Bands { get; }
        public IReadOnlyList<HfdlSourceOption> Sources { get; }
        public ObservableCollection<HfdlMessageItem> Messages { get; } = new();
        public ListCollectionView MessagesView { get; }
        public ObservableCollection<DeviceInfo> Devices { get; } = new();

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ClearCommand { get; }

        public bool IsLive => _engine.IsRunning;
        public string StatusLabel => _engine.IsRunning ? Res.Strings.Common_ReceptionActive
            : _engine.LastError != null ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, _engine.LastError) : Res.Strings.Common_NotStarted;
        public double Level { get => _level; private set => Set(ref _level, value); }
        public int MessageCount => Messages.Count;
        public int AircraftCount => _aircraft.Count;
        public bool NoMessages => Messages.Count == 0 || (_hideBeacons && Messages.All(x => x.IsBeacon));

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _settings.DeviceIndex = value.Index; Save(); } }
        }

        public HfdlBand SelectedBand
        {
            get => _selectedBand;
            set { if (value != null && Set(ref _selectedBand, value)) { _settings.BandIndex = Bands.ToList().IndexOf(value); Save(); } }
        }

        public HfdlSourceOption SelectedSource
        {
            get => _selectedSource;
            set { if (value != null && Set(ref _selectedSource, value)) { _settings.DirectSamplingMode = value.Mode; Save(); } }
        }

        public bool TunerAgc
        {
            get => _settings.GainAuto;
            set
            {
                if (_settings.GainAuto == value) return;
                _settings.GainAuto = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GainEnabled));
                Save();
            }
        }

        public bool GainEnabled => !TunerAgc;
        public int GainMax => SpectrumEngine.TunerGainStepsTenthsDb.Length - 1;

        public int GainIndex
        {
            get => _gainIndex;
            set
            {
                if (!Set(ref _gainIndex, Math.Clamp(value, 0, GainMax))) return;
                _settings.GainTenthsDb = SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex];
                OnPropertyChanged(nameof(GainLabel));
                Save();
            }
        }

        public string GainLabel => (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";

        public bool RtlAgc
        {
            get => _settings.RtlAgc;
            set { if (_settings.RtlAgc != value) { _settings.RtlAgc = value; OnPropertyChanged(); Save(); } }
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

        public string PpmText
        {
            get => _ppmText;
            set { if (Set(ref _ppmText, value ?? "") && int.TryParse(_ppmText.Trim(), out var p)) { _settings.PpmError = Math.Clamp(p, -200, 200); Save(); } }
        }

        private string _search = "";
        public string Search { get => _search; set { if (Set(ref _search, value ?? "")) { MessagesView.Refresh(); OnPropertyChanged(nameof(HasSearch)); OnPropertyChanged(nameof(NoMessages)); } } }
        public string SearchTip => SDRCrew.Web.Loc.T("Cerca per aereo, volo, stazione o testo", "Search by aircraft, flight, station or text");

        public bool HideBeacons
        {
            get => _hideBeacons;
            set { if (Set(ref _hideBeacons, value)) { MessagesView.Refresh(); OnPropertyChanged(nameof(NoMessages)); } }
        }

        public HfdlMessageItem? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                _pickedKey = null; _detailOpen = value != null;
                OnPropertyChanged(nameof(DetailOpen)); OnPropertyChanged(nameof(HasAircraft));
                OnPropertyChanged(nameof(HasSelection)); OnPropertyChanged(nameof(SelectionTitle)); OnPropertyChanged(nameof(SelectionText));
                // ground station beacons name no aircraft: nothing to look up
                var m = value?.Message;
                Details.LoadFor(m?.Registration, m == null || m.Type == "Squitter" ? null : m.Icao);
                Plot.Focus(m == null || m.Type == "Squitter" ? null : AirPlotHub.KeyOf(m));
            }
        }


        // ----- the aircraft picked on the map, the message panel under it, the search filter -----
        private string? _pickedKey;
        private bool _detailOpen;
        /// <summary>An aircraft to show in the aircraft card: the one of the selected message, or the one clicked on the map.</summary>
        public bool HasAircraft => _selected != null || _pickedKey != null;
        /// <summary>The message panel under the map: opened by choosing a message in the list, closed with its X.</summary>
        public bool DetailOpen => _detailOpen && _selected != null;
        public bool HasSearch => _search.Length > 0;
        public string SearchClearTip => SDRCrew.Web.Loc.T("Elimina il filtro", "Remove the filter");
        public string DetailCloseTip => SDRCrew.Web.Loc.T("Chiudi il messaggio", "Close the message");
        private RelayCommand? _closeDetailCommand, _clearSearchCommand;
        public System.Windows.Input.ICommand CloseDetailCommand => _closeDetailCommand ??= new RelayCommand(() => { _detailOpen = false; OnPropertyChanged(nameof(DetailOpen)); });
        public System.Windows.Input.ICommand ClearSearchCommand => _clearSearchCommand ??= new RelayCommand(() => Search = "");

        // clicking an aircraft on the map: its card, and the list of messages filtered to it (the X of the search box removes the filter)
        private void OnPlotPicked(PlotAircraft a)
        {
            _pickedKey = a.Key; _detailOpen = false;
            var msg = Messages.FirstOrDefault(x => string.Equals(AirPlotHub.KeyOf(x.Message), a.Key, StringComparison.OrdinalIgnoreCase));
            Details.LoadFor(msg?.Message.Registration, a.Key);
            Search = a.Key;
            OnPropertyChanged(nameof(DetailOpen)); OnPropertyChanged(nameof(HasAircraft));
        }

        public Views.Adsb.AircraftDetails Details { get; }

        /// <summary>The airliners whose reports carried a position, on a map.</summary>
        public AirPlot Plot { get; }

        public bool HasSelection => _selected != null;
        public string SelectionTitle => _selected == null ? "" : $"{_selected.SourceText} → {_selected.DestText}  ·  {_selected.Message.Type}";

        public string SelectionText
        {
            get
            {
                if (_selected == null) return "";
                var m = _selected.Message; var inv = CultureInfo.InvariantCulture;
                var sb = new StringBuilder();
                if (m.AcarsText.Length > 0) { sb.AppendLine(DetailsLabel.ToUpperInvariant()); sb.AppendLine(m.AcarsText); sb.AppendLine(); }
                sb.AppendLine(Res.Strings.Acars_Technical.ToUpperInvariant());
                sb.AppendLine($"{Res.Strings.Acars_Time}: {m.TimeUtc.ToString("dd/MM/yyyy HH:mm:ss", inv)} UTC   {m.FrequencyKHz.ToString("0.0", inv)} kHz   {m.BitRate} bit/s");
                sb.AppendLine($"{FromLabel}: {m.SrcType} {_selected.SourceText}   {ToLabel}: {m.DstType} {_selected.DestText}");
                if (m.Icao.Length > 0) sb.AppendLine($"ICAO: {m.Icao}");
                if (m.Flight.Length > 0) sb.AppendLine($"{Loc.T("Volo", "Flight")}: {m.Flight}");
                if (m.HasPosition) sb.AppendLine($"{Res.Strings.Aprs_Position}: {m.Latitude!.Value.ToString("0.0000", inv)}, {m.Longitude!.Value.ToString("0.0000", inv)}");
                if (m.SigLevel is double sl) sb.AppendLine($"{Loc.T("Livello", "Level")}: {sl.ToString("0.0", inv)} dB   {Loc.T("Rumore", "Noise")}: {(m.NoiseLevel ?? 0).ToString("0.0", inv)} dB");
                if (m.Type == "Squitter") sb.AppendLine(m.Summary);
                return sb.ToString().TrimEnd();
            }
        }

        private void Save() => _engine.SettingsStore.Save(_settings);

        public void AddMessage(HfdlMessage m) => OnMessage(m);

        private void OnMessage(HfdlMessage m)
        {
            var item = new HfdlMessageItem(m);
            if (item.IsBeacon) { _beaconCount++; OnPropertyChanged(nameof(HideBeaconsText)); }
            Messages.Insert(0, item);
            while (Messages.Count > MaxMessages) Messages.RemoveAt(Messages.Count - 1);
            if (m.FromAircraft && m.Icao.Length > 0) _aircraft.Add(m.Icao);
            OnPropertyChanged(nameof(MessageCount)); OnPropertyChanged(nameof(AircraftCount)); OnPropertyChanged(nameof(NoMessages));
        }

        private void Clear()
        {
            Messages.Clear(); _aircraft.Clear(); _beaconCount = 0; Selected = null; Plot.Clear();
            OnPropertyChanged(nameof(HideBeaconsText)); OnPropertyChanged(nameof(MessageCount)); OnPropertyChanged(nameof(AircraftCount)); OnPropertyChanged(nameof(NoMessages));
        }

        private async System.Threading.Tasks.Task StartAsync()
        {
            try { await LoadDevicesAsync(); await _manager.StartHfdlAsync(_selectedDevice?.Index ?? _settings.DeviceIndex); }   // fresh receiver list: it is only refilled on status changes, so a swapped dongle left the old index
            catch (Exception ex)
            {
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Loc.T("Impossibile avviare HFDL: {0}", "Could not start HFDL: {0}"), ex.Message), "HFDL", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            OnStatusChanged();
        }

        private void OnStatusChanged()
        {
            _wasRunning = _engine.IsRunning;
            OnPropertyChanged(nameof(IsLive)); OnPropertyChanged(nameof(StatusLabel));
            CommandManager.InvalidateRequerySuggested();
            _ = LoadDevicesAsync();
        }

        private async System.Threading.Tasks.Task LoadDevicesAsync()
        {
            var busy = _manager.GetAssignments().Keys.ToHashSet();
            busy.UnionWith(RtlTcpHub.Instance.HeldDevices);
            var list = await _enumerator.EnumerateAsync(busy);
            _dispatcher.Invoke(() =>
            {
                Devices.Clear();
                foreach (var d in list) Devices.Add(d);
                _selectedDevice = DevicePicker.Pick(Devices, _settings.DeviceIndex);
                OnPropertyChanged(nameof(SelectedDevice));
            });
        }

        // ----- demo (dev aid): a real squitter decoded from a recording (Shannon, 8942 kHz) and a made-up aircraft report -----
        public void LoadDemo()
        {
            const string beacon = "{\"hfdl\":{\"app\":{\"name\":\"dumphfdl\",\"ver\":\"1.7.0\"},\"t\":{\"sec\":1791233208,\"usec\":969226},\"freq\":8942000,\"bit_rate\":300,\"sig_level\":-13.75,\"noise_level\":-23.8,\"freq_skew\":34.87,\"slot\":\"S\",\"spdu\":{\"err\":false,\"src\":{\"type\":\"Ground station\",\"id\":7,\"name\":\"Shannon, Ireland\"},\"gs_status\":[{\"gs\":{\"type\":\"Ground station\",\"id\":7,\"name\":\"Shannon, Ireland\"},\"utc_sync\":true,\"freqs\":[{\"id\":2,\"freq\":8942.0}]},{\"gs\":{\"type\":\"Ground station\",\"id\":4,\"name\":\"Riverhead, New York\"},\"utc_sync\":true,\"freqs\":[{\"id\":0,\"freq\":21931.0},{\"id\":3,\"freq\":11387.0}]}]}}}";
            if (HfdlEngine.Parse(beacon) is { } b) AddMessage(b);
            foreach (var (icao, flight, lat, lon) in new[] { ("4840D6", "KLM605", 52.1, -25.4), ("3C6525", "DLH401", 58.3, -38.9), ("406A7B", "BAW112", 49.6, -31.2) })
            {
                var m = new HfdlMessage { TimeUtc = DateTime.UtcNow, FrequencyKHz = 8942, BitRate = 300, SrcType = "Aircraft", Icao = icao, Flight = flight, Type = "Performance data", Latitude = lat, Longitude = lon, Summary = "demo" };
                AddMessage(m); AirPlotHub.Shared?.Feed(m);
            }
            Selected = Messages.FirstOrDefault();
        }
    }
}
