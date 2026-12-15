using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Events;
using SDRCrew.Web.Services.Sources;

namespace SDRCrew.Desktop.Views.Sources
{
    public sealed class SourcesTexts
    {
        public string Title => Loc.T("Sorgenti e strumenti", "Sources and tools");
        public string Subtitle => Loc.T("Dongle di rete, registrazioni, Perseus, registrazione circolare ed eventi verso l'esterno", "Network dongles, recordings, Perseus, time machine and events sent out");
        public string Note => Loc.T("Le sorgenti nuove compaiono negli elenchi «Dongle» delle schede (nella prima apertura della scheda o dopo averla fermata e riavviata).", "New sources show in the \"Dongle\" lists of the tabs (when a tab is first opened, or after stopping and starting it again).");
        public string NetTitle => Loc.T("DONGLE DI RETE (rtl_tcp)", "NETWORK DONGLES (rtl_tcp)");
        public string NetHint => Loc.T("Un RTL-SDR collegato a un altro PC o a un Raspberry Pi che esegue rtl_tcp: lo usi con tutte le schede come se fosse qui. La rete deve reggere circa 4 MB/s a 2 MS/s: meglio il cavo.", "An RTL-SDR plugged in another PC or a Raspberry Pi running rtl_tcp: you use it with every tab as if it were here. The network must carry about 4 MB/s at 2 MS/s: a cable is better.");
        public string Name => Loc.T("Nome", "Name");
        public string Host => Loc.T("Indirizzo", "Address");
        public string SpyServerLabel => Loc.T("È un SpyServer (Airspy, porta 5555)", "It is a SpyServer (Airspy, port 5555)");
        public string SpyServerTip => Loc.T("Server pubblici o tuoi che condividono un Airspy / RTL-SDR: la frequenza e la banda si scelgono qui come per una chiavetta locale. Solo ricezione; molti server pubblici hanno un solo posto.", "Public or your own servers sharing an Airspy / RTL-SDR: frequency and bandwidth are chosen here as with a local dongle. Receive only; many public servers have a single slot.");
        public string Port => Loc.T("Porta", "Port");
        public string Add => Loc.T("Aggiungi", "Add");
        public string Remove => Loc.T("Togli", "Remove");
        public string Test => Loc.T("Prova", "Test");
        public string FilesTitle => Loc.T("REGISTRAZIONI COME SORGENTE", "RECORDINGS AS A SOURCE");
        public string FilesHint => Loc.T("Un file di IQ (SigMF, cu8, cs8, cs16, cf32 o il segnale grezzo delle sonde) fa da dongle: tutte le schede lo ricevono alla velocità vera, e si sintonizza sulla sua banda. Quando finisce, ricomincia.", "An IQ file (SigMF, cu8, cs8, cs16, cf32 or the sondes' raw signal) acts as a dongle: every tab receives it at its real speed and tunes within its band. At the end it starts again.");
        public string Browse => Loc.T("Sfoglia…", "Browse…");
        public string File => Loc.T("File", "File");
        public string Format => Loc.T("Formato", "Format");
        public string Rate => Loc.T("Campioni al secondo", "Samples per second");
        public string Center => Loc.T("Frequenza centrale (MHz)", "Centre frequency (MHz)");
        public string CompatTitle => Loc.T("COSA ARRIVA DOVE (ricevitori)", "WHAT REACHES WHERE (receivers)");
        public string CompatHint => Loc.T("Valori indicativi dalle schede dei costruttori: controlla la scheda tecnica del tuo ricevitore. Se un modulo chiede una frequenza che il ricevitore non raggiunge, non vedrai nulla: non è un guasto.", "Approximate values from the makers' data sheets: check your receiver's data sheet. If a module asks for a frequency the receiver cannot reach you will see nothing: it is not a fault.");
        public string CompatTable => string.Join(Environment.NewLine, new[]
        {
            Loc.T("Ricevitore        Frequenze                         Banda      Note", "Receiver          Frequencies                       Bandwidth  Notes"),
            Loc.T("RTL-SDR           24–1700 MHz (HF: camp. diretto)   ~2,4 MHz   V3/V4: HF con campionamento diretto", "RTL-SDR           24–1700 MHz (HF: direct sampling) ~2.4 MHz  V3/V4: HF with direct sampling"),
            Loc.T("Airspy R2 / Mini  24–1800 MHz                       6–10 MHz   niente HF", "Airspy R2 / Mini  24–1800 MHz                       6–10 MHz   no HF"),
            Loc.T("Airspy HF+        0,5 kHz–31 MHz e 60–260 MHz       ~0,7 MHz   niente rtl_433, ADS-B, DAB (banda troppo larga)", "Airspy HF+        0.5 kHz–31 MHz and 60–260 MHz     ~0.7 MHz   no rtl_433, ADS-B, DAB (too wide)"),
            Loc.T("HackRF            1 MHz–6 GHz                       fino a 20  8 bit: sensibilità minore", "HackRF            1 MHz–6 GHz                       up to 20   8 bit: lower sensitivity"),
            Loc.T("SDRplay RSP       1 kHz–2 GHz                       fino a 10 MHz", "SDRplay RSP       1 kHz–2 GHz                       up to 10 MHz"),
            Loc.T("Perseus           10 kHz–40 MHz                     —          solo HF: niente FM, DAB, ADS-B, rtl_433, sonde, satelliti", "Perseus           10 kHz–40 MHz                     —          HF only: no FM, DAB, ADS-B, rtl_433, sondes, satellites"),
        });
        public string SdrplayTitle => Loc.T("SDRPLAY: OPZIONI DEL RICEVITORE", "SDRPLAY: RECEIVER OPTIONS");
        public string SdrplayHint => Loc.T("Valgono per tutte le schede e si applicano subito, anche con il ricevitore in ascolto. Sono tutti spenti all'avvio: i filtri tagliano proprio le bande che usano FM e DAB. Servono un RSP1A, RSP1B, RSP2, RSPduo o RSPdx (l'RSP1 non li ha). Nota: non provato dal vivo con un RSP.", "They apply to every tab and take effect at once, even while the receiver is listening. All are off at start: the filters cut exactly the bands FM and DAB use. They need an RSP1A, RSP1B, RSP2, RSPduo or RSPdx (the RSP1 has none). Note: not tested live with an RSP.");
        public string SdrplayBroadcast => Loc.T("Filtro notch broadcast (taglia la radio FM e le onde medie: utile per ascoltare altre bande VHF e HF)", "Broadcast notch filter (cuts FM radio and medium wave: useful to listen on other VHF and HF bands)");
        public string SdrplayDab => Loc.T("Filtro notch DAB (taglia la banda III, 174–240 MHz)", "DAB notch filter (cuts band III, 174–240 MHz)");
        public string SdrplayBiasT => Loc.T("Alimenta l'antenna (bias-T, 4,7 V): solo con un'antenna attiva; con un'antenna normale in corto circuito danneggia il ricevitore", "Power the antenna (bias-T, 4.7 V): only with an active antenna; with an ordinary antenna that is a DC short it can damage the receiver");
        public string SdrplayAntenna => Loc.T("Antenna / porta (secondo il modello: RSP2 e RSPdx hanno A, B e C o Hi-Z; l'RSPduo i due sintonizzatori e la porta Hi-Z)", "Antenna / port (depends on the model: RSP2 and RSPdx have A, B and C or Hi-Z; the RSPduo has its two tuners and the Hi-Z port)");
        public string SdrplayRate => Loc.T("Campionamento del ricevitore (più alto = più banda, ma più carico su USB e processore)", "Receiver sample rate (higher = more bandwidth, but more USB and CPU load)");
        public string SdrplayRef => Loc.T("Uscita del clock di riferimento (RSP2 e RSPduo)", "Reference clock output (RSP2 and RSPduo)");
        public string SdrplayPpm => Loc.T("Correzione di frequenza (ppm)", "Frequency correction (ppm)");
        public string SdrplayDiversityNote => Loc.T("Diversity dell'RSPduo (due sintonizzatori insieme): non ancora disponibile.", "RSPduo diversity (both tuners together): not available yet.");
        public string PerseusTitle => "PERSEUS";
        public string PerseusHint => Loc.T("Il Perseus (Microtelecom) collegato alla USB si legge direttamente: compare da solo come «Perseus  (USB)» nell'elenco Dongle delle schede di ricezione, senza file da scegliere. Serve il driver WinUSB (quello installato dal software Perseus V5 di Microtelecom; altrimenti Zadig). Funziona fino a 40 MHz. Istruzioni: docs/PERSEUS-ISTRUZIONI.md.", "A Perseus (Microtelecom) plugged into the USB is read directly: it shows up by itself as \"Perseus  (USB)\" in the Dongle list of the receiving tabs, with no file to pick. It needs the WinUSB driver (the one installed by Microtelecom's Perseus V5 software; otherwise Zadig). It works up to 40 MHz. Instructions: docs/PERSEUS-ISTRUZIONI.md.");
        public string PerseusCheck => Loc.T("Cerca il Perseus sulla USB", "Look for the Perseus on USB");
        public string PerseusExtioTitle => Loc.T("Plugin ExtIO (di riserva)", "ExtIO plug-in (fallback)");
        public string PerseusExtioHint => Loc.T("Serve solo se la lettura diretta non funziona. Richiede il driver Microtelecom più vecchio (quello con perseususb.dll) e il file ExtIO_Perseus.dll a 32 bit, di solito nella cartella di SDR#.", "Only needed if the direct way does not work. It needs the older Microtelecom driver (the one with perseususb.dll) and the 32-bit ExtIO_Perseus.dll file, usually in the SDR# folder.");
        public string PerseusFile => Loc.T("File del plugin (ExtIO_Perseus.dll)", "Plug-in file (ExtIO_Perseus.dll)");
        public string PerseusTest => Loc.T("Prova il plugin (8 secondi)", "Test the plug-in (8 seconds)");
        public string PerseusSwap => Loc.T("Scambia I e Q (se lo spettro è specchiato; vale dal prossimo avvio del Perseus)", "Swap I and Q (if the spectrum is mirrored; applies the next time the Perseus starts)");
        public string PerseusGui => Loc.T("Finestra del plugin", "Plug-in window");
        public string PerseusGuiTip => Loc.T("Solo con il plugin ExtIO: apre la sua finestra (frequenza di campionamento, attenuatore, preselettore). Il Perseus dev'essere in uso da una scheda.", "Only with the ExtIO plug-in: opens its window (sample rate, attenuator, preselector). A tab must be using the Perseus.");
        public string TmTitle => Loc.T("REGISTRAZIONE CIRCOLARE (time machine)", "TIME MACHINE");
        public string TmHint => Loc.T("Il dongle tiene sul disco gli ultimi minuti del segnale grezzo (circa 250 MB al minuto a 2 MS/s): se senti qualcosa di interessante lo salvi dopo, come registrazione SigMF. Vale per il dongle in ascolto, dall'ultima sintonia; si attiva al prossimo avvio del programma.", "The dongle keeps the last minutes of the raw signal on disk (about 250 MB per minute at 2 MS/s): if you hear something interesting you save it afterwards as a SigMF recording. It covers the dongle that is listening, since the last tuning; it turns on at the next start of the program.");
        public string TmKeep => Loc.T("Tieni gli ultimi", "Keep the last");
        public string TmSave => Loc.T("Salva gli ultimi…", "Save the last…");
        public string EventsTitle => Loc.T("EVENTI VERSO L'ESTERNO", "EVENTS SENT OUT");
        public string EventsHint => Loc.T("Allarmi del programma (squawk di emergenza, sonda in discesa vicino a te, inizio di un passaggio satellite) mandati a un indirizzo web (webhook, JSON), a un broker MQTT (porta in chiaro, senza TLS) e/o scritti in un file CSV. Tutto spento finché non lo accendi.", "Alerts of the program (emergency squawks, a sonde coming down near you, the start of a satellite pass) sent to a web address (webhook, JSON), to an MQTT broker (plain port, no TLS) and/or written to a CSV file. Everything is off until you turn it on.");
        public string Webhook => Loc.T("Webhook (POST JSON)", "Webhook (POST JSON)");
        public string Mqtt => Loc.T("MQTT", "MQTT");
        public string MqttPrefix => Loc.T("Prefisso dei topic", "Topic prefix");
        public string User => Loc.T("Utente", "User");
        public string Password => Loc.T("Password", "Password");
        public string Csv => Loc.T("File CSV", "CSV file");
        public string CsvTip => Loc.T("Vuoto = events.csv nella cartella dei dati del programma", "Empty = events.csv in the program's data folder");
        public string TestEvent => Loc.T("Manda un evento di prova", "Send a test event");
    }

