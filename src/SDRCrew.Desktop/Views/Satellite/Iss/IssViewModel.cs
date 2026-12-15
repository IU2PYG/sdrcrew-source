using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Satellite;
using SDRCrew.Web.Services.Satellite.Iss;

namespace SDRCrew.Desktop.Views.Satellite.Iss
{
    public sealed class IssTile { public string Label { get; init; } = ""; public string Value { get; init; } = "—"; public string Note { get; init; } = ""; }
    public sealed class IssSstvItem { public string Name { get; init; } = ""; public string When { get; init; } = ""; public string Path { get; init; } = ""; public BitmapSource? Thumb { get; init; } }
    public sealed record IssFilterOption(string Key, string Text);
    public sealed class IssListenRow { public string When { get; init; } = ""; public string Freq { get; init; } = ""; public string Label { get; init; } = ""; }
    public sealed record IssLinkRow(string Title, string Url);

    /// <summary>One row of the ISS frequency table as the tab shows it (texts already in the language of the program).</summary>
    public sealed class IssFreqItem
    {
        public IssFrequency Freq { get; init; } = new(); public string Mhz { get; init; } = ""; public string Band { get; init; } = ""; public string Direction { get; init; } = ""; public string Mode { get; init; } = "";
        public string Service { get; init; } = ""; public string Ctcss { get; init; } = ""; public string Status { get; init; } = ""; public string StatusColor { get; init; } = "#9AA4B2"; public string Verified { get; init; } = "";
        public string Source { get; init; } = ""; public string Activity { get; init; } = ""; public string Tech { get; init; } = ""; public string Notes { get; init; } = ""; public bool CanListen { get; init; }
        public string Label => $"{Mhz} · {Service} · {Mode}";
        public bool IsFav { get; init; } public string Star => IsFav ? "★" : "☆";
    }
    public sealed class IssPassRow
    {
        public string When { get; init; } = ""; public string Detail { get; init; } = ""; public string Visibility { get; init; } = ""; public string VisColor { get; init; } = "#9AA4B2";
    }

    /// <summary>
    /// The ISS tab of the Satellites view. Orbital values, the live position and the ground track come from the ISS elements (NORAD 25544) through the satellite engine and are recomputed every few
    /// seconds while the tab is visible; the elements are refreshed at most every hour (the engine's rule for the ISS). Passes over the observer are listed for 7 days with a separate verdict on
    /// naked-eye visibility (sunlit station, dark sky: geometry only, the weather is not known). Every block says where its data come from and how old they are; what is not available yet says so.
    /// The observer position is used only on this PC.
    /// </summary>
    public sealed class IssViewModel : ObservableObject
    {
        private const int IssNorad = 25544;
        private readonly SatelliteEngine _engine; private readonly Func<(bool Ok, double Lat, double Lon)> _locatorObserver; private readonly DispatcherTimer _timer; private readonly Dispatcher _ui;
        private readonly SatTarget? _target;
        private bool _active, _busy, _buildingPasses; private int _tick; private DateTime _lastTrack = DateTime.MinValue, _lastPasses = DateTime.MinValue;
        private string _orbitStatus = "", _passText = "", _passStatus = "", _posStatus = "", _observerText = "", _passesStatus = "";
        private readonly IssFrequencyTable _table = IssFrequencyTable.Load(); private string _bandFilter = All, _modeFilter = All, _serviceFilter = All, _statusFilter = All, _freqMsg = "";
        private readonly IssSettings _cfg = IssSettings.Load(); private const string All = "*"; private List<SatPass> _passObjs = new(); private string _dopplerKey = ""; private DateTime _dopplerBuilt = DateTime.MinValue; private IssFreqItem? _dopplerSel;
        private string _dopplerNominal = "—", _dopplerShift = "—", _dopplerCorrected = "—", _dopplerStatus = ""; private IReadOnlyList<(DateTime Utc, double Hz)>? _dopplerPoints; private long _dopplerNowTicks;
        private IReadOnlyList<IReadOnlyList<(double Lat, double Lon)>>? _mapTracks; private IReadOnlyList<SatMarker>? _mapMarkers; private double _homeLat = double.NaN, _homeLon = double.NaN;

