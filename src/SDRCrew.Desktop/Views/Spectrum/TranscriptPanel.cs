using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Whisper;

namespace SDRCrew.Desktop.Views.Spectrum
{
    public sealed record TranscriptRow(string Time, string Frequency, string Text, string Confidence, bool Weak);

    /// <summary>The "Trascrizione" box of the SDR tab: Whisper subtitles of what the receiver is playing.</summary>
    public sealed class TranscriptPanel : ObservableObject
    {
        private readonly Func<SpeechTranscriber> _make;
        private readonly Dispatcher _d;
        private SpeechTranscriber? _tr;
        private bool _enabled, _running, _downloading;
        private string _status = "", _filter = "", _language = WhisperEngine.Language;
        private double _progress;

        public ObservableCollection<TranscriptRow> Rows { get; } = new();
        public ICollectionView View { get; }
        public string[] Languages { get; } = { "it", "en", "fr", "de", "es", "pt", "auto" };
        public WhisperEngine.Model[] Models => WhisperEngine.Models;
        public WhisperEngine.Model Model
        {
            get => WhisperEngine.Current;
            set
            {
                if (value == null || value == WhisperEngine.Current) return;
                WhisperEngine.Current = value;
                OnPropertyChanged(); OnPropertyChanged(nameof(NeedsModel)); OnPropertyChanged(nameof(CanTranscribe)); OnPropertyChanged(nameof(DownloadText));
                if (!WhisperEngine.ModelAvailable && _tr != null) { _tr.Stop(); _tr.Dispose(); _tr = null; }
                Apply();
            }
        }
        public string ModelText => Loc.T("Modello", "Model");
        public ICommand DownloadCommand { get; }
        public ICommand CopyCommand { get; }
        public ICommand SaveCommand { get; }
        public ICommand ClearCommand { get; }

        public TranscriptPanel(Func<SpeechTranscriber> make, Dispatcher d)
        {
            _make = make; _d = d;
            View = CollectionViewSource.GetDefaultView(Rows);
            View.Filter = o => _filter.Length == 0 || (o is TranscriptRow r && r.Text.Contains(_filter, StringComparison.OrdinalIgnoreCase));
            DownloadCommand = new RelayCommand(async () => await DownloadAsync(), () => !_downloading);
            CopyCommand = new RelayCommand(() => { try { Clipboard.SetText(AllText()); } catch { } });
            SaveCommand = new RelayCommand(Save);
            ClearCommand = new RelayCommand(() => Rows.Clear());
            Status = Idle();
        }