    public sealed class SourcesViewModel : ObservableObject
    {
        private readonly ExtraSourcesSettings _s = ExtraSources.Load();
        private readonly EventSettings _e = EventHub.Load();
        private readonly System.Windows.Threading.Dispatcher _d;
        private string _perseusLog = "", _tmStatus = "", _netStatus = "", _eventStatus = "";

        public SourcesTexts Txt { get; } = new();
        public SourcesViewModel()
        {
            SDRCrew.Web.Services.Sdrplay.SdrplayOptions.ModelsChanged += OnSdrplayModelsChanged;
            _d = Application.Current.Dispatcher;
            foreach (var x in _s.Sources.Where(x => x.Kind == ExtraKind.NetworkRtlTcp || x.Kind == ExtraKind.NetworkSpyServer)) Networks.Add(x);
            foreach (var x in _s.Sources.Where(x => x.Kind == ExtraKind.IqFile)) Files.Add(x);
            AddNetworkCommand = new RelayCommand(AddNetwork);
            RemoveNetworkCommand = new RelayCommand(() => { if (SelectedNetwork != null) { _s.Sources.Remove(SelectedNetwork); Networks.Remove(SelectedNetwork); ExtraSources.Save(_s); } }, () => SelectedNetwork != null);
            TestNetworkCommand = new RelayCommand(() => _ = TestNetworkAsync());
            BrowseFileCommand = new RelayCommand(BrowseFile);
            AddFileCommand = new RelayCommand(AddFile);
            RemoveFileCommand = new RelayCommand(() => { if (SelectedFile != null) { _s.Sources.Remove(SelectedFile); Files.Remove(SelectedFile); ExtraSources.Save(_s); } }, () => SelectedFile != null);
            CheckPerseusCommand = new RelayCommand(() => _ = CheckPerseusAsync());
            BrowsePerseusCommand = new RelayCommand(BrowsePerseus);
            TestPerseusCommand = new RelayCommand(() => _ = TestPerseusAsync());
            PerseusGuiCommand = new RelayCommand(() => _ = PerseusGuiAsync());
            SaveTmCommand = new RelayCommand(p => _ = SaveTmAsync(p));
            TestEventCommand = new RelayCommand(() => { EventHub.Publish("test", "SDRCrew", Loc.T("Evento di prova", "Test event")); EventStatus = Loc.T("Evento di prova mandato", "Test event sent"); });
            EventHub.StatusChanged += () => _d.BeginInvoke(new Action(() => EventStatus = EventHub.Status));
        }

