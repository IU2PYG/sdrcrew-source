using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services.SigId;

namespace SDRCrew.Desktop.Views.SigId
{
    /// <summary>One frequency of a signal in the database, with a button that tunes the SDR tab to it.</summary>
    public sealed class SigIdFreqItem
    {
        public SigIdFreqItem(long hz, string text, ICommand tune) { Hz = hz; Text = text; TuneCommand = tune; }
        public long Hz { get; }
        public string Text { get; }
        public ICommand TuneCommand { get; }
        public string TuneLabel => Loc.T("Sintonizza", "Tune");
        public string TuneTip => Loc.T("Apre la scheda SDR su questa frequenza (e sul modo del segnale, se il database lo indica)", "Opens the SDR tab on this frequency (and on the signal's mode, when the database gives one)");
    }

    public sealed class SigIdTexts
    {
        public string Title => Loc.T("Identifica segnale", "Identify signal");
        public string Subtitle => Loc.T("Cerca nel Signal Identification Wiki per frequenza, larghezza di banda e caratteristiche", "Search the Signal Identification Wiki by frequency, bandwidth and features");
        public string DownloadTitle => Loc.T("ARCHIVIO DEI SEGNALI", "SIGNAL DATABASE");
        public string DownloadHint => Loc.T("L'archivio (circa 580 segnali con spettro e audio, qualche centinaio di MB) non è nel programma: lo scarichi una volta sola dalla pubblicazione ufficiale di Artemis-Database su GitHub, e SDRCrew ne controlla l'impronta SHA-256 prima di usarlo.", "The database (about 580 signals with spectrum pictures and audio, a few hundred MB) is not part of the program: you download it once from the official Artemis-Database release on GitHub, and SDRCrew checks its SHA-256 before using it.");
        public string Download => Loc.T("Scarica l'archivio", "Download the database");
        public string Update => Loc.T("Cerca un aggiornamento", "Check for an update");
        public string Frequency => Loc.T("Frequenza (MHz)", "Frequency (MHz)");
        public string Tolerance => Loc.T("Tolleranza", "Tolerance");
        public string Bandwidth => Loc.T("Larghezza di banda (kHz)", "Bandwidth (kHz)");
        public string TextSearch => Loc.T("Testo (nome o descrizione)", "Text (name or description)");
        public string Category => Loc.T("Categoria", "Category");
        public string Modulation => Loc.T("Modulazione", "Modulation");
        public string Mode => Loc.T("Modo", "Mode");
        public string Location => Loc.T("Paese / zona", "Country / area");
        public string Search => Loc.T("Cerca", "Search");
        public string Clear => Loc.T("Azzera", "Clear");
        public string Results => Loc.T("RISULTATI", "RESULTS");
        public string Frequencies => Loc.T("Frequenze", "Frequencies");
        public string Bandwidths => Loc.T("Larghezze di banda", "Bandwidths");
        public string OpenWiki => Loc.T("Apri la pagina del wiki", "Open the wiki page");
        public string PlayAudio => Loc.T("Ascolta l'esempio audio", "Play the audio sample");
        public string Credits => Loc.T("Dati: Signal Identification Wiki (sigidwiki.com), raccolti da Artemis-Database di AresValley (github.com/AresValley/Artemis-Database). Logo e uso dei dati con il consenso dell'autore. SDRCrew non include codice di Artemis: legge soltanto l'archivio pubblicato. Le descrizioni in italiano sono una traduzione automatica dell'originale inglese.","Data: Signal Identification Wiki (sigidwiki.com), collected by AresValley's Artemis-Database (github.com/AresValley/Artemis-Database). Logo and use of the data with the author's consent. SDRCrew contains no Artemis code: it only reads the published database.");
        public string Pick => Loc.T("Scegli un segnale dall'elenco.", "Pick a signal from the list.");
        public string Any => Loc.T("(tutte)", "(any)");
    }

    public sealed record SigIdTolerance(string Label, double Hz);