        public string Title => Loc.T("TRASCRIZIONE (AI)", "TRANSCRIPTION (AI)");
        public string Hint => Loc.T("Whisper, in locale: scrive la voce che ascolti dopo che la trasmissione è finita. Può sbagliare o inventare parole sui segnali deboli: guarda la percentuale.",
                                    "Whisper, running locally: writes down the voice you are listening to once the transmission ends. It can get words wrong or make them up on weak signals: watch the percentage.");
        public string EnableText => Loc.T("Trascrivi la voce", "Transcribe speech");
        public string LanguageText => Loc.T("Lingua", "Language");
        public string FilterText => Loc.T("Cerca nel testo", "Search the text");
        public string DownloadText => Loc.T($"Scarica il modello ({WhisperEngine.Current.Size / 1048576} MB)", $"Download the model ({WhisperEngine.Current.Size / 1048576} MB)");
        public string CopyText => Loc.T("Copia", "Copy");
        public string SaveText => Loc.T("Salva…", "Save…");
        public string ClearText => Loc.T("Svuota", "Clear");
        public bool EngineAvailable => WhisperEngine.EngineAvailable;
        public bool ShowSettings => WhisperEngine.EngineAvailable;
        public bool NeedsModel => WhisperEngine.EngineAvailable && !WhisperEngine.ModelAvailable;
        public bool CanTranscribe => WhisperEngine.Ready;
        public bool Downloading { get => _downloading; private set { Set(ref _downloading, value); OnPropertyChanged(nameof(NotDownloading)); } }
        public bool NotDownloading => !_downloading;
        public double Progress { get => _progress; private set => Set(ref _progress, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }

        public bool Enabled
        {
            get => _enabled;
            set { if (Set(ref _enabled, value)) Apply(); }
        }

        public string Language
        {
            get => _language;
            set { if (value != null && Set(ref _language, value)) { WhisperEngine.Language = value; if (_tr != null) _tr.Language = value; } }
        }

        private bool _translate;
        public bool Translate
        {
            get => _translate;
            set { if (Set(ref _translate, value) && _tr != null) _tr.Translate = value; }
        }
        public string Keywords { get => WhisperEngine.Keywords; set { WhisperEngine.Keywords = value; OnPropertyChanged(); } }
        public string KeywordsText => Loc.T("Parole d'allarme (separate da virgola)", "Alert words (comma separated)");
        public string TranslateText => Loc.T("Traduci in inglese", "Translate to English");

        public string Filter
        {
            get => _filter;
            set { if (Set(ref _filter, value)) View.Refresh(); }
        }

        /// <summary>The receiver started or stopped: attach to / detach from its audio.</summary>
        public void ReceiverStateChanged(bool running)
        {
            _running = running;
            Apply();
        }

        private string Idle() => !WhisperEngine.EngineAvailable ? Loc.T("Motore Whisper non incluso in questa installazione.", "The Whisper engine is not part of this installation.")
            : !WhisperEngine.ModelAvailable ? Loc.T("Serve il modello linguistico (si scarica una volta sola).", "The language model is needed (downloaded once).")
            : Loc.T("Pronto.", "Ready.");

        private void Apply()
        {
            try
            {
                if (_enabled && _running && WhisperEngine.Ready)
                {
                    if (_tr == null)
                    {
                        _tr = _make(); _tr.Language = _language; _tr.Translate = _translate;
                        _tr.Line += l => _d.BeginInvoke(() => AddLine(l));
                        _tr.Error += m => _d.BeginInvoke(() => Status = Loc.T("Errore: ", "Error: ") + m);
                    }
                    if (!_tr.Running) { _tr.Start(); Status = Loc.T("In ascolto: le righe compaiono a fine trasmissione.", "Listening: lines appear when a transmission ends."); }
                }
                else
                {
                    if (_tr != null) { _tr.Stop(); _tr.Dispose(); _tr = null; }
                    Status = _enabled && !_running ? Loc.T("Avvia il ricevitore per trascrivere.", "Start the receiver to transcribe.") : Idle();
                }
            }
            catch (Exception ex) { Status = Loc.T("Errore: ", "Error: ") + ex.Message; }
        }

        private void AddLine(TranscriptLine l)
        {
            var pct = (int)Math.Round(l.Confidence * 100);
            SDRCrew.Web.Services.Diary.Diary.Add(SDRCrew.Web.Services.Diary.DiaryKind.Voice, l.Text, pct + "%", l.FrequencyHz);
            if (WhisperEngine.FindKeyword(l.Text) is { } kw)
            {
                var mhz = (l.FrequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);
                var title = Loc.T($"Parola d'allarme «{kw}» su {mhz} MHz", $"Alert word \"{kw}\" on {mhz} MHz");
                SDRCrew.Web.Services.Events.EventHub.Publish("voice/keyword", title, l.Text);
                Infrastructure.ToastNotifier.Show(title, l.Text);
            }
            Rows.Add(new TranscriptRow(l.UtcTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "Z",
                (l.FrequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture) + " MHz", l.Text, pct + "%", l.Confidence < 0.5));
            while (Rows.Count > 500) Rows.RemoveAt(0);
        }

        private async System.Threading.Tasks.Task DownloadAsync()
        {
            Downloading = true; Progress = 0; Status = Loc.T("Scarico il modello…", "Downloading the model…");
            try
            {
                await WhisperEngine.DownloadModelAsync(new Progress<double>(p => Progress = p * 100));
                Status = Loc.T("Modello pronto.", "Model ready.");
                OnPropertyChanged(nameof(NeedsModel)); OnPropertyChanged(nameof(CanTranscribe));
            }
            catch (Exception ex) { Status = Loc.T("Scaricamento non riuscito: ", "Download failed: ") + ex.Message; }
            finally { Downloading = false; }
        }

        private string AllText() => string.Join(Environment.NewLine, Rows.Select(r => $"{r.Time}  {r.Frequency}  [{r.Confidence}]  {r.Text}"));

        private void Save()
        {
            var dlg = new SaveFileDialog { Filter = "Text|*.txt", FileName = "trascrizione-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + ".txt" };
            if (dlg.ShowDialog() == true) File.WriteAllText(dlg.FileName, AllText(), new UTF8Encoding(true));
        }
    }
}