        // ---------------------------------------------------------------- SDRplay filters and antenna power
        public bool SdrplayBroadcastNotch { get => SDRCrew.Web.Services.Sdrplay.SdrplayOptions.BroadcastNotch; set { SDRCrew.Web.Services.Sdrplay.SdrplayOptions.BroadcastNotch = value; OnPropertyChanged(); } }
        public bool SdrplayDabNotch { get => SDRCrew.Web.Services.Sdrplay.SdrplayOptions.DabNotch; set { SDRCrew.Web.Services.Sdrplay.SdrplayOptions.DabNotch = value; OnPropertyChanged(); } }
        public bool SdrplayBiasT { get => SDRCrew.Web.Services.Sdrplay.SdrplayOptions.BiasT; set { SDRCrew.Web.Services.Sdrplay.SdrplayOptions.BiasT = value; OnPropertyChanged(); } }

        // antenna / port (depends on the model seen), hardware sample rate, reference clock output, ppm
        private static readonly (string Label, double Hz)[] SdrplayRateList =
        {
            (Loc.T("Automatico (quello che chiede la scheda)", "Automatic (what the tab asks for)"), 0),
            ("2 MS/s", 2_000_000), ("2,048 MS/s", 2_048_000), ("3 MS/s", 3_000_000), ("4 MS/s", 4_000_000), ("5 MS/s", 5_000_000),
            ("6 MS/s", 6_000_000), ("8 MS/s", 8_000_000), ("10 MS/s", 10_000_000),
        };
        public string[] SdrplayRates => Array.ConvertAll(SdrplayRateList, r => r.Label);
        public int SdrplayRateIndex
        {
            get { var hz = SDRCrew.Web.Services.Sdrplay.SdrplayOptions.HwRateHz; var k = Array.FindIndex(SdrplayRateList, r => Math.Abs(r.Hz - hz) < 1); return k < 0 ? 0 : k; }
            set { if (value < 0 || value >= SdrplayRateList.Length) return; SDRCrew.Web.Services.Sdrplay.SdrplayOptions.HwRateHz = SdrplayRateList[value].Hz; OnPropertyChanged(); }
        }

