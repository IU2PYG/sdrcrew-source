using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.HiFi
{
    // One row of the recordings list: just enough to show and act on a file already on disk - the recorder
    // itself (AudioRecorder) only ever deals with the file it is currently writing.
    public sealed class RecordingRow
    {
        public RecordingRow(string path)
        {
            Path = path;
            Name = System.IO.Path.GetFileName(path);
            var fi = new FileInfo(path);
            DateText = fi.LastWriteTime.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
            SizeText = fi.Length >= 1_048_576 ? $"{fi.Length / 1_048_576.0:0.0} MB" : $"{fi.Length / 1024.0:0} KB";
        }
        public string Path { get; }
        public string Name { get; }
        public string DateText { get; }
        public string SizeText { get; }
    }

    // The Hi-Fi tab has no engine of its own: it mirrors whichever module (DAB station, radio, digital voice)
    // was started most recently among those currently playing.
    public class HiFiViewModel : ObservableObject
    {
        private readonly DispatcherTimer _timer;
        private INowPlayingSource? _source;
        private PcmAudioPlayer? _player;
        private string _title = Res.Strings.Hifi_WaitingForTune;
        private string _ticker = Res.Strings.Hifi_TickerHint;
        private string _meta1 = string.Format(System.Globalization.CultureInfo.InvariantCulture, Res.Strings.Dab_EnsembleLabel, "–"), _meta2 = "–", _meta3 = "Block –";
        private string? _badge;
        private int? _signalBars;
        private bool _locked;
        private ImageSource? _art;
        private bool _muted;
        private readonly AudioRecorder _recorder = new();
        private readonly HiFiSettingsStore _settingsStore = new();
        private RecordingFormat _recordingFormat = RecordingFormat.Wav;
        private int _tick;
        // "REC" pressed: the deck is armed and records into a single file - squelch closing does not split it into several
        // files, it just means the file has a quiet stretch (the demodulator itself gates the audio to silence, it never stops
        // the stream) - only STOP (disarming) closes the file; the next START opens a new one.
        private bool _armed;
        private TimeSpan _closedFilesTotal;
        private string _recordHint = "";
        private DateTime _hintUntil;

        public HiFiViewModel(Dispatcher dispatcher)
        {
            var settings = _settingsStore.Load();
            AudioRecorder.SetRecordingsFolder(settings.RecordingsFolder);

            PlayCommand = new RelayCommand(() => SetMuted(false), () => _source != null);
            PauseCommand = new RelayCommand(() => SetMuted(true), () => _source != null);
            StopCommand = new RelayCommand(() => _source?.StopPlayback(), () => _source != null);
            RecordCommand = new RelayCommand(ToggleRecording);
            OpenRecordingsFolderCommand = new RelayCommand(OpenRecordingsFolder);
            ChangeRecordingsFolderCommand = new RelayCommand(ChangeRecordingsFolder);
            PlayRecordingCommand = new RelayCommand(p => { if (p is RecordingRow r) OpenLink(r.Path); });
            DeleteRecordingCommand = new RelayCommand(p => { if (p is RecordingRow r) DeleteRecording(r); });
            DeleteAllRecordingsCommand = new RelayCommand(DeleteAllRecordings, () => Recordings.Count > 0);

            RefreshRecordings();
            Refresh();
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, __) => Refresh(), dispatcher);
            _timer.Start();
        }

        public ICommand PlayCommand { get; }
        public ICommand PauseCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand RecordCommand { get; }
        public ICommand OpenRecordingsFolderCommand { get; }
        public ICommand ChangeRecordingsFolderCommand { get; }
        public ICommand PlayRecordingCommand { get; }
        public ICommand DeleteRecordingCommand { get; }
        public ICommand DeleteAllRecordingsCommand { get; }

        // ----- recordings list (right-hand column) -----
        public ObservableCollection<RecordingRow> Recordings { get; } = new();
        public string RecordingsFolderPath => AudioRecorder.RecordingsFolder;
        public bool HasRecordings => Recordings.Count > 0;

        private static readonly string[] RecordingExtensions = { ".wav", ".mp3", ".flac" };

        private void RefreshRecordings()
        {
            try
            {
                Directory.CreateDirectory(AudioRecorder.RecordingsFolder);
                var files = Directory.EnumerateFiles(AudioRecorder.RecordingsFolder)
                    .Where(f => RecordingExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    .Select(f => new FileInfo(f))
                    .OrderByDescending(f => f.LastWriteTime)
                    .Select(f => new RecordingRow(f.FullName))
                    .ToList();
                Recordings.Clear();
                foreach (var row in files) Recordings.Add(row);
            }
            catch { /* folder briefly unavailable (e.g. just changed) - next tick retries */ }
            OnPropertyChanged(nameof(HasRecordings));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }

        private static void OpenLink(string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch { /* best effort - e.g. no app associated with the extension */ }
        }

        private void OpenRecordingsFolder()
        {
            Directory.CreateDirectory(AudioRecorder.RecordingsFolder);
            OpenLink(AudioRecorder.RecordingsFolder);
        }

        private void ChangeRecordingsFolder()
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = AudioRecorder.RecordingsFolder };
            if (dlg.ShowDialog(Application.Current?.MainWindow) != true) return;
            AudioRecorder.SetRecordingsFolder(dlg.FolderName);
            _settingsStore.Save(new HiFiSettings { RecordingsFolder = dlg.FolderName });
            OnPropertyChanged(nameof(RecordingsFolderPath));
            RefreshRecordings();
        }

        private void DeleteRecording(RecordingRow row)
        {
            var text = string.Format(CultureInfo.InvariantCulture, Res.Strings.Hifi_DeleteConfirmText, row.Name);
            if (AppMessageBox.Show(Application.Current?.MainWindow, text, Res.Strings.Hifi_DeleteConfirmTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { File.Delete(row.Path); } catch { }
            RefreshRecordings();
        }

        private void DeleteAllRecordings()
        {
            var text = string.Format(CultureInfo.InvariantCulture, Res.Strings.Hifi_DeleteAllConfirmText, Recordings.Count);
            if (AppMessageBox.Show(Application.Current?.MainWindow, text, Res.Strings.Hifi_DeleteAllConfirmTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            foreach (var row in Recordings.ToList()) { try { File.Delete(row.Path); } catch { } }
            RefreshRecordings();
        }

        // ----- cassette decks -----
        // lamp: armed; reels: audio is being written
        public static RecordingFormat[] RecordingFormats { get; } = { RecordingFormat.Wav, RecordingFormat.Mp3, RecordingFormat.Flac };
        // Locked while a file is open: MP3/FLAC vs WAV can't be switched mid-recording (Follow() only
        // tolerates a player change, not an output-format change), and REC starts the file right away.
        public RecordingFormat RecordingFormat
        {
            get => _recordingFormat;
            set { if (!_recorder.IsRecording) Set(ref _recordingFormat, value); }
        }
        public bool IsRecording => _armed;
        public bool RecordFlowing => _recorder.Flowing;
        public TimeSpan RecordElapsed => _closedFilesTotal + (_recorder.IsRecording ? _recorder.Elapsed : TimeSpan.Zero);
        public string RecordTitle => _recorder.IsRecording ? System.IO.Path.GetFileNameWithoutExtension(_recorder.FilePath) ?? ""
            : _armed ? Res.Strings.Hifi_RecordTitleWaiting : Res.Strings.Hifi_RecordTitleEmpty;
        public string RecordSubtitle => DateTime.UtcNow < _hintUntil ? _recordHint
            : _armed ? Res.Strings.Hifi_RecordSubtitleArmed : Res.Strings.Hifi_RecordSubtitleIdle;
        public string PlaySubtitle => _source == null ? Res.Strings.Hifi_PlaySubtitleNoReception : (Ticker.Length > 0 ? Ticker : Meta1);

        private void ToggleRecording()
        {
            if (_armed)
            {
                _armed = false;
                StopFile();
                RaiseRecordState();
                return;
            }
            if (Player == null)
            {
                _recordHint = Res.Strings.Hifi_NoAudioToRecord;
                _hintUntil = DateTime.UtcNow.AddSeconds(3);
                RaiseRecordState();
                return;
            }
            _armed = true;
            _closedFilesTotal = TimeSpan.Zero;
            FollowRecording(); // starts the file at once, or waits for a player to appear
        }

        private void StartFile()
        {
            if (Player == null) return;
            try { _recorder.Start(Player, Title, _recordingFormat); }
            catch (Exception ex)
            {
                _armed = false;
                _recordHint = string.Format(System.Globalization.CultureInfo.InvariantCulture, Res.Strings.Hifi_RecordErrorPrefix, ex.Message);
                _hintUntil = DateTime.UtcNow.AddSeconds(5);
            }
        }

        private void StopFile()
        {
            if (!_recorder.IsRecording) return;
            _closedFilesTotal += _recorder.Elapsed;
            _recorder.Stop();
            RefreshRecordings();
        }

        private void RaiseRecordState()
        {
            OnPropertyChanged(nameof(IsRecording)); OnPropertyChanged(nameof(RecordFlowing)); OnPropertyChanged(nameof(RecordElapsed));
            OnPropertyChanged(nameof(RecordTitle)); OnPropertyChanged(nameof(RecordSubtitle)); OnPropertyChanged(nameof(PlaySubtitle));
        }

        public PcmAudioPlayer? Player { get => _player; private set { if (Set(ref _player, value)) OnPropertyChanged(nameof(Stereo)); } }
        public bool HasSource => _source != null;
        public string Title { get => _title; private set => Set(ref _title, value); }
        public string Ticker { get => _ticker; private set => Set(ref _ticker, value); }
        public string Meta1 { get => _meta1; private set => Set(ref _meta1, value); }
        public string Meta2 { get => _meta2; private set => Set(ref _meta2, value); }
        public string Meta3 { get => _meta3; private set => Set(ref _meta3, value); }
        public string? Badge { get => _badge; private set { if (Set(ref _badge, value)) OnPropertyChanged(nameof(HasBadge)); } }
        public bool HasBadge => !string.IsNullOrEmpty(_badge);
        public int? SignalBars { get => _signalBars; private set { if (Set(ref _signalBars, value)) OnPropertyChanged(nameof(ShowSignal)); } }
        public bool ShowSignal => _signalBars != null;
        public bool Locked { get => _locked; private set => Set(ref _locked, value); }
        public ImageSource? Art { get => _art; private set { if (Set(ref _art, value)) OnPropertyChanged(nameof(HasArt)); } }
        public bool HasArt => _art != null;
        public bool Muted { get => _muted; private set => Set(ref _muted, value); }
        public bool Stereo => _player is { Channels: >= 2 } && _source is not null;

        // While armed: open the file the first time a player is available, and from then on just follow it - squelch is
        // ignored on purpose, so the recording stays one file (with quiet stretches, not gaps) until STOP disarms the deck.
        // AudioRecorder.Follow() already tolerates the player briefly going away (e.g. between two sources) without closing
        // the file; only an incompatible audio format (rate/channels changed) forces a new file, since a WAV can't hold two.
        private void FollowRecording()
        {
            if (_armed)
            {
                if (Player != null && !_recorder.IsRecording) StartFile();
                else if (_recorder.IsRecording && !_recorder.Follow(Player) && Player != null)
                {
                    StopFile();
                    StartFile();
                }
            }
            RaiseRecordState();
        }

        private void SetMuted(bool muted)
        {
            if (_source == null) return;
            _source.Muted = muted;
            Muted = muted;
        }

        private void Refresh()
        {
            if (++_tick % 10 == 0) RefreshRecordings(); // every ~2s - cheap, and catches the in-progress file's size growing

            var source = NowPlaying.Current;
            if (!ReferenceEquals(source, _source))
            {
                _source = source;
                OnPropertyChanged(nameof(HasSource));
                CommandManager.InvalidateRequerySuggested();
            }

            if (source == null)
            {
                Player = null;
                Title = Res.Strings.Hifi_WaitingForTune;
                Ticker = Res.Strings.Hifi_TickerHint;
                Meta1 = string.Format(System.Globalization.CultureInfo.InvariantCulture, Res.Strings.Dab_EnsembleLabel, "–"); Meta2 = "–"; Meta3 = "Block –";
                Badge = null; SignalBars = null; Locked = false; Art = null; Muted = false;
                FollowRecording();
                return;
            }

            var info = source.Describe();
            Player = source.Player;
            Title = info.Title;
            Ticker = info.Ticker;
            Meta1 = info.Meta1; Meta2 = info.Meta2; Meta3 = info.Meta3;
            Badge = info.Badge;
            SignalBars = info.SignalBars;
            Locked = info.Locked;
            Art = info.Art;
            Muted = source.Muted;
            FollowRecording();
        }
    }
}