    public sealed class SigIdViewModel : ObservableObject
    {
        private SigIdDatabase? _db;
        private string _freq = "", _bw = "", _text = "", _status = "", _phase = "";
        private double _progress;
        private bool _busy;
        private string _category, _modulation, _mode, _location;
        private SigIdTolerance _tol;
        private SigIdHit? _selected;
        private BitmapImage? _image;

        public SigIdTexts Txt { get; } = new();
        public ObservableCollection<SigIdHit> Hits { get; } = new();
        public ObservableCollection<string> Categories { get; } = new();
        public ObservableCollection<string> Modulations { get; } = new();
        public ObservableCollection<string> Modes { get; } = new();
        public ObservableCollection<string> Locations { get; } = new();
        public IReadOnlyList<SigIdTolerance> Tolerances { get; } = new[]
        {
            new SigIdTolerance("± 1 kHz", 1e3), new SigIdTolerance("± 5 kHz", 5e3), new SigIdTolerance("± 25 kHz", 25e3),
            new SigIdTolerance("± 100 kHz", 100e3), new SigIdTolerance("± 1 MHz", 1e6),
        };

        public ICommand SearchCommand { get; }
        public ICommand ClearCommand { get; }
        public ICommand DownloadCommand { get; }
        public ICommand OpenWikiCommand { get; }
        public ICommand PlayAudioCommand { get; }
        public ICommand OpenDecoderCommand { get; }
        public ICommand CompareCommand { get; }
        public ICommand ConfirmCommand { get; }
        public ICommand ExportCommand { get; }
        public ICommand ContributeCommand { get; }
        public string ContributeText => Loc.T("Aiutaci a migliorare l'identificazione…", "Help us improve identification…");
        public string ContributeTip => Loc.T("Prepara un piccolo file con le misure dei tuoi esempi (senza audio né segnale registrato) e apre la pagina dove caricarlo.", "Prepares a small file with the measurements of your examples (no audio, no recorded signal) and opens the page to hand it in.");
        public string ConfirmText => Loc.T("✓ È questo", "✓ This is it");
        public string ExportText => Loc.T("Esporta i miei esempi", "Export my examples");
        public string CompareText => Loc.T("Verifica sui miei segnali", "Check against my signals");
        private SigIdDecoders.Target? DecoderTarget => _selected == null ? null : SigIdDecoders.For(_selected.Signal);
        public bool HasDecoder => DecoderTarget != null;
        public string DecoderText => DecoderTarget is { } t ? Loc.T($"Apri nella scheda {t.TitleIt}", $"Open in the {t.TitleEn} tab") : "";

        public SigIdViewModel()
        {
            _tol = Tolerances[1];
            _category = _modulation = _mode = _location = Txt.Any;
            SearchCommand = new RelayCommand(RunSearch, () => _db != null);
            ClearCommand = new RelayCommand(Clear);
            DownloadCommand = new RelayCommand(async () => await DownloadAsync(), () => !_busy);
            OpenWikiCommand = new RelayCommand(() => { if (_selected != null) OpenShell(_selected.Signal.Url); }, () => _selected != null && _selected.Signal.Url.StartsWith("http"));
            PlayAudioCommand = new RelayCommand(() => { var p = _selected == null ? null : _db?.AudioPath(_selected.Signal); if (p != null) OpenShell(p); }, () => HasAudio);
            ConfirmCommand = new RelayCommand(() => { if (_selected != null) { SigIdPrefs.Confirm(_selected.Signal); Status = Loc.T($"Segnato: «{_selected.Signal.Name}» salirà nei risultati simili.", $"Marked: \"{_selected.Signal.Name}\" will rise in similar searches."); } }, () => _selected != null);
            ExportCommand = new RelayCommand(() =>
            {
                try
                {
                    var path = System.IO.Path.Combine(SDRCrew.Web.Services.PlatformPaths.Desktop, "SDRCrew-esempi-segnali.zip");
                    SigIdPrefs.ExportSamples(path);
                    Status = Loc.T($"Esempi esportati in {path}. Non e' stato inviato nulla: mandalo tu agli sviluppatori solo se vuoi.", $"Examples exported to {path}. Nothing was sent: send it to the developers yourself only if you wish.");
                }
                catch (Exception ex) { Status = ex.Message; }
            });
            ContributeCommand = new RelayCommand(async () => await ContributeAsync());
            CompareCommand = new RelayCommand(async () => { Measured = Loc.T("Verifico…", "Checking…"); Measured = await Task.Run(SignalSampleStore.Compare); }, () => _db != null);
            OpenDecoderCommand = new RelayCommand(() => { if (DecoderTarget is { } t) (System.Windows.Application.Current.MainWindow as MainWindow)?.ShowTab(t.TabKey); }, () => HasDecoder);
            TryLoad();
        }