        private static byte[] SdrplayModelsWithAntenna() => System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(SDRCrew.Web.Services.Sdrplay.SdrplayOptions.SeenModels, m => SDRCrew.Web.Services.Sdrplay.SdrplayOptions.AntennaNames(m).Length > 0));
        public string[] SdrplayAntennas { get { var m = SdrplayModelsWithAntenna(); return m.Length == 0 ? SDRCrew.Web.Services.Sdrplay.SdrplayOptions.AntennaNames(4) : SDRCrew.Web.Services.Sdrplay.SdrplayOptions.AntennaNames(m[0]); } }
        public bool SdrplayAntennaVisible => true;
        public bool SdrplayAntennaEnabled => SdrplayModelsWithAntenna().Length > 0;
        public string SdrplayNoRspNote => SdrplayAntennaEnabled ? "" : Loc.T("Nessun RSP2, RSPduo o RSPdx rilevato: questi comandi si attivano quando ne collegi uno (e hai aperto una scheda di ricezione che cerca i dongle).", "No RSP2, RSPduo or RSPdx detected: these controls become active when you plug one in (and have opened a receiving tab that looks for dongles).");
        public bool SdrplayRefVisible => true;
        public bool SdrplayRefEnabled => System.Linq.Enumerable.Any(SDRCrew.Web.Services.Sdrplay.SdrplayOptions.SeenModels, m => m == 2 || m == 3);
        public int SdrplayAntennaIndex { get => SDRCrew.Web.Services.Sdrplay.SdrplayOptions.Antenna; set { if (value < 0) return; SDRCrew.Web.Services.Sdrplay.SdrplayOptions.Antenna = value; OnPropertyChanged(); } }
        public bool SdrplayRefClock { get => SDRCrew.Web.Services.Sdrplay.SdrplayOptions.RefClockOut; set { SDRCrew.Web.Services.Sdrplay.SdrplayOptions.RefClockOut = value; OnPropertyChanged(); } }
        private string? _sdrplayPpmText;
        public string SdrplayPpmText
        {
            get => _sdrplayPpmText ?? SDRCrew.Web.Services.Sdrplay.SdrplayOptions.Ppm.ToString("0.###", CultureInfo.CurrentCulture);
            set
            {
                _sdrplayPpmText = value;
                if (double.TryParse((value ?? "").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var ppm)) SDRCrew.Web.Services.Sdrplay.SdrplayOptions.Ppm = ppm;
                OnPropertyChanged();
            }
        }
        private void OnSdrplayModelsChanged()
        {
            var d = Application.Current?.Dispatcher;
            if (d == null) return;
            d.BeginInvoke(new Action(() =>
            {
                OnPropertyChanged(nameof(SdrplayAntennas)); OnPropertyChanged(nameof(SdrplayAntennaVisible)); OnPropertyChanged(nameof(SdrplayRefEnabled)); OnPropertyChanged(nameof(SdrplayAntennaEnabled)); OnPropertyChanged(nameof(SdrplayNoRspNote)); OnPropertyChanged(nameof(SdrplayAntennaIndex));
            }));
        }

