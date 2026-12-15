using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Vor;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Vor
{
    public class NavStationItem : ObservableObject
    {
        public NavStation Station { get; }
        public NavStationItem(NavStation s) { Station = s; }
        public double Mhz => Station.Mhz;
        public string FrequencyText => Station.Mhz.ToString("0.00", CultureInfo.InvariantCulture);
        public string KindText => Station.Kind switch { NavSignal.Vor => "VOR", NavSignal.Localizer => "ILS LOC", _ => Loc.T("sconosciuta", "unknown") };
        public string IdentText => Station.Ident;
        public string ReadingText => Station.Kind switch
        {
            NavSignal.Vor => Station.RadialDeg is double r ? r.ToString("000", CultureInfo.InvariantCulture) + "°" : "",
            NavSignal.Localizer => Station.DdmPercent.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " %",
            _ => "",
        };
        public string LevelText => Station.CarrierToNoiseDb.ToString("0", CultureInfo.InvariantCulture) + " dB";
        public void Refresh() => OnPropertyChanged(string.Empty);
    }

    public class VorViewModel : ObservableObject
    {
        private readonly ModuleManager _manager;
        private readonly VorEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly VorSettings _settings;

        private DeviceInfo? _selectedDevice;
        private string _frequencyText;
        private string _ppmText;
        private int _gainIndex;
        private NavReport? _report;
        private string _scanText = "";
        private NavStationItem? _selectedStation;

        public VorViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Vor;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _settings = _engine.SettingsStore.Load();
            _frequencyText = _settings.FrequencyMHz.ToString("0.00", CultureInfo.InvariantCulture);
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_settings.GainTenthsDb);

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopVor(), () => _engine.IsRunning);
            ScanCommand = new RelayCommand(StartScan, () => _engine.IsRunning && !_engine.IsScanning);
            RefreshDevicesCommand = new RelayCommand(() => _ = LoadDevicesAsync());

            _engine.ReportUpdated += r => _dispatcher.BeginInvoke(() => OnReport(r));
            _engine.StatusChanged += () => _dispatcher.BeginInvoke(OnStatusChanged);
            _engine.ScanProgress += s => _dispatcher.BeginInvoke(() => { ScanText = s; });
            _engine.ScanFinished += () => _dispatcher.BeginInvoke(RefreshStations);
            RefreshStations();
            _ = LoadDevicesAsync();
        }

        public ObservableCollection<DeviceInfo> Devices { get; } = new();
        public ObservableCollection<NavStationItem> Stations { get; } = new();
        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ScanCommand { get; }
        public ICommand RefreshDevicesCommand { get; }

        public bool IsLive => _engine.IsRunning;
        public bool IsScanning => _engine.IsScanning;
        // texts of the tab (Italian / English; other languages through the translation table)
        public string TitleText => Loc.T("VOR / ILS · Radioassistenze", "VOR / ILS · Radio navigation aids");
        public string SubtitleText => Loc.T("Radiofari VOR e localizzatori ILS (108-118 MHz): identificativo, radiale, posizione rispetto all'asse pista", "VOR beacons and ILS localizers (108-118 MHz): identifier, radial, position relative to the runway centre line");
        public string ScanButtonText => Loc.T("Cerca stazioni", "Search stations");
        public string StationsTitleText => Loc.T("STAZIONI TROVATE", "STATIONS FOUND");
        public string ColKindText => Loc.T("Tipo", "Type");
        public string ColIdentText => Loc.T("Ident", "Ident");
        public string ColReadingText => Loc.T("Lettura", "Reading");
        public string ColLevelText => Loc.T("Livello", "Level");
        public string ChannelTitleText => Loc.T("CANALE", "CHANNEL");
        public string FrequencyLabelText => Loc.T("Frequenza (MHz, 108,00 - 117,95)", "Frequency (MHz, 108.00 - 117.95)");
        public string IlsHintText => Loc.T("Dai 108,10 ai 111,95 MHz le frequenze con il decimo dispari (108,10, 108,15, 108,30...) sono di solito localizzatori ILS; tutte le altre sono VOR.", "From 108.10 to 111.95 MHz the frequencies with an odd tenth (108.10, 108.15, 108.30...) are usually ILS localizers; all the others are VOR.");
        public string ScanHintText => Loc.T("Con «Cerca stazioni» il programma passa in rassegna tutta la banda e controlla ogni portante trovata (circa un minuto).", "With \"Search stations\" the program sweeps the whole band and checks every carrier it finds (about a minute).");
        public string DongleLabelText => Loc.T("Dongle", "Dongle");
        public string HowToReadText => Loc.T("Come si legge: il VOR trasmette due segnali a 30 Hz; la differenza di fase tra i due dà la radiale, cioè la direzione dalla stazione verso di te rispetto al nord magnetico (qui in gradi). Il localizzatore ILS trasmette due toni, 90 e 150 Hz: se sono uguali sei sull'asse della pista, se prevale il 90 Hz sei a sinistra, se prevale il 150 Hz a destra (visto in avvicinamento). L'identificativo è in Morse (1020 Hz), ripetuto circa ogni 30 secondi: ci vuole un po' per leggerlo. Solo ricezione. Radiale e posizione rispetto all'asse sono provate solo con segnali simulati: non usarle per navigare.", "How to read it: the VOR sends two 30 Hz signals; the phase difference between them gives the radial, that is the direction from the station to you relative to magnetic north (here in degrees). The ILS localizer sends two tones, 90 and 150 Hz: if they are equal you are on the runway centre line, if 90 Hz prevails you are on the left, if 150 Hz prevails on the right (seen on approach). The identifier is in Morse (1020 Hz), repeated about every 30 seconds: it takes a while to read it. Receive only. Radial and position relative to the centre line are tested only with simulated signals: do not use them to navigate.");

        public string StatusLabel => _engine.IsRunning ? Res.Strings.Common_ReceptionActive : _engine.LastError != null ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, _engine.LastError) : Res.Strings.Common_NotStarted;
        public string ScanText { get => _scanText; private set => Set(ref _scanText, value); }

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _settings.DeviceIndex = value.Index; Save(); } }
        }

        public string FrequencyText
        {
            get => _frequencyText;
            set
            {
                if (!Set(ref _frequencyText, value ?? "")) return;
                if (double.TryParse(_frequencyText.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f is >= 108 and <= 118)
                    TuneTo(f);
            }
        }

        public NavStationItem? SelectedStation
        {
            get => _selectedStation;
            set
            {
                if (!Set(ref _selectedStation, value) || value == null) return;
                _frequencyText = value.FrequencyText; OnPropertyChanged(nameof(FrequencyText));
                TuneTo(value.Mhz);
            }
        }

        private void TuneTo(double mhz)
        {
            _settings.FrequencyMHz = mhz;
            _report = null; RaiseReading();
            if (_engine.IsRunning) _engine.Tune(mhz); else Save();
        }

        // ---- gain / ppm (as in the other receiver tabs)
        public bool TunerAgc
        {
            get => _settings.GainAuto;
            set { if (_settings.GainAuto != value) { _settings.GainAuto = value; OnPropertyChanged(); OnPropertyChanged(nameof(GainEnabled)); Save(); } }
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
                OnPropertyChanged(nameof(GainLabel)); Save();
            }
        }
        public string GainLabel => (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";
        public bool RtlAgc
        {
            get => _settings.RtlAgc;
            set { if (_settings.RtlAgc != value) { _settings.RtlAgc = value; OnPropertyChanged(); Save(); } }
        }
        public string PpmText
        {
            get => _ppmText;
            set { if (Set(ref _ppmText, value ?? "") && int.TryParse(_ppmText.Trim(), out var p)) { _settings.PpmError = Math.Clamp(p, -200, 200); Save(); } }
        }

        private static int NearestGainIndex(int tenths)
        {
            var steps = SpectrumEngine.TunerGainStepsTenthsDb;
            var best = 0; var bestDiff = int.MaxValue;
            for (var i = 0; i < steps.Length; i++) { var d = Math.Abs(steps[i] - tenths); if (d < bestDiff) { bestDiff = d; best = i; } }
            return best;
        }

        // ---- reading
        private void OnReport(NavReport r) { _report = r; RaiseReading(); }

        private void RaiseReading()
        {
            OnPropertyChanged(nameof(DialMode)); OnPropertyChanged(nameof(Radial)); OnPropertyChanged(nameof(Ddm));
            OnPropertyChanged(nameof(HeadlineText)); OnPropertyChanged(nameof(IdentText)); OnPropertyChanged(nameof(DetailText));
        }

        public string DialMode => _report?.Kind switch { NavSignal.Vor => "vor", NavSignal.Localizer => "ils", _ => "none" };
        public double Radial => _report?.RadialDeg ?? 0;
        public double Ddm => _report?.DdmPercent ?? 0;

        public string HeadlineText
        {
            get
            {
                if (!_engine.IsRunning) return Loc.T("Premi ▶ per ascoltare un canale (108-118 MHz) o «Cerca stazioni» per trovare le radioassistenze vicine.", "Press ▶ to listen to a channel (108-118 MHz) or \"Search stations\" to find the navigation aids nearby.");
                return _report?.Kind switch
                {
                    NavSignal.Vor => Loc.T("VOR: sei sulla radiale indicata (direzione dalla stazione verso di te, rispetto al nord magnetico)", "VOR: you are on the radial shown (direction from the station to you, from magnetic north)"),
                    NavSignal.Localizer => Math.Abs(_report.DdmPercent) < 1
                        ? Loc.T("Localizzatore ILS: sull'asse della pista", "ILS localizer: on the runway centre line")
                        : _report.DdmPercent > 0 ? Loc.T("Localizzatore ILS: a sinistra dell'asse (prevale il tono a 90 Hz)", "ILS localizer: left of the centre line (the 90 Hz tone is stronger)")
                                                 : Loc.T("Localizzatore ILS: a destra dell'asse (prevale il tono a 150 Hz)", "ILS localizer: right of the centre line (the 150 Hz tone is stronger)"),
                    _ => _report == null ? Loc.T("Ascolto…", "Listening…") : Loc.T("Su questo canale non c'è un VOR né un localizzatore ILS (o il segnale è troppo debole).", "There is no VOR or ILS localizer on this channel (or the signal is too weak)."),
                };
            }
        }

        public string IdentText => _report == null || _report.Kind == NavSignal.None ? "" : (_report.Ident.Length > 0 ? _report.Ident : Loc.T("identificativo in ascolto…", "listening for the identification…"));

        public string DetailText
        {
            get
            {
                if (_report == null) return "";
                var inv = CultureInfo.InvariantCulture;
                var s = Loc.T($"Portante {_report.CarrierDb:0.0} dB · tono 30 Hz {_report.Depth30 * 100:0}% · sottoportante 9960 Hz {_report.SubcarrierDepth * 100:0}% · deviazione {_report.DeviationHz:0} Hz",
                              $"Carrier {_report.CarrierDb:0.0} dB · 30 Hz tone {_report.Depth30 * 100:0}% · 9960 Hz subcarrier {_report.SubcarrierDepth * 100:0}% · deviation {_report.DeviationHz:0} Hz");
                if (_report.Kind == NavSignal.Localizer || _report.Depth90 > 0.03)
                    s += "\n" + Loc.T($"Toni ILS: 90 Hz {_report.Depth90 * 100:0.0}% · 150 Hz {_report.Depth150 * 100:0.0}%", $"ILS tones: 90 Hz {_report.Depth90 * 100:0.0}% · 150 Hz {_report.Depth150 * 100:0.0}%");
                return s;
            }
        }

        /// <summary>Dev aid (SDRCREW_VORDEMO=vor|ils): a made-up reading, for screenshots.</summary>
        public void Demo(string kind)
        {
            _report = kind == "ils"
                ? new NavReport { Kind = NavSignal.Localizer, CarrierDb = -18.4, Depth90 = 0.25, Depth150 = 0.17, Ident = "IMI" }
                : new NavReport { Kind = NavSignal.Vor, CarrierDb = -21.0, RadialDeg = 215, Depth30 = 0.30, SubcarrierDepth = 0.28, DeviationHz = 478, Ident = "WON" };
            RaiseReading();
        }

        // ---- search
        private void StartScan()
        {
            Stations.Clear();
            ScanText = Loc.T("Avvio della ricerca…", "Starting the search…");
            _engine.StartScan();
            OnPropertyChanged(nameof(IsScanning));
        }

        private void RefreshStations()
        {
            var list = _engine.Stations;
            // same set of channels: update the rows, otherwise rebuild
            if (Stations.Count == list.Count && Stations.Select(s => s.Mhz).SequenceEqual(list.Select(s => s.Mhz)))
                foreach (var it in Stations) it.Refresh();
            else
            {
                Stations.Clear();
                foreach (var s in list) Stations.Add(new NavStationItem(s));
            }
            OnPropertyChanged(nameof(IsScanning));
        }

        private void Save() => _engine.SettingsStore.Save(_settings);

        private async Task StartAsync()
        {
            try { await LoadDevicesAsync(); await _manager.StartVorAsync(_selectedDevice?.Index ?? _settings.DeviceIndex); }   // fresh receiver list: it is only refilled on status changes, so a swapped dongle left the old index
            catch (Exception ex)
            {
                AppMessageBox.Show(Application.Current?.MainWindow, ex.Message, "VOR / ILS", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            OnStatusChanged();
            _ = LoadDevicesAsync();
        }

        private void OnStatusChanged()
        {
            OnPropertyChanged(nameof(IsLive)); OnPropertyChanged(nameof(IsScanning)); OnPropertyChanged(nameof(StatusLabel)); RaiseReading();
            CommandManager.InvalidateRequerySuggested();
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
                _selectedDevice = DevicePicker.Pick(Devices, _settings.DeviceIndex);
                OnPropertyChanged(nameof(SelectedDevice));
            });
        }
    }
}