        public bool HasDb => _db != null;
        public bool NoDb => _db == null;
        public string DbInfo => _db == null ? "" : Loc.T($"Archivio v{_db.Version} del {_db.Date}: {_db.Signals.Count} segnali", $"Database v{_db.Version} of {_db.Date}: {_db.Signals.Count} signals");

        public string Freq { get => _freq; set => Set(ref _freq, value); }
        public string Bw { get => _bw; set => Set(ref _bw, value); }
        public string Text { get => _text; set => Set(ref _text, value); }
        public SigIdTolerance Tol { get => _tol; set => Set(ref _tol, value); }
        public string Category { get => _category; set { if (Set(ref _category, value) && _db != null) RunSearch(); } }
        public string Modulation { get => _modulation; set { if (Set(ref _modulation, value) && _db != null) RunSearch(); } }
        public string Mode { get => _mode; set { if (Set(ref _mode, value) && _db != null) RunSearch(); } }
        public string Location { get => _location; set { if (Set(ref _location, value) && _db != null) RunSearch(); } }
        /// <summary>Symbol rate and kind of modulation of the last measurement; they reorder the hits (see SigIdSearch).</summary>
        public SignalTraits? Traits { get; set; }
        public ClassGuess[]? Guesses { get; set; }
        public SignalMeasurement? Measurement { get; set; }
        private string _measured = "";
        public string Measured { get => _measured; set { Set(ref _measured, value); OnPropertyChanged(nameof(HasMeasured)); } }
        public bool HasMeasured => _measured.Length > 0;
        public string Status { get => _status; private set { Set(ref _status, value); OnPropertyChanged(nameof(HasStatus)); } }
        public bool HasStatus => _status.Length > 0;
        public bool Busy { get => _busy; private set { Set(ref _busy, value); OnPropertyChanged(nameof(NotBusy)); } }
        public bool NotBusy => !_busy;
        public double Progress { get => _progress; private set => Set(ref _progress, value); }
        public string Phase { get => _phase; private set => Set(ref _phase, value); }