        // ---------------------------------------------------------------- network
        public ObservableCollection<ExtraSource> Networks { get; } = new();
        public ExtraSource? SelectedNetwork { get => _selNet; set { if (Set(ref _selNet, value)) CommandManager.InvalidateRequerySuggested(); } }
        private ExtraSource? _selNet;
        public string NewNetName { get => _nn; set => Set(ref _nn, value); } private string _nn = "";
        public string NewNetHost { get => _nh; set => Set(ref _nh, value); } private string _nh = "";
        public string NewNetPort { get => _np; set => Set(ref _np, value); } private string _np = "1234";
        /// <summary>The address is an Airspy SpyServer (default port 5555) and not an rtl_tcp server.</summary>
        public bool NewNetIsSpy { get => _spy; set { if (Set(ref _spy, value) && (_np == "1234" || _np == "5555")) NewNetPort = value ? "5555" : "1234"; } } private bool _spy;
        public string NetStatus { get => _netStatus; private set { if (Set(ref _netStatus, value)) OnPropertyChanged(nameof(HasNetStatus)); } }
        public bool HasNetStatus => _netStatus.Length > 0;
        public ICommand AddNetworkCommand { get; }
        public ICommand RemoveNetworkCommand { get; }
        public ICommand TestNetworkCommand { get; }

        private void AddNetwork()
        {
            if (string.IsNullOrWhiteSpace(NewNetHost) || !int.TryParse(NewNetPort, out var port) || port is < 1 or > 65535) { NetStatus = Loc.T("Scrivi l'indirizzo e la porta (di solito 1234).", "Enter the address and the port (usually 1234)."); return; }
            if (Networks.Count >= ExtraSources.PerseusIndex - ExtraSources.NetworkBase) { NetStatus = Loc.T("Troppe sorgenti di rete.", "Too many network sources."); return; }
            var x = new ExtraSource { Kind = _spy ? ExtraKind.NetworkSpyServer : ExtraKind.NetworkRtlTcp, Name = string.IsNullOrWhiteSpace(NewNetName) ? NewNetHost.Trim() : NewNetName.Trim(), Host = NewNetHost.Trim(), Port = port };
            _s.Sources.Add(x); Networks.Add(x); ExtraSources.Save(_s);
            NewNetName = ""; NewNetHost = ""; NetStatus = Loc.T("Aggiunta. Provala con «Prova».", "Added. Try it with \"Test\".");
        }

        private async Task TestNetworkAsync()
        {
            var host = SelectedNetwork?.Host ?? NewNetHost.Trim(); var portText = SelectedNetwork?.Port.ToString(CultureInfo.InvariantCulture) ?? NewNetPort;
            if (host.Length == 0 || !int.TryParse(portText, out var port)) { NetStatus = Loc.T("Scegli una sorgente o scrivi indirizzo e porta.", "Pick a source or enter address and port."); return; }
            NetStatus = Loc.T("Provo…", "Trying…");
            var isSpy = SelectedNetwork != null ? SelectedNetwork.Kind == ExtraKind.NetworkSpyServer : _spy;
            var err = await ExtraSources.ProbeNetworkAsync(host, port, isSpy);
            NetStatus = err ?? (isSpy ? Loc.T($"{host}:{port} è un SpyServer: ", $"{host}:{port} is a SpyServer: ") + ExtraSources.LastProbe : Loc.T($"{host}:{port} risponde come rtl_tcp.", $"{host}:{port} answers like rtl_tcp."));
        }