        public IssViewModel(SatelliteEngine engine, Func<(bool, double, double)> observer)
        {
            _engine = engine; _locatorObserver = () => { var (ok, la, lo) = observer(); return (ok, la, lo); }; _ui = Dispatcher.CurrentDispatcher;
            _target = SatCatalog.Targets.FirstOrDefault(t => t.Norad == IssNorad);
            GoProcedureCommand = new RelayCommand(o => GoProcedure(o)); OpenGalleryCommand = new RelayCommand(() => { try { Directory.CreateDirectory(SDRCrew.Web.Services.SstvEngine.GalleryFolder); Process.Start(new ProcessStartInfo(SDRCrew.Web.Services.SstvEngine.GalleryFolder) { UseShellExecute = true }); } catch (Exception) { } });
            OpenImageCommand = new RelayCommand(o => { if (o is IssSstvItem i) try { Process.Start(new ProcessStartInfo(i.Path) { UseShellExecute = true }); } catch (Exception) { } });
            CopyCommand = new RelayCommand(o => CopyFreq(o)); ListenCommand = new RelayCommand(o => ListenFreq(o)); OpenSourceCommand = new RelayCommand(o => OpenSource(o));
            FavCommand = new RelayCommand(o => { if (o is IssFreqItem i) ToggleFav(i); }); ClearLogCommand = new RelayCommand(() => { _cfg.ListenLog.Clear(); _cfg.Save(); RefreshLog(); });
            BuildFilterOptions(); BuildFreqRows(); RefreshLog();
            foreach (var d in AllItems().Where(i => i.CanListen)) DopplerChoices.Add(d); _dopplerSel = DopplerChoices.FirstOrDefault();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) }; _timer.Tick += (_, _) => { _tick++; Recompute(); if (_tick % 12 == 0) { Calendar.Tick(); OnPropertyChanged(nameof(SstvSeriesText)); RefreshGallery(); } };
            Recompute();
        }

        public IssCalendarViewModel Calendar { get; } = new();
        public IssInfoViewModel Info { get; } = new();
        private HamViewModel? _ham; private string _procedureMsg = "", _galleryKey = "";
        /// <summary>The HAM tab's view model: the ISS tab shows its live SSTV preview and its decoded packets instead of decoding twice.</summary>
        public HamViewModel? Ham { get => _ham; set => Set(ref _ham, value); }
        public Action? OpenHamTab { get; set; }
        public IReadOnlyList<IssGuideSection> GuideSections { get; } = IssGuide.Sections();
        public IReadOnlyList<IssProcedure> Procedures { get; } = IssGuide.Procedures();
        public ObservableCollection<IssSstvItem> Gallery { get; } = new();
        public ICommand GoProcedureCommand { get; private set; } = null!;
        public ICommand OpenGalleryCommand { get; private set; } = null!;
        public ICommand OpenImageCommand { get; private set; } = null!;
        public string ProcedureMsg { get => _procedureMsg; private set => Set(ref _procedureMsg, value); }
        public string NavOverview => Loc.T("Panoramica", "Overview"); public string NavCalendar => Loc.T("Calendario radio", "Radio calendar"); public string NavListen => Loc.T("Ascolto e frequenze", "Listening and frequencies"); public string NavCrew => Loc.T("Equipaggio", "Crew"); public string NavHistory => Loc.T("Storia e moduli", "History and modules"); public string NavSettings => Loc.T("Impostazioni e storico", "Settings and history"); public string NavNews => Loc.T("Notizie e foto", "News and photos");
        public string HeadGuide => Loc.T("GUIDA ALLA RICEZIONE (SDR)", "RECEPTION GUIDE (SDR)"); public string HeadProcedures => Loc.T("PROCEDURE PASSO-PASSO", "STEP-BY-STEP PROCEDURES");
        public string HeadSstv => Loc.T("SSTV: IMMAGINI DALLA ISS", "SSTV: PICTURES FROM THE ISS"); public string HeadAprs => Loc.T("APRS E PACKET RADIO", "APRS AND PACKET RADIO"); public string HeadGallery => Loc.T("IMMAGINI SSTV DECODIFICATE DAL PROGRAMMA (LE PIÙ RECENTI, DA QUALSIASI FREQUENZA)", "SSTV PICTURES DECODED BY THE PROGRAM (MOST RECENT, FROM ANY FREQUENCY)");
        public string SstvIntro => IssGuide.SstvIntro; public string SstvNote => IssGuide.SstvNote; public string AprsIntro => IssGuide.AprsIntro; public string AprsNote => IssGuide.AprsNote;
        public string SstvSeriesText => Calendar.SstvStatusText();
        public string OpenGalleryLabel => Loc.T("Apri la cartella delle immagini", "Open the pictures folder"); public string NoGalleryText => Loc.T("Nessuna immagine SSTV ricevuta finora.", "No SSTV picture received so far.");
        public bool HasGallery => Gallery.Count > 0; public bool NoGallery => Gallery.Count == 0;
        public string LivePreviewLabel => Loc.T("Ricezione in corso (anteprima dal tab HAM):", "Reception in progress (preview from the HAM tab):");
        public string PacketsLabel => Loc.T("PACCHETTI APRS DECODIFICATI (dal tab HAM)", "DECODED APRS PACKETS (from the HAM tab)"); public string NoPacketsText => Loc.T("Nessun pacchetto decodificato finora.", "No decoded packet so far.");

        private void RefreshGallery()
        {
            try
            {
                var dir = SDRCrew.Web.Services.SstvEngine.GalleryFolder; if (!Directory.Exists(dir)) { if (Gallery.Count > 0) { Gallery.Clear(); OnPropertyChanged(nameof(HasGallery)); OnPropertyChanged(nameof(NoGallery)); } return; }
                var files = new DirectoryInfo(dir).GetFiles("SDRCrew_SSTV_*.png").OrderByDescending(f => f.LastWriteTimeUtc).Take(12).ToList(); var key = string.Join("|", files.Select(f => f.Name + f.Length));
                if (key == _galleryKey) return; _galleryKey = key; Gallery.Clear();
                foreach (var f in files)
                {
                    BitmapSource? thumb = null;
                    try { var b = new BitmapImage(); b.BeginInit(); b.UriSource = new Uri(f.FullName); b.DecodePixelWidth = 180; b.CacheOption = BitmapCacheOption.OnLoad; b.CreateOptions = BitmapCreateOptions.IgnoreColorProfile; b.EndInit(); b.Freeze(); thumb = b; } catch (Exception) { }
                    var parts = Path.GetFileNameWithoutExtension(f.Name).Split('_'); var when = f.LastWriteTime.ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture); var mode = parts.Length > 4 ? parts[4] : "";
                    if (parts.Length > 3 && DateTime.TryParseExact(parts[2] + parts[3], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc)) when = utc.ToLocalTime().ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture);
                    Gallery.Add(new IssSstvItem { Name = mode + (f.Name.Contains("incompleta") ? Loc.T(" (incompleta)", " (incomplete)") : ""), When = when, Path = f.FullName, Thumb = thumb });
                }
                OnPropertyChanged(nameof(HasGallery)); OnPropertyChanged(nameof(NoGallery));
            }
            catch (Exception) { }
        }

        private void GoProcedure(object? o)
        {
            if (o is not IssProcedure p) return;
            if (p.Mhz > 0) { var ok = ListenRequested?.Invoke(p.Mhz) ?? false; if (ok) { _cfg.AddListen(p.Title, p.Mhz); RefreshLog(); } ProcedureMsg = ok ? Loc.T($"{p.Mhz:0.000} MHz selezionata nel tab HAM: segui i passi e premi «Ascolta» quando serve (la ricezione non parte da sola).", $"{p.Mhz:0.000} MHz selected in the HAM tab: follow the steps and press 'Listen' when needed (reception does not start by itself).") : Loc.T("Nessun ascolto disponibile per questa frequenza nel tab HAM.", "No listening target for this frequency in the HAM tab."); }
            else { OpenHamTab?.Invoke(); ProcedureMsg = Loc.T("Tab HAM aperto.", "HAM tab opened."); }
        }
        public ObservableCollection<IssTile> Tiles { get; } = new();
        public ObservableCollection<IssTile> PosTiles { get; } = new();
        public ObservableCollection<IssFreqItem> FilteredFreqs { get; } = new();
        public ObservableCollection<IssFreqItem> DopplerChoices { get; } = new();
        public IReadOnlyList<IssFilterOption> BandOptions { get; private set; } = Array.Empty<IssFilterOption>();
        public IReadOnlyList<IssFilterOption> ModeOptions { get; private set; } = Array.Empty<IssFilterOption>();
        public IReadOnlyList<IssFilterOption> ServiceOptions { get; private set; } = Array.Empty<IssFilterOption>();
        public IReadOnlyList<IssFilterOption> StatusOptions { get; private set; } = Array.Empty<IssFilterOption>();
        public ICommand CopyCommand { get; }
        public ICommand ListenCommand { get; }
        public ICommand OpenSourceCommand { get; }
        /// <summary>Set by the Satellites view model: selects the frequency in the HAM tab (it does not start listening). Returns false when there is no matching listening target.</summary>
        public Func<double, bool>? ListenRequested { get; set; }
        public Func<bool>? GetAutoDoppler { get; set; }
        public Action<bool>? SetAutoDoppler { get; set; }
        public ObservableCollection<IssPassRow> Passes { get; } = new();

        public string Title => "International Space Station";
        public string Subtitle => "ISS · NORAD 25544 · COSPAR 1998-067A";
        public string Description => Loc.T("Laboratorio scientifico in orbita bassa, abitato in modo continuo dal 2 novembre 2000 e costruito e gestito da cinque agenzie spaziali: NASA, Roscosmos, ESA, JAXA e CSA.",
            "Low-orbit science laboratory, continuously inhabited since 2 November 2000 and built and operated by five space agencies: NASA, Roscosmos, ESA, JAXA and CSA.");
        public string FirstModule => Loc.T("Primo modulo: Zarya, lanciato il 20 novembre 1998", "First module: Zarya, launched on 20 November 1998");
        public string PhotoCredit => Loc.T("Foto: NASA (iss066e080762, 8 novembre 2021, dalla capsula Crew Dragon Endeavour). Questo programma non è affiliato alla NASA.",
            "Photo: NASA (iss066e080762, 8 November 2021, from the Crew Dragon Endeavour). This program is not affiliated with NASA.");
        public string OrbitStatus { get => _orbitStatus; private set => Set(ref _orbitStatus, value); }
        public string PosStatus { get => _posStatus; private set => Set(ref _posStatus, value); }
        public string PassText { get => _passText; private set => Set(ref _passText, value); }
        public string PassStatus { get => _passStatus; private set => Set(ref _passStatus, value); }
        public string PassesStatus { get => _passesStatus; private set => Set(ref _passesStatus, value); }
        public string ObserverText { get => _observerText; private set => Set(ref _observerText, value); }
        public string? WorldMapPath => SatelliteEngine.WorldMapPath;
        public IReadOnlyList<IReadOnlyList<(double Lat, double Lon)>>? MapTracks { get => _mapTracks; private set => Set(ref _mapTracks, value); }
        public IReadOnlyList<SatMarker>? MapMarkers { get => _mapMarkers; private set => Set(ref _mapMarkers, value); }
        public double HomeLat { get => _homeLat; private set => Set(ref _homeLat, value); }
        public double HomeLon { get => _homeLon; private set => Set(ref _homeLon, value); }
        public string CrewText => Loc.T("Equipaggio: vedi la sezione «Equipaggio»: è un elenco curato a mano e datato, non un dato in tempo reale.",
            "Crew: see the 'Crew' section: it is a hand-curated, dated list, not live data.");
        public string RadioText => Loc.T("Attività radio e prossimo evento: vedi la sezione «Calendario radio» (calendario ARISS e programma AMSAT). APRS/packet ed eventi speciali: nessuna fonte, quindi non verificati.",
            "Radio activity and next event: see the «Radio calendar» section (ARISS calendar and AMSAT schedule). APRS/packet and special events: no source, so unverified.");
        public string BandFilter { get => _bandFilter; set { if (Set(ref _bandFilter, value ?? All)) BuildFreqRows(); } }
        public string ModeFilter { get => _modeFilter; set { if (Set(ref _modeFilter, value ?? All)) BuildFreqRows(); } }
        public string ServiceFilter { get => _serviceFilter; set { if (Set(ref _serviceFilter, value ?? All)) BuildFreqRows(); } }
        public string StatusFilter { get => _statusFilter; set { if (Set(ref _statusFilter, value ?? All)) BuildFreqRows(); } }
        public string FreqMsg { get => _freqMsg; private set => Set(ref _freqMsg, value); }
        public string FilterBandLabel => Loc.T("Banda", "Band"); public string FilterModeLabel => Loc.T("Modo", "Mode"); public string FilterServiceLabel => Loc.T("Servizio", "Service"); public string FilterStatusLabel => Loc.T("Stato", "Status");
        public string CopyLabel => Loc.T("Copia", "Copy"); public string ListenLabel => Loc.T("Invia al ricevitore", "Send to receiver"); public string SourceLabel => Loc.T("Fonte", "Source");
        public string FreqTableNote => Loc.T($"Tabella controllata il {_table.VerifiedOn} sulle pagine ARISS/AMSAT; ogni riga ha stato, data e fonte. «Downlink» è ciò che ricevi; gli «Uplink» sono solo informazione: questo programma non trasmette mai. «Invia al ricevitore» sceglie frequenza e modo nel tab HAM ma non avvia l'ascolto.",
            $"Table checked on {_table.VerifiedOn} against the ARISS/AMSAT pages; every row has status, date and source. 'Downlink' is what you receive; 'Uplink' rows are information only: this program never transmits. 'Send to receiver' selects frequency and mode in the HAM tab but does not start listening.");
        public string HeadFreqTable => Loc.T("FREQUENZE ISS (SOLO RICEZIONE)", "ISS FREQUENCIES (RECEIVE ONLY)");
        public string HeadDoppler => Loc.T("CORREZIONE DOPPLER", "DOPPLER CORRECTION");
        public string DopplerIntro => Loc.T("L'ISS viaggia a circa 7,7 km/s. Mentre si avvicina, il segnale arriva a una frequenza più alta di quella trasmessa; mentre si allontana, più bassa. Lo spostamento è proporzionale alla frequenza: è di alcuni kHz a 145 MHz e circa tre volte tanto a 437 MHz (il grafico mostra il valore vero per il passaggio). Per ricevere bene si regola la frequenza durante il passaggio: puoi farlo a mano o lasciare il Doppler automatico del tab HAM.",
            "The ISS moves at about 7.7 km/s. While it approaches, the signal arrives on a higher frequency than the one transmitted; while it recedes, a lower one. The shift is proportional to the frequency: a few kHz at 145 MHz and about three times as much at 437 MHz (the graph shows the real value for the pass). To receive well, the frequency is adjusted during the pass: do it by hand or let the HAM tab's automatic Doppler do it.");
        public string DopplerChooseLabel => Loc.T("Frequenza nominale (downlink)", "Nominal frequency (downlink)"); public string DopplerNominalLabel => Loc.T("Nominale", "Nominal"); public string DopplerShiftLabel => Loc.T("Spostamento ora", "Shift now"); public string DopplerCorrectedLabel => Loc.T("Da sintonizzare ora", "Tune to now");
        public string AutoDopplerLabel => Loc.T("Doppler automatico del ricevitore (tab HAM)", "Receiver automatic Doppler (HAM tab)");
        public bool AutoDoppler { get => GetAutoDoppler?.Invoke() ?? false; set { SetAutoDoppler?.Invoke(value); OnPropertyChanged(); } }
        public IssFreqItem? DopplerSelected { get => _dopplerSel; set { if (Set(ref _dopplerSel, value)) { _dopplerKey = ""; Recompute(); } } }
        public string DopplerNominal { get => _dopplerNominal; private set => Set(ref _dopplerNominal, value); }
        public string DopplerShift { get => _dopplerShift; private set => Set(ref _dopplerShift, value); }
        public string DopplerCorrected { get => _dopplerCorrected; private set => Set(ref _dopplerCorrected, value); }
        public string DopplerStatus { get => _dopplerStatus; private set => Set(ref _dopplerStatus, value); }
        public IReadOnlyList<(DateTime Utc, double Hz)>? DopplerPoints { get => _dopplerPoints; private set => Set(ref _dopplerPoints, value); }
        public long DopplerNowTicks { get => _dopplerNowTicks; private set => Set(ref _dopplerNowTicks, value); }
        public string FreqNote => Loc.T("Frequenze verificate sulle pagine ARISS il 15 novembre 2026; lo stato cambia spesso: controlla ARISS prima di ascoltare.",
            "Frequencies checked on the ARISS pages on 15 November 2026; the status changes often: check ARISS before listening.");
        public string HeadOrbit => Loc.T("DATI ORBITALI", "ORBITAL DATA");
        public string HeadPos => Loc.T("POSIZIONE IN TEMPO REALE", "LIVE POSITION");
        public string HeadObserver => Loc.T("LA TUA POSIZIONE (DAL LOCATORE; RESTA SUL PC)", "YOUR POSITION (FROM THE LOCATOR; STAYS ON THIS PC)");
        public string HeadPass => Loc.T("PROSSIMO PASSAGGIO SULLA TUA POSIZIONE", "NEXT PASS OVER YOUR POSITION");
        public string HeadPasses => Loc.T("PASSAGGI NEI PROSSIMI 7 GIORNI (ELEVAZIONE ≥ 10°)", "PASSES IN THE NEXT 7 DAYS (ELEVATION ≥ 10°)");
        public string HeadFreq => Loc.T("FREQUENZE PRINCIPALI (SOLO RICEZIONE)", "MAIN FREQUENCIES (RECEIVE ONLY)");
        public string HeadInfo => Loc.T("STATO DELLE INFORMAZIONI", "STATUS OF THE INFORMATION");

        /// <summary>True while the tab is on screen: the values are recomputed and the elements refreshed only then.</summary>
        public bool Active
        {
            get => _active;
            set { if (_active == value) return; _active = value; Calendar.Active = value; if (value) { RefreshGallery(); OnPropertyChanged(nameof(SstvSeriesText)); _timer.Start(); Recompute(); _ = RefreshAsync(); } else _timer.Stop(); }
        }

        // ---- observer: ONLY the station locator of the program (Settings); the tab has no position of its own
        private (bool Ok, double Lat, double Lon, string Label) Observer()
        {
            var (ok, la, lo) = _locatorObserver();
            return (ok, la, lo, Loc.T($"locatore {StationLocator.Value}", $"locator {StationLocator.Value}"));
        }

        private async Task RefreshAsync()
        {
            if (_target == null || _busy) return; _busy = true;
            try { if (await _engine.RefreshTleIfStaleAsync(_target)) { _lastPasses = DateTime.MinValue; _lastTrack = DateTime.MinValue; Recompute(); } }
            catch (Exception) { }
            finally { _busy = false; }
        }

        // ---- frequency table: rows, filters, copy / send to receiver / open the source
        private static string ServiceText(string k) => k switch { "voice" => Loc.T("Voce", "Voice"), "repeater" => Loc.T("Ripetitore", "Repeater"), "aprs" => "APRS / packet", "sstv" => "SSTV", "atv" => "Ham TV", _ => k };
        private static string StatusText(string k) => k switch
        {
            "operational" => Loc.T("Operativa", "Operational"), "testing" => Loc.T("In prova", "Testing"), "events" => Loc.T("Solo durante gli eventi", "Only during events"),
            "historical" => Loc.T("Storica (non usare)", "Historical (do not use)"), "unconfirmed" => Loc.T("Non confermata", "Unconfirmed"), _ => k,
        };
        private static string StatusColor(string k) => k switch { "operational" => "#81C784", "testing" => "#FFB74D", "events" => "#4FC3F7", "historical" => "#9AA4B2", _ => "#E57373" };
        private static int StatusRank(string k) => k switch { "operational" => 0, "events" => 1, "testing" => 2, "unconfirmed" => 3, _ => 4 };

        private IssFreqItem ToItem(IssFrequency e) => new()
        {
            IsFav = _cfg.Favourites.Contains(e.Id), Freq = e, Mhz = e.Mhz.ToString("0.000", CultureInfo.CurrentCulture) + " MHz", Band = e.Band, Direction = e.IsDown ? Loc.T("Downlink · ricezione", "Downlink · receive") : Loc.T("Uplink · solo informazione", "Uplink · information only"),
            Mode = e.Mode, Service = ServiceText(e.Service), Ctcss = string.IsNullOrEmpty(e.Ctcss) ? Loc.T("nessun tono", "no tone") : "CTCSS " + e.Ctcss, Status = StatusText(e.Status), StatusColor = StatusColor(e.Status),
            Verified = Loc.T($"verificata il {_table.VerifiedOn}", $"checked on {_table.VerifiedOn}"), Source = $"{e.SourceName} ({e.SourceDate})", Activity = e.Activity.Local, Tech = e.Tech.Local, Notes = e.Notes.Local, CanListen = e.IsListenable,
        };

        private IEnumerable<IssFreqItem> AllItems() => _table.Entries.OrderBy(e => StatusRank(e.Status)).ThenBy(e => e.IsDown ? 0 : 1).ThenBy(e => e.Mhz).Select(ToItem);

        private void BuildFilterOptions()
        {
            IReadOnlyList<IssFilterOption> Opts(IEnumerable<(string Key, string Text)> items) => new[] { new IssFilterOption(All, Loc.T("Tutte", "All")) }.Concat(items.Distinct().Select(i => new IssFilterOption(i.Key, i.Text))).ToList();
            BandOptions = Opts(_table.Entries.Select(e => e.Band).Distinct().OrderBy(b => b == "VHF" ? 0 : b == "UHF" ? 1 : 2).Select(b => (b, b)));
            ModeOptions = Opts(_table.Entries.Select(e => e.Mode).Distinct().OrderBy(m => m).Select(m => (m, m)));
            ServiceOptions = Opts(_table.Entries.Select(e => e.Service).Distinct().Select(k => (k, ServiceText(k))));
            StatusOptions = Opts(_table.Entries.Select(e => e.Status).Distinct().OrderBy(StatusRank).Select(k => (k, StatusText(k))));
        }

        private void BuildFreqRows()
        {
            FilteredFreqs.Clear();
            foreach (var e in _table.Entries.OrderBy(e => _cfg.Favourites.Contains(e.Id) ? 0 : 1).ThenBy(e => StatusRank(e.Status)).ThenBy(e => e.IsDown ? 0 : 1).ThenBy(e => e.Mhz))
            {
                if (_cfg.OnlyFavourites && !_cfg.Favourites.Contains(e.Id)) continue;
                if (_bandFilter != All && e.Band != _bandFilter) continue; if (_modeFilter != All && e.Mode != _modeFilter) continue;
                if (_serviceFilter != All && e.Service != _serviceFilter) continue; if (_statusFilter != All && e.Status != _statusFilter) continue;
                FilteredFreqs.Add(ToItem(e));
            }
            FreqMsg = FilteredFreqs.Count == 0 ? Loc.T("Nessuna frequenza con questi filtri.", "No frequency with these filters.") : "";
        }

        public ICommand FavCommand { get; } public ICommand ClearLogCommand { get; }
        public ObservableCollection<IssListenRow> ListenLog { get; } = new();
        public bool OnlyFavourites { get => _cfg.OnlyFavourites; set { if (_cfg.OnlyFavourites == value) return; _cfg.OnlyFavourites = value; _cfg.Save(); OnPropertyChanged(); BuildFreqRows(); } }
        public bool Imperial { get => _cfg.Imperial; set { if (_cfg.Imperial == value) return; _cfg.Imperial = value; _cfg.Save(); OnPropertyChanged(); if (Active) Recompute(); } }
        public string OnlyFavLabel => Loc.T("Solo preferite (★)", "Favourites only (★)"); public string FavTip => Loc.T("Aggiungi o togli dai preferiti: le preferite stanno in cima all'elenco", "Add or remove from favourites: favourites stay at the top of the list");
        public string HeadSettings => Loc.T("UNITÀ DI MISURA", "UNITS"); public string ImperialLabel => Loc.T("Miglia e miglia/ora invece di km e km/h (il resto resta in unità SI)", "Miles and mph instead of km and km/h (everything else stays SI)");
        public string HeadLog => Loc.T("STORICO DEGLI ASCOLTI AVVIATI DA QUESTA SCHEDA", "LISTENING SESSIONS STARTED FROM THIS TAB");
        public string LogNote => Loc.T("Registra solo le frequenze che hai inviato al ricevitore da questa scheda (ultime 100), non i segnali effettivamente ricevuti. Resta sul tuo PC.", "It only records the frequencies you sent to the receiver from this tab (last 100), not the signals actually received. It stays on your PC.");
        public string ClearLogLabel => Loc.T("Svuota lo storico", "Clear the history"); public string NoLogText => Loc.T("Nessun ascolto avviato finora.", "No listening started so far."); public bool HasNoLog => ListenLog.Count == 0;
        private void RefreshLog() { ListenLog.Clear(); foreach (var e in _cfg.ListenLog) ListenLog.Add(new IssListenRow { When = e.WhenUtc.ToLocalTime().ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture), Freq = e.Mhz.ToString("0.000", CultureInfo.CurrentCulture) + " MHz", Label = e.Label }); OnPropertyChanged(nameof(HasNoLog)); }
        private void ToggleFav(IssFreqItem i) { if (!_cfg.Favourites.Remove(i.Freq.Id)) _cfg.Favourites.Add(i.Freq.Id); _cfg.Save(); BuildFreqRows(); }
        private string Dist(double km, string f = "0") => Imperial ? (km * 0.621371).ToString(f, CultureInfo.CurrentCulture) + " mi" : km.ToString(f, CultureInfo.CurrentCulture) + " km";

        private void CopyFreq(object? o)
        {
            if (o is not IssFreqItem i) return;
            try { System.Windows.Clipboard.SetText(i.Freq.Mhz.ToString("0.000", CultureInfo.InvariantCulture) + " MHz"); FreqMsg = Loc.T($"Copiata: {i.Mhz}", $"Copied: {i.Mhz}"); }
            catch (Exception) { FreqMsg = Loc.T("Appunti non disponibili in questo momento.", "The clipboard is not available right now."); }
        }

        private void ListenFreq(object? o)
        {
            if (o is not IssFreqItem i) return; var ok = ListenRequested?.Invoke(i.Freq.Mhz) ?? false;
            if (ok) { _cfg.AddListen($"{i.Service} · {i.Freq.Mode}", i.Freq.Mhz); RefreshLog(); }
            FreqMsg = ok ? Loc.T($"{i.Mhz} ({i.Freq.Mode}) selezionata nel tab HAM: premi «Ascolta» per iniziare (la ricezione non parte da sola).", $"{i.Mhz} ({i.Freq.Mode}) selected in the HAM tab: press 'Listen' to start (reception does not start by itself).")
                : Loc.T("Nessun ascolto disponibile per questa frequenza nel tab HAM.", "No listening target for this frequency in the HAM tab.");
        }

        private void OpenSource(object? o)
        {
            if (o is not IssFreqItem i || !Uri.IsWellFormedUriString(i.Freq.SourceUrl, UriKind.Absolute)) return;
            try { Process.Start(new ProcessStartInfo(i.Freq.SourceUrl) { UseShellExecute = true }); } catch (Exception) { }
        }

        // ---- Doppler: shift now at the chosen downlink and the curve over the next (or current) pass
        private void UpdateDoppler(bool ok, double lat, double lon, DateTime now)
        {
            DopplerNowTicks = now.Ticks;
            if (_target == null || _dopplerSel == null) { DopplerStatus = Loc.T("Nessuna frequenza di ascolto disponibile.", "No listening frequency available."); return; }
            var f = _dopplerSel.Freq.Mhz; DopplerNominal = f.ToString("0.0000", CultureInfo.CurrentCulture) + " MHz";
            if (!ok) { DopplerShift = "—"; DopplerCorrected = "—"; DopplerPoints = null; DopplerStatus = Loc.T("Inserisci la tua posizione per calcolare il Doppler.", "Enter your position to compute the Doppler."); return; }
            var pos = _engine.GetPosition(_target, lat, lon, now, f);
            if (pos == null) { DopplerShift = "—"; DopplerCorrected = "—"; DopplerStatus = Loc.T("Dato non disponibile: elementi orbitali mancanti.", "Data not available: orbital elements missing."); return; }
            DopplerShift = (pos.DopplerHz / 1000.0).ToString("+0.00;-0.00;0.00", CultureInfo.CurrentCulture) + " kHz";
            DopplerCorrected = (f + pos.DopplerHz / 1e6).ToString("0.0000", CultureInfo.CurrentCulture) + " MHz";
            DopplerStatus = pos.ElevationDeg >= 0 ? Loc.T("L'ISS è sopra l'orizzonte: il valore è quello da usare adesso.", "The ISS is above the horizon: use this value now.")
                : Loc.T("L'ISS è sotto l'orizzonte: valore teorico, non ricevibile in questo momento.", "The ISS is below the horizon: theoretical value, not receivable right now.");
            var pass = _passObjs.FirstOrDefault(p => p.EndUtc > now); var key = f.ToString("0.000", CultureInfo.InvariantCulture) + "|" + (pass?.StartUtc.Ticks ?? 0);
            if (key == _dopplerKey && DateTime.UtcNow - _dopplerBuilt < TimeSpan.FromMinutes(5)) return;
            _dopplerKey = key; _dopplerBuilt = DateTime.UtcNow;
            if (pass == null) { DopplerPoints = null; return; }
            var s = _engine.SamplePass(_target, pass.StartUtc, pass.EndUtc, lat, lon, 10); var pts = new List<(DateTime Utc, double Hz)>(s.Count);
            for (var i = 0; i < s.Count; i++)
            {
                var a = s[Math.Max(0, i - 1)]; var b = s[Math.Min(s.Count - 1, i + 1)]; var dt = (b.Utc - a.Utc).TotalSeconds; if (dt <= 0) continue;
                var rangeRate = (b.RangeKm - a.RangeKm) / dt; pts.Add((s[i].Utc, -f * 1e6 * rangeRate / 299_792.458));
            }
            DopplerPoints = pts.Count > 1 ? pts : null;
        }

        private static string Bearing(double lat1, double lon1, double lat2, double lon2)
        {
            double r(double d) => d * Math.PI / 180; var y = Math.Sin(r(lon2 - lon1)) * Math.Cos(r(lat2)); var x = Math.Cos(r(lat1)) * Math.Sin(r(lat2)) - Math.Sin(r(lat1)) * Math.Cos(r(lat2)) * Math.Cos(r(lon2 - lon1));
            var b = (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360; return $"{b:0}° {SatPassItem.Compass(b)}";
        }

        private void Recompute()
        {
            Tiles.Clear(); PosTiles.Clear();
            var obs = Observer(); var (ok, lat, lon, label) = obs;
            ObserverText = ok ? Loc.T($"Osservatore: {Math.Abs(lat):0.0000}°{(lat >= 0 ? "N" : "S")} {Math.Abs(lon):0.0000}°{(lon >= 0 ? "E" : "W")} — da {label}.", $"Observer: {Math.Abs(lat):0.0000}°{(lat >= 0 ? "N" : "S")} {Math.Abs(lon):0.0000}°{(lon >= 0 ? "E" : "W")} — from {label}.")
                : Loc.T("Osservatore non impostato: inserisci il tuo locatore nelle impostazioni del programma.", "Observer not set: enter your locator in the program settings.");
            HomeLat = ok ? lat : double.NaN; HomeLon = ok ? lon : double.NaN;
            if (_target == null) { OrbitStatus = Loc.T("Dato non disponibile: l'ISS non è nel catalogo.", "Data not available: the ISS is not in the catalog."); PassText = "—"; PassStatus = ""; return; }
            var haveTle = SatelliteEngine.TryGetTleLines(_target, out var l1, out var l2);
            var age = SatelliteEngine.TleAge(_target);
            var now = DateTime.UtcNow;
            var pos = haveTle ? _engine.GetPosition(_target, ok ? lat : 0, ok ? lon : 0, now, _target.FrequencyMHz) : null;
            var orb = haveTle ? IssOrbitCalc.From(l1, l2, pos) : null;
            if (orb == null || pos == null)
            {
                var none = Loc.T("Dato non disponibile: gli elementi orbitali dell'ISS non sono stati ancora scaricati (serve la rete).", "Data not available: the ISS orbital elements have not been downloaded yet (network needed).");
                OrbitStatus = none; PosStatus = none; MapMarkers = null; MapTracks = null;
                Tiles.Add(new IssTile { Label = Loc.T("Altitudine", "Altitude") }); Tiles.Add(new IssTile { Label = Loc.T("Velocità", "Speed") }); Tiles.Add(new IssTile { Label = Loc.T("Periodo", "Period") });
                PassText = "—"; PassStatus = Loc.T("Dato non disponibile", "Data not available"); Passes.Clear(); PassesStatus = none; return;
            }
            var ageText = age is { } a ? (a.TotalHours < 1 ? $"{a.TotalMinutes:0} min" : $"{a.TotalHours:0.0} h") : "?";
            var stale = age is { } a2 && a2 > TimeSpan.FromHours(6);
            var basis = Loc.T($"Calcolato in locale (SGP4) dagli elementi orbitali, epoca {orb.EpochUtc:yyyy-MM-dd HH:mm} UTC, scaricati {ageText} fa (CelesTrak/SatNOGS)" + (stale ? " — elementi vecchi: precisione ridotta." : "."),
                $"Computed locally (SGP4) from the orbital elements, epoch {orb.EpochUtc:yyyy-MM-dd HH:mm} UTC, downloaded {ageText} ago (CelesTrak/SatNOGS)" + (stale ? " — old elements: reduced accuracy." : "."));
            OrbitStatus = basis;
            PosStatus = Loc.T($"Aggiornato alle {now.ToLocalTime():HH:mm:ss} (ora locale), ogni 5 secondi a scheda visibile. ", $"Updated at {now.ToLocalTime():HH:mm:ss} (local time), every 5 seconds while the tab is visible. ") + basis;
            string F(double v, string f) => v.ToString(f, CultureInfo.CurrentCulture);
            var later = _engine.GetPosition(_target, ok ? lat : 0, ok ? lon : 0, now.AddSeconds(10), _target.FrequencyMHz);
            PosTiles.Add(new IssTile { Label = Loc.T("Latitudine", "Latitude"), Value = $"{Math.Abs(orb.LatDeg):0.00}°{(orb.LatDeg >= 0 ? "N" : "S")}" });
            PosTiles.Add(new IssTile { Label = Loc.T("Longitudine", "Longitude"), Value = $"{Math.Abs(orb.LonDeg):0.00}°{(orb.LonDeg >= 0 ? "E" : "W")}" });
            PosTiles.Add(new IssTile { Label = Loc.T("Altitudine", "Altitude"), Value = Dist(orb.AltitudeKm) });
            PosTiles.Add(new IssTile { Label = Loc.T("Velocità", "Speed"), Value = Imperial ? F(orb.SpeedKmS * 0.621371, "0.00") + " mi/s" : F(orb.SpeedKmS, "0.00") + " km/s", Note = Imperial ? F(orb.SpeedKmS * 3600 * 0.621371, "0") + " mph" : F(orb.SpeedKmS * 3600, "0") + " km/h" });
            PosTiles.Add(new IssTile { Label = Loc.T("Direzione di moto", "Heading"), Value = later == null ? "—" : Bearing(orb.LatDeg, orb.LonDeg, later.LatDeg, later.LonDeg), Note = Loc.T("sul suolo", "over the ground") });
            if (ok) PosTiles.Add(new IssTile { Label = Loc.T("Dal tuo punto", "From your place"), Value = $"{pos.ElevationDeg:0}° · {pos.AzimuthDeg:0}° {SatPassItem.Compass(pos.AzimuthDeg)}", Note = (pos.ElevationDeg >= 0 ? Loc.T("sopra l'orizzonte", "above the horizon") : Loc.T("sotto l'orizzonte", "below the horizon")) + " · " + Dist(pos.RangeKm) });
            MapMarkers = new List<SatMarker> { new SatMarker("ISS", orb.LatDeg, orb.LonDeg, true) };
            if (DateTime.UtcNow - _lastTrack > TimeSpan.FromSeconds(60))
            {
                _lastTrack = DateTime.UtcNow;
                var track = _engine.GroundTrack(_target, now.AddMinutes(-15), 110, 30); MapTracks = track.Count > 1 ? new List<IReadOnlyList<(double Lat, double Lon)>> { track } : null;
            }
            Tiles.Add(new IssTile { Label = Loc.T("Altitudine ora", "Altitude now"), Value = Dist(orb.AltitudeKm), Note = Loc.T("varia lungo l'orbita", "varies along the orbit") });
            Tiles.Add(new IssTile { Label = Loc.T("Velocità orbitale", "Orbital speed"), Value = Imperial ? F(orb.SpeedKmS * 0.621371, "0.00") + " mi/s" : F(orb.SpeedKmS, "0.00") + " km/s", Note = Imperial ? F(orb.SpeedKmS * 3600 * 0.621371, "0") + " mph" : F(orb.SpeedKmS * 3600, "0") + " km/h" });
            Tiles.Add(new IssTile { Label = Loc.T("Durata di un'orbita", "Orbit duration"), Value = F(orb.PeriodMin, "0.0") + " min" });
            Tiles.Add(new IssTile { Label = Loc.T("Orbite al giorno", "Orbits per day"), Value = F(orb.OrbitsPerDay, "0.00") });
            Tiles.Add(new IssTile { Label = Loc.T("Inclinazione", "Inclination"), Value = F(orb.InclinationDeg, "0.00") + "°" });
            Tiles.Add(new IssTile { Label = Loc.T("Sotto la stazione", "Under the station"), Value = $"{Math.Abs(orb.LatDeg):0.0}°{(orb.LatDeg >= 0 ? "N" : "S")} {Math.Abs(orb.LonDeg):0.0}°{(orb.LonDeg >= 0 ? "E" : "W")}" });
            UpdateDoppler(ok, lat, lon, now);
            // passes over the observer: first the one that is next, then the list of the week with the visibility verdict
            if (!ok) { PassText = Loc.T("Inserisci la tua posizione per vedere il prossimo passaggio.", "Enter your position to see the next pass."); PassStatus = Loc.T("Posizione non impostata", "Position not set"); Passes.Clear(); PassesStatus = PassStatus; return; }
            if (DateTime.UtcNow - _lastPasses > TimeSpan.FromMinutes(10)) RebuildPasses(lat, lon);
        }

        /// <summary>Computes the passes of the next 7 days and their visibility away from the UI thread.</summary>
        private void RebuildPasses(double lat, double lon)
        {
            if (_target == null || _buildingPasses) return; _buildingPasses = true; _lastPasses = DateTime.UtcNow; var target = _target;
            PassesStatus = Loc.T("Calcolo dei passaggi…", "Computing the passes…");
            Task.Run(() =>
            {
                var rows = new List<IssPassRow>(); IssPassRow? next = null; var plist = new List<SatPass>();
                try
                {
                    plist = _engine.PassesFor(target, lat, lon, 24 * 7, IssVisibilityCalc.MinElevationDeg);
                    foreach (var p in plist)
                    {
                        var v = IssVisibilityCalc.Analyze(_engine.SamplePass(target, p.StartUtc, p.EndUtc, lat, lon, 15), lat, lon);
                        var (txt, color) = v.Kind switch
                        {
                            IssVisKind.Visible => (Loc.T($"Visibile a occhio nudo se il cielo è sereno · dalle {v.FromUtc!.Value.ToLocalTime():HH:mm:ss} alle {v.ToUtc!.Value.ToLocalTime():HH:mm:ss}", $"Visible to the naked eye if the sky is clear · {v.FromUtc!.Value.ToLocalTime():HH:mm:ss} to {v.ToUtc!.Value.ToLocalTime():HH:mm:ss}"), "#81C784"),
                            IssVisKind.SatInShadow => (Loc.T("Non visibile: la stazione è nell'ombra della Terra", "Not visible: the station is in the Earth's shadow"), "#9AA4B2"),
                            IssVisKind.SkyBright => (Loc.T("Non visibile a occhio nudo: cielo ancora chiaro (giorno o crepuscolo)", "Not visible to the naked eye: the sky is still bright (day or twilight)"), "#9AA4B2"),
                            _ => (Loc.T("Non visibile: illuminazione e cielo buio non coincidono", "Not visible: lighting and dark sky do not coincide"), "#9AA4B2"),
                        };
                        var row = new IssPassRow
                        {
                            When = $"{p.StartLocal:ddd d MMM HH:mm}",
                            Detail = Loc.T($"massimo {p.MaxTimeUtc.ToLocalTime():HH:mm:ss} a {p.MaxElevationDeg:0}° · da {p.StartAzimuthDeg:0}° {SatPassItem.Compass(p.StartAzimuthDeg)} a {p.EndAzimuthDeg:0}° {SatPassItem.Compass(p.EndAzimuthDeg)} · fine {p.EndUtc.ToLocalTime():HH:mm:ss} · {p.Duration.TotalMinutes:0} min",
                                $"max {p.MaxTimeUtc.ToLocalTime():HH:mm:ss} at {p.MaxElevationDeg:0}° · from {p.StartAzimuthDeg:0}° {SatPassItem.Compass(p.StartAzimuthDeg)} to {p.EndAzimuthDeg:0}° {SatPassItem.Compass(p.EndAzimuthDeg)} · end {p.EndUtc.ToLocalTime():HH:mm:ss} · {p.Duration.TotalMinutes:0} min"),
                            Visibility = txt, VisColor = color,
                        };
                        rows.Add(row); next ??= p.EndUtc > DateTime.UtcNow ? row : null;
                    }
                }
                catch (Exception) { }
                _ui.BeginInvoke(() =>
                {
                    _buildingPasses = false; _passObjs = plist; _dopplerKey = ""; Passes.Clear(); foreach (var r in rows) Passes.Add(r);
                    PassText = rows.Count == 0 ? Loc.T("Nessun passaggio sopra 10° nei prossimi 7 giorni (o elementi orbitali non disponibili).", "No pass above 10° in the next 7 days (or orbital elements not available).")
                        : $"{rows[0].When} · {rows[0].Detail}";
                    PassStatus = rows.Count == 0 ? "" : rows[0].Visibility;
                    PassesStatus = Loc.T($"Calcolati alle {DateTime.Now:HH:mm} (si rifanno ogni 10 minuti); orari locali. La visibilità è geometrica: Sole sotto -6° per l'osservatore, ISS illuminata, elevazione ≥ 10°; il meteo non è noto.",
                        $"Computed at {DateTime.Now:HH:mm} (redone every 10 minutes); local times. Visibility is geometric: Sun below -6° for the observer, ISS lit, elevation ≥ 10°; the weather is not known.");
                });
            });
        }
    }
}