        public SigIdHit? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                _image = null;
                var p = value == null ? null : _db?.ImagePath(value.Signal);
                if (p != null)
                {
                    try
                    {
                        var b = new BitmapImage();
                        b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.UriSource = new Uri(p); b.EndInit(); b.Freeze();
                        _image = b;
                    }
                    catch { _image = null; }
                }
                OnPropertyChanged(nameof(Image)); OnPropertyChanged(nameof(HasImage)); OnPropertyChanged(nameof(HasAudio)); OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(HasDecoder)); OnPropertyChanged(nameof(DecoderText));
                OnPropertyChanged(nameof(DetailName)); OnPropertyChanged(nameof(DetailMeta)); OnPropertyChanged(nameof(DetailFreqs));
                OnPropertyChanged(nameof(DetailBws)); OnPropertyChanged(nameof(DetailText));
                RebuildFreqItems();
            }
        }

        public bool HasSelection => _selected != null;
        public BitmapImage? Image => _image;
        public bool HasImage => _image != null;
        public bool HasAudio => _selected != null && _db?.AudioPath(_selected.Signal) != null;
        public string DetailName => _selected?.Signal.Name ?? "";
        public string DetailMeta
        {
            get
            {
                if (_selected == null) return "";
                var s = _selected.Signal; var parts = new List<string>();
                if (s.Categories.Count > 0) parts.Add(string.Join(", ", s.Categories));
                if (s.Modulations.Count > 0) parts.Add(Loc.T("Modulazione: ", "Modulation: ") + string.Join(", ", s.Modulations));
                if (s.Modes.Count > 0) parts.Add(Loc.T("Modo: ", "Mode: ") + string.Join(", ", s.Modes));
                if (s.Locations.Count > 0) parts.Add(Loc.T("Dove: ", "Where: ") + string.Join(", ", s.Locations));
                return string.Join("\n", parts);
            }
        }
        public string DetailFreqs => _selected == null ? "" : Values(_selected.Signal.Frequencies);

        /// <summary>The frequencies of the selected signal as rows with a tune button.</summary>
        public ObservableCollection<SigIdFreqItem> FreqItems { get; } = new();

        private void RebuildFreqItems()
        {
            FreqItems.Clear();
            if (_selected == null) return;
            var signal = _selected.Signal;
            foreach (var f in signal.Frequencies.Take(40))
            {
                var hz = f.Value;
                var text = SigIdSearch.FormatHz(hz) + (f.Note.Length > 0 ? "  (" + SigIdText.Plain(f.Note).Replace("\n", " ") + ")" : "");
                FreqItems.Add(new SigIdFreqItem(hz, text, new RelayCommand(() => TuneSdr(hz, signal))));
            }
        }

        // the demodulation mode the database suggests for a signal (null = leave the SDR tab's mode as it is)
        private static SDRCrew.Web.Models.DemodMode? ModeFor(SigIdSignal s)
        {
            var words = s.Modes.Concat(s.Modulations).Select(x => x.Trim().ToUpperInvariant()).ToList();
            bool Has(params string[] names) => words.Any(w => names.Any(n => w == n || w.StartsWith(n + " ") || w.StartsWith(n + "/") || w.EndsWith(" " + n)));
            if (Has("USB")) return SDRCrew.Web.Models.DemodMode.Usb;
            if (Has("LSB")) return SDRCrew.Web.Models.DemodMode.Lsb;
            if (Has("CW")) return SDRCrew.Web.Models.DemodMode.Cw;
            if (Has("WFM")) return SDRCrew.Web.Models.DemodMode.Wfm;
            if (Has("NFM", "FM")) return SDRCrew.Web.Models.DemodMode.Nfm;
            if (Has("AM")) return SDRCrew.Web.Models.DemodMode.Am;
            return null;
        }

        private static void TuneSdr(long hz, SigIdSignal signal) =>
            (Application.Current.MainWindow as MainWindow)?.TuneSdr(hz, ModeFor(signal));
        public string DetailBws => _selected == null ? "" : Values(_selected.Signal.Bandwidths);
        public string DetailText => _selected == null ? "" : SigIdText.Plain(_selected.Signal.LocalDescription);

        private static string Values(List<SigIdValue<long>> v) =>
            string.Join("\n", v.Take(40).Select(x => SigIdSearch.FormatHz(x.Value) + (x.Note.Length > 0 ? "  (" + SigIdText.Plain(x.Note).Replace("\n", " ") + ")" : "")));

        private void TryLoad()
        {
            _db = null;
            var f = SigIdDatabase.InstalledFolder();
            if (f != null)
            {
                try { _db = SigIdDatabase.Load(f); }
                catch (Exception ex) { Status = Loc.T("Archivio illeggibile: ", "Unreadable database: ") + ex.Message; }
            }
            Categories.Clear(); Modulations.Clear(); Modes.Clear(); Locations.Clear();
            Categories.Add(Txt.Any); Modulations.Add(Txt.Any); Modes.Add(Txt.Any); Locations.Add(Txt.Any);
            if (_db != null)
            {
                foreach (var x in _db.Categories) Categories.Add(x);
                foreach (var x in _db.ModulationNames) Modulations.Add(x);
                foreach (var x in _db.ModeNames) Modes.Add(x);
                foreach (var x in _db.LocationNames) Locations.Add(x);
            }
            OnPropertyChanged(nameof(HasDb)); OnPropertyChanged(nameof(NoDb)); OnPropertyChanged(nameof(DbInfo));
            if (_db != null) RunSearch();
            if (_db != null && SigIdPrefs.DueForUpdateCheck()) _ = CheckForNewVersionAsync();
        }

        /// <summary>Once a week at most: asks the official release list whether a newer database exists and only says so (the download stays the user's click).</summary>
        private async Task CheckForNewVersionAsync()
        {
            try
            {
                var rel = await SigIdDownloader.GetLatestAsync();
                if (_db != null && rel.Version > _db.Version)
                    Application.Current.Dispatcher.Invoke(() => Status = Loc.T($"È disponibile l'archivio v{rel.Version} (hai la v{_db.Version}): premi «Cerca un aggiornamento» per scaricarlo.", $"Database v{rel.Version} is available (you have v{_db.Version}): press \"Check for an update\" to download it."));
            }
            catch { /* offline or rate-limited: nothing to say */ }
        }

        private static double ParseNumber(string s)
        {
            s = s.Trim().Replace(',', '.');
            return s.Length > 0 && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 0;
        }

        private void RunSearch()
        {
            if (_db == null) return;
            var q = new SigIdQuery
            {
                FrequencyHz = ParseNumber(_freq) * 1e6, FrequencyToleranceHz = _tol.Hz, BandwidthHz = ParseNumber(_bw) * 1e3, Text = _text,
                Category = Pick(_category), Modulation = Pick(_modulation), Mode = Pick(_mode), Location = Pick(_location),
                Traits = Traits, Guesses = Guesses, Measurement = Measurement,
            };
            var hits = SigIdSearch.Run(_db, q);
            Hits.Clear();
            foreach (var h in hits.Take(300)) Hits.Add(h);
            Status = hits.Count == 0 ? Loc.T("Nessun segnale corrisponde.", "No signal matches.")
                : hits.Count > 300 ? Loc.T($"{hits.Count} segnali: mostro i primi 300, restringi la ricerca.", $"{hits.Count} signals: showing the first 300, narrow the search.")
                : Loc.T($"{hits.Count} segnali.", $"{hits.Count} signals.");
            Selected = Hits.FirstOrDefault();
        }

        private string? Pick(string v) => v == Txt.Any ? null : v;

        private void Clear()
        {
            Traits = null; Guesses = null; Measurement = null; Measured = "";
            _freq = _bw = _text = ""; _category = _modulation = _mode = _location = Txt.Any;
            OnPropertyChanged(nameof(Freq)); OnPropertyChanged(nameof(Bw)); OnPropertyChanged(nameof(Text));
            OnPropertyChanged(nameof(Category)); OnPropertyChanged(nameof(Modulation)); OnPropertyChanged(nameof(Mode)); OnPropertyChanged(nameof(Location));
            RunSearch();
        }

        /// <summary>Called by the rest of the program (and the screenshot hook) to search a given frequency.</summary>
        public void SearchFrequency(double mhz, double? bwKhz = null)
        {
            Freq = mhz.ToString("0.######", CultureInfo.InvariantCulture); Bw = bwKhz is > 0 ? bwKhz.Value.ToString("0.###", CultureInfo.InvariantCulture) : "";
            RunSearch();
            if (Hits.Count == 0 && Bw.Length > 0)
            {
                // nothing with that bandwidth: show what is on the frequency regardless of width
                Bw = "";
                RunSearch();
                if (Hits.Count > 0) Status = Loc.T($"Nessun segnale con quella larghezza di banda; {Hits.Count} sulla frequenza a prescindere dalla banda.", $"No signal with that bandwidth; {Hits.Count} on the frequency whatever the bandwidth.");
            }
        }

        private async Task DownloadAsync()
        {
            Busy = true; Progress = 0; Phase = ""; Status = Loc.T("Cerco l'ultima versione…", "Looking for the latest version…");
            try
            {
                var rel = await SigIdDownloader.GetLatestAsync();
                if (_db != null && rel.Version <= _db.Version) { Status = Loc.T($"Hai già la versione più recente (v{_db.Version}).", $"You already have the latest version (v{_db.Version})."); return; }
                var prog = new Progress<(string Phase, double Fraction)>(p =>
                {
                    Progress = p.Fraction * 100;
                    Phase = p.Phase switch { "download" => Loc.T("Scaricamento", "Downloading"), "verifica" => Loc.T("Verifica SHA-256", "Checking SHA-256"), "estrazione" => Loc.T("Estrazione", "Unpacking"), _ => "" };
                });
                Status = Loc.T($"Scarico {rel.AssetName} ({rel.Size / 1048576} MB)…", $"Downloading {rel.AssetName} ({rel.Size / 1048576} MB)…");
                await SigIdDownloader.InstallAsync(rel, prog);
                SigIdService.Reload();
                TryLoad();
                Status = Loc.T("Archivio pronto.", "Database ready.");
            }
            catch (Exception ex) { Status = Loc.T("Scaricamento non riuscito: ", "Download failed: ") + ex.Message; }
            finally { Busy = false; Phase = ""; Progress = 0; }
        }

        /// <summary>The user hands in the measurements of their saved examples: asks first, writes the small file on the Desktop, opens the upload page. Nothing is sent by the program itself.</summary>
        private async Task ContributeAsync()
        {
            var n = SignalSampleStore.Names().Count;
            if (n == 0)
            {
                Status = Loc.T("Non hai ancora esempi: nella scheda SDR premi «Salva come esempio» su un segnale che riconosci.", "You have no examples yet: in the SDR tab press \"Save as example\" on a signal you recognise.");
                return;
            }
            var text = Loc.T(
                $"Il programma prepara un piccolo file con i tuoi {n} esempi salvati. Per ognuno contiene:\n" +
                "  • l'etichetta che hai scritto e la frequenza\n" +
                "  • le misure (banda, rapporto segnale/rumore, velocità dei simboli…)\n" +
                "  • un'immagine molto grossolana dello spettro (circa 6 KB)\n\n" +
                "NON contiene audio, né il segnale registrato, né nominativo, posizione o ora. Dall'immagine non si può ricostruire nessun suono.\n\n" +
                "Il file non parte da solo: viene messo sul Desktop, si apre la pagina di caricamento e sei tu a trascinarlo lì.\n\nVuoi procedere?",
                $"The program prepares a small file with your {n} saved examples. For each one it holds:\n" +
                "  • the label you wrote and the frequency\n" +
                "  • the measurements (bandwidth, signal-to-noise ratio, symbol rate…)\n" +
                "  • a very coarse picture of the spectrum (about 6 KB)\n\n" +
                "It does NOT hold audio, the recorded signal, callsign, position or time. No sound can be rebuilt from the picture.\n\n" +
                "The file is not sent by itself: it is put on the Desktop, the upload page opens and you drag it there.\n\nDo you want to go on?");
            if (SDRCrew.Desktop.Controls.AppMessageBox.Show(Application.Current.MainWindow, text, Loc.T("Aiutaci a migliorare l'identificazione", "Help us improve identification"),
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try
            {
                var path = System.IO.Path.Combine(SDRCrew.Web.Services.PlatformPaths.Desktop, $"SDRCrew-contributo-{DateTime.Now:yyyyMMdd}.zip");
                var packed = await Task.Run(() => SigIdPrefs.ExportContribution(path, AppInfo.Version));
                Status = Loc.T($"File pronto con {packed} esempi: trascinalo nella pagina che si è aperta. Grazie!", $"File ready with {packed} examples: drag it onto the page that just opened. Thank you!");
                OpenShell(SigIdPrefs.ContributeUrl);
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); } catch { }
            }
            catch (Exception ex) { Status = ex.Message; }
        }

        private static void OpenShell(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
        }
    }
}