        // ---------------------------------------------------------------- files
        public ObservableCollection<ExtraSource> Files { get; } = new();
        public ExtraSource? SelectedFile { get => _selFile; set { if (Set(ref _selFile, value)) CommandManager.InvalidateRequerySuggested(); } }
        private ExtraSource? _selFile;
        public IReadOnlyList<string> Formats { get; } = new[] { "cu8", "cs8", "cs16", "cf32" };
        public string NewFilePath { get => _fp; set => Set(ref _fp, value); } private string _fp = "";
        public string NewFileFormat { get => _ff; set => Set(ref _ff, value); } private string _ff = "cu8";
        public string NewFileRate { get => _fr; set => Set(ref _fr, value); } private string _fr = "2048000";
        public string NewFileCenter { get => _fc; set => Set(ref _fc, value); } private string _fc = "100";
        public bool NewFileLoop { get => _fl; set => Set(ref _fl, value); } private bool _fl = true;
        public string FileStatus { get => _fileStatus; private set { if (Set(ref _fileStatus, value)) OnPropertyChanged(nameof(HasFileStatus)); } } private string _fileStatus = "";
        public bool HasFileStatus => _fileStatus.Length > 0;
        public ICommand BrowseFileCommand { get; }
        public ICommand AddFileCommand { get; }
        public ICommand RemoveFileCommand { get; }

        private static double ParseRate(string text)
        {
            text = text.Trim().Replace(',', '.').ToLowerInvariant();
            var mul = 1.0;
            if (text.EndsWith("m")) { mul = 1e6; text = text[..^1]; } else if (text.EndsWith("k")) { mul = 1e3; text = text[..^1]; }
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v * mul : 0;
        }

        private void BrowseFile()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = Loc.T("Registrazioni IQ|*.sigmf-meta;*.sigmf-data;*.cu8;*.cs8;*.cs16;*.cf32;*.cfile;*.iq16;*.iq;*.bin;*.raw|Tutti i file|*.*", "IQ recordings|*.sigmf-meta;*.sigmf-data;*.cu8;*.cs8;*.cs16;*.cf32;*.cfile;*.iq16;*.iq;*.bin;*.raw|All files|*.*") };
            if (dlg.ShowDialog() != true) return;
            var path = dlg.FileName;
            var meta = path.EndsWith(".sigmf-data", StringComparison.OrdinalIgnoreCase) ? path[..^".sigmf-data".Length] + ".sigmf-meta" : path;
            if (meta.EndsWith(".sigmf-meta", StringComparison.OrdinalIgnoreCase) && File.Exists(meta) && ExtraSources.FromSigMf(meta) is { } sm)
            {
                NewFilePath = sm.Path; NewFileFormat = sm.Format; NewFileRate = sm.SampleRate.ToString("0", CultureInfo.InvariantCulture); NewFileCenter = sm.CenterMHz.ToString("0.######", CultureInfo.InvariantCulture);
                FileStatus = Loc.T("SigMF letto: velocità e frequenza vengono dal file. Premi «Aggiungi».", "SigMF read: rate and frequency come from the file. Press \"Add\"."); return;
            }
            NewFilePath = path;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            NewFileFormat = ext switch { ".cs8" => "cs8", ".cs16" or ".iq16" => "cs16", ".cf32" or ".cfile" => "cf32", _ => "cu8" };
            if (ext == ".iq16") NewFileRate = "96000";                                     // the sondes' raw signal
            var name = Path.GetFileNameWithoutExtension(path);
            var mhz = Regex.Match(name, @"(\d{1,4}(?:\.\d+)?)\s*MHz", RegexOptions.IgnoreCase);
            if (mhz.Success) NewFileCenter = mhz.Groups[1].Value;
            var hz = Regex.Match(name, @"(\d{5,8})\s*(?:Hz|sps|sr)", RegexOptions.IgnoreCase);
            if (hz.Success) NewFileRate = hz.Groups[1].Value;
            FileStatus = Loc.T("Controlla formato, velocità e frequenza centrale e premi «Aggiungi».", "Check the format, the rate and the centre frequency and press \"Add\".");
        }

        private void AddFile()
        {
            var rate = ParseRate(NewFileRate);
            if (!File.Exists(NewFilePath) || rate < 1000 || !double.TryParse(NewFileCenter.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var center))
            { FileStatus = Loc.T("Scegli un file e scrivi velocità (es. 2048000 o 2.4M) e frequenza centrale in MHz.", "Pick a file and enter the rate (e.g. 2048000 or 2.4M) and the centre frequency in MHz."); return; }
            if (Files.Count >= ExtraSources.NetworkBase - ExtraSources.FileBase) { FileStatus = Loc.T("Troppi file.", "Too many files."); return; }
            var x = new ExtraSource { Kind = ExtraKind.IqFile, Name = Path.GetFileNameWithoutExtension(NewFilePath), Path = NewFilePath, Format = NewFileFormat, SampleRate = rate, CenterMHz = center, Loop = NewFileLoop };
            _s.Sources.Add(x); Files.Add(x); ExtraSources.Save(_s);
            FileStatus = Loc.T("Aggiunto: lo trovi nell'elenco «Dongle» come «File: …».", "Added: you find it in the \"Dongle\" list as \"File: …\".");
        }

        // ---------------------------------------------------------------- Perseus
        public string PerseusPath { get => _s.PerseusExtioPath; set { if (_s.PerseusExtioPath == value) return; _s.PerseusExtioPath = value ?? ""; ExtraSources.Save(_s); OnPropertyChanged(); } }
        public bool PerseusSwapIq { get => _s.PerseusSwapIq; set { if (_s.PerseusSwapIq == value) return; _s.PerseusSwapIq = value; ExtraSources.Save(_s); OnPropertyChanged(); } }
        public string PerseusLog { get => _perseusLog; private set { if (Set(ref _perseusLog, value)) OnPropertyChanged(nameof(HasPerseusLog)); } }
        public bool HasPerseusLog => _perseusLog.Length > 0;
        public ICommand CheckPerseusCommand { get; }
        public ICommand BrowsePerseusCommand { get; }
        public ICommand TestPerseusCommand { get; }
        public ICommand PerseusGuiCommand { get; }

        private void BrowsePerseus()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "ExtIO (*.dll)|*.dll", FileName = "ExtIO_Perseus.dll" };
            if (dlg.ShowDialog() == true) PerseusPath = dlg.FileName;
        }

        private async Task CheckPerseusAsync()
        {
            PerseusLog = Loc.T("Cerco il Perseus…", "Looking for the Perseus…");
            PerseusLog = await Task.Run(SDRCrew.Web.Services.Perseus.PerseusProbe.Describe);
        }

        private async Task TestPerseusAsync()
        {
            var host = PlatformPaths.BundledTool("perseus", "perseus-host");
            if (!File.Exists(PerseusPath)) { PerseusLog = Loc.T("Scegli prima il file ExtIO_Perseus.dll.", "Pick the ExtIO_Perseus.dll file first."); return; }
            if (!File.Exists(host)) { PerseusLog = Loc.T("Programma di appoggio non trovato: ", "Helper program not found: ") + host; return; }
            PerseusLog = Loc.T("Provo il Perseus (ci vogliono circa 10 secondi)…", "Testing the Perseus (it takes about 10 seconds)…");
            try
            {
                var psi = new ProcessStartInfo(host) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(host)! };
                psi.ArgumentList.Add(PerseusPath); psi.ArgumentList.Add("--test"); if (PerseusSwapIq) psi.ArgumentList.Add("--swap-iq");
                using var p = SDRCrew.Web.Services.ExternalTool.Start(psi)!;
                var err = p.StandardError.ReadToEndAsync(); var outp = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(40000)) { try { p.Kill(true); } catch { } }
                PerseusLog = PerseusPreflight() + ((await err) + (await outp)).Trim();
            }
            catch (Exception ex) { PerseusLog = ex.Message; }
        }

        // What the folder of the plug-in holds: the Perseus needs its driver DLL and the FPGA files (.sbs) beside the ExtIO, and the ExtIO version matters on Windows 10/11
        private string PerseusPreflight()
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(PerseusPath))!;
                var ver = System.Diagnostics.FileVersionInfo.GetVersionInfo(PerseusPath);
                var sbs = Directory.GetFiles(dir, "*.sbs").Length;
                var usb = File.Exists(Path.Combine(dir, "perseususb.dll"));
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(Loc.T($"Plugin: {Path.GetFileName(PerseusPath)} versione {(string.IsNullOrEmpty(ver.FileVersion) ? "?" : ver.FileVersion)} in {dir}", $"Plug-in: {Path.GetFileName(PerseusPath)} version {(string.IsNullOrEmpty(ver.FileVersion) ? "?" : ver.FileVersion)} in {dir}"));
                sb.AppendLine(usb ? "✔ perseususb.dll" : Loc.T("✘ perseususb.dll non è nella stessa cartella (installa il driver Microtelecom o copia il file accanto all'ExtIO)", "✘ perseususb.dll is not in the same folder (install the Microtelecom driver or copy the file next to the ExtIO)"));
                sb.AppendLine(sbs > 0 ? Loc.T($"✔ {sbs} file .sbs (FPGA)", $"✔ {sbs} .sbs (FPGA) files")
                                      : Loc.T("✘ nessun file .sbs accanto all'ExtIO: copiali dal pacchetto del driver (senza, compare «FPGA file not found»)", "✘ no .sbs files next to the ExtIO: copy them from the driver package (without them \"FPGA file not found\" appears)"));
                sb.AppendLine(Loc.T("Se non parte: prova un'altra versione dell'ExtIO (2v4a, poi 2v3b); su Windows 11 il driver Microtelecom «PerseusDriversUpdate2016a1»; avvia una volta il programma Perseus originale per «resettare» la scheda.",
                                    "If it does not start: try another ExtIO version (2v4a, then 2v3b); on Windows 11 the Microtelecom driver \"PerseusDriversUpdate2016a1\"; run the original Perseus program once to \"reset\" the receiver."));
                sb.AppendLine();
                return sb.ToString();
            }
            catch { return ""; }
        }

        private async Task PerseusGuiAsync()
        {
            try
            {
                await RtlTcpHub.Instance.EnsureAsync(ExtraSources.PerseusIndex);
                if (!RtlTcpHub.Instance.SendHelperCommand(ExtraSources.PerseusIndex, "gui")) PerseusLog = Loc.T("Questa finestra c'è solo con il plugin ExtIO. Con la lettura diretta dalla USB attenuatore e preselettore seguono da soli il guadagno e la frequenza.", "This window exists only with the ExtIO plug-in. With the direct USB reading the attenuator and preselector follow the gain and the frequency by themselves.");
            }
            catch (Exception ex) { PerseusLog = ex.Message; }
        }

        // ---------------------------------------------------------------- time machine
        public IReadOnlyList<int> TmChoices { get; } = new[] { 0, 1, 2, 5, 10 };
        public IReadOnlyList<int> TmSaveChoices { get; } = new[] { 1, 2, 5, 10 };
        public int TmMinutes { get => _s.TimeMachineMinutes; set { if (_s.TimeMachineMinutes == value) return; _s.TimeMachineMinutes = value; ExtraSources.Save(_s); OnPropertyChanged(); TmStatus = value == 0 ? Loc.T("Spenta (al prossimo avvio).", "Off (at the next start).") : Loc.T($"Ultimi {value} minuti (dal prossimo avvio del programma).", $"Last {value} minutes (from the next start of the program)."); } }
        public string TmStatus { get => _tmStatus; private set { if (Set(ref _tmStatus, value)) OnPropertyChanged(nameof(HasTmStatus)); } }
        public bool HasTmStatus => _tmStatus.Length > 0;
        public ICommand SaveTmCommand { get; }

        private async Task SaveTmAsync(object? param)
        {
            var minutes = param is int m ? m : int.TryParse(param?.ToString(), out var mm) ? mm : 1;
            var dlg = new Microsoft.Win32.SaveFileDialog { FileName = $"sdrcrew_{DateTime.Now:yyyyMMdd_HHmmss}.sigmf-data", Filter = "SigMF (*.sigmf-data)|*.sigmf-data" };
            if (dlg.ShowDialog() != true) return;
            TmStatus = Loc.T("Salvo…", "Saving…");
            try { var bytes = await RtlTcpHub.Instance.SaveTimeMachineAsync(minutes * 60.0, dlg.FileName); TmStatus = Loc.T($"Salvati {bytes / 1e6:0.#} MB: {dlg.FileName} (+ il file .sigmf-meta). Puoi aggiungerlo come sorgente qui sopra.", $"Saved {bytes / 1e6:0.#} MB: {dlg.FileName} (+ the .sigmf-meta file). You can add it as a source above."); }
            catch (Exception ex) { TmStatus = ex.Message; }
        }

        // ---------------------------------------------------------------- events
        public bool WebhookEnabled { get => _e.WebhookEnabled; set { _e.WebhookEnabled = value; EventHub.Save(_e); OnPropertyChanged(); } }
        public string WebhookUrl { get => _e.WebhookUrl; set { _e.WebhookUrl = value?.Trim() ?? ""; EventHub.Save(_e); OnPropertyChanged(); } }
        public bool MqttEnabled { get => _e.MqttEnabled; set { _e.MqttEnabled = value; EventHub.Save(_e); OnPropertyChanged(); } }
        public string MqttHost { get => _e.MqttHost; set { _e.MqttHost = value?.Trim() ?? ""; EventHub.Save(_e); OnPropertyChanged(); } }
        public string MqttPortText { get => _e.MqttPort.ToString(CultureInfo.InvariantCulture); set { if (int.TryParse(value, out var p) && p is > 0 and < 65536) { _e.MqttPort = p; EventHub.Save(_e); } OnPropertyChanged(); } }
        public string MqttPrefix { get => _e.MqttTopicPrefix; set { _e.MqttTopicPrefix = value?.Trim() ?? ""; EventHub.Save(_e); OnPropertyChanged(); } }
        public string MqttUser { get => _e.MqttUser; set { _e.MqttUser = value ?? ""; EventHub.Save(_e); OnPropertyChanged(); } }
        public string MqttPassword { get => _e.MqttPassword; set { _e.MqttPassword = value ?? ""; EventHub.Save(_e); OnPropertyChanged(); } }
        public bool CsvEnabled { get => _e.CsvEnabled; set { _e.CsvEnabled = value; EventHub.Save(_e); OnPropertyChanged(); } }
        public string CsvPath { get => _e.CsvPath; set { _e.CsvPath = value?.Trim() ?? ""; EventHub.Save(_e); OnPropertyChanged(); } }
        public string EventStatus { get => _eventStatus; private set { if (Set(ref _eventStatus, value)) OnPropertyChanged(nameof(HasEventStatus)); } }
        public bool HasEventStatus => _eventStatus.Length > 0;
        public ICommand TestEventCommand { get; }
    }
}
