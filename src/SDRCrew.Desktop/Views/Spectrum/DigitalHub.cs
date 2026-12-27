using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Modes;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Spectrum
{
    // What the right-hand side of the tab currently shows: the panadapter, the FT8/FT4/FT2
    // decode table, the SSTV image gallery, or the Digitale stats summary. The first three share the
    // same running dongle/engine; Statistiche is a passive view over DigitalStatsStore's persisted
    // tallies and doesn't need anything running.
    public enum SdrDisplayMode { Spettro, Digitale, Sstv, Modi, Statistiche, Mappa }

    /// <summary>
    /// A receiver whose audio the digital-modes window can decode: the SDR tab and the KiwiSDR tab implement it. The hub asks it to switch to
    /// USB (or FM for VHF SSTV) while decoding and to put things back, to tune to a suggested frequency, and reads its frequency for the log.
    /// </summary>
    public interface IDecodeSource : INotifyPropertyChanged
    {
        string SourceName { get; }
        bool IsSdr { get; }
        long DecodeFrequencyHz { get; }
        long MaxFrequencyHz { get; }          // the highest frequency the receiver can tune (a KiwiSDR stops at 30 MHz)
        string FrequencyLabel { get; }
        ICommand StartCommand { get; }
        ICommand StopCommand { get; }
        void BeginDecode(bool sstv);          // switch the demodulator to what the decoders need, remembering what it was
        void EndDecode();                     // ... and put it back
        void TuneTo(long hz, bool sstv);
    }

    /// <summary>
    /// The decoders of the digital modes (FT8/FT4/FT2/WSPR/..., SSTV, RTTY/fax/...), the log, the statistics and the map of who was heard,
    /// shared by the SDR tab and the KiwiSDR tab: one window (DigitalWindow) is bound to this and listens to whichever receiver opened it.
    /// </summary>
    public class DigitalHub : ObservableObject
    {
        public static DigitalHub Shared { get; } = new();

        private readonly Dispatcher _dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        private readonly SpectrumSettingsStore _settingsStore = new();
        private IDecodeSource? _source;
        private int _feedRate = 8000;
        private double _resPhase;
        private short _resLast;
        private readonly List<short> _resBuf = new();
        private SDRCrew.Web.Services.Dsp.AntiAliasFilter? _resAa;

        private readonly DigitalModeEngine _digitalEngine = new();
        private readonly SstvEngine _sstvEngine = new();
        private readonly StreamDecoderEngine _modeEngine = new();
        private readonly System.Text.StringBuilder _modeText = new();
        private readonly System.Text.StringBuilder _modeText2 = new();
        private ModeInfo _selectedModeInfo = ModeCatalog.All[0];
        private string _modeInfoText = "";
        private readonly DigitalStatsStore _digitalStats = new();
        private SdrDisplayMode _displayMode = SdrDisplayMode.Spettro;
        private DigitalMode _selectedDigitalMode = DigitalMode.Ft8;
        private string _digitalStatusText = "";
        private WriteableBitmap? _sstvLiveBitmap;
        private string _sstvStatusText = "";
        private SstvGalleryItem? _selectedSstvImage;

        private static readonly string LocatorFile = System.IO.Path.Combine(SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir, "digital_locator.txt");
        private string _myLocator = "";
        private static readonly string EnhanceFile = System.IO.Path.Combine(SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir, "sstv_enhance.txt");

        /// <summary>Clean up each received SSTV picture automatically (the original is kept in Originali).</summary>
        public bool SstvEnhance
        {
            get => SstvEngine.EnhanceImages;
            set
            {
                if (SstvEngine.EnhanceImages == value) return;
                SstvEngine.EnhanceImages = value;
                try { File.WriteAllText(EnhanceFile, value ? "1" : "0"); } catch { }
                OnPropertyChanged();
            }
        }

        public DigitalHub()
        {
            // the locator used to live in the SDR tab's settings: take it from there the first time
            _myLocator = SDRCrew.Web.Services.StationLocator.Value;
            SDRCrew.Web.Services.StationLocator.Changed += v => _dispatcher.BeginInvoke(() => { if (_myLocator != v) { _myLocator = v; OnPropertyChanged(nameof(MyLocator)); } });
            try { if (File.Exists(EnhanceFile)) SstvEngine.EnhanceImages = File.ReadAllText(EnhanceFile).Trim() != "0"; } catch { }
            _digitalEngine.Decoded += OnDigitalDecoded;
            _digitalEngine.StatusChanged += OnDigitalStatus;
            _modeEngine.Text += OnModeText;
            _modeEngine.SecondText += OnModeText2;
            _modeEngine.ImageStarted += w => _dispatcher.BeginInvoke(() => StartFaxImage(w));
            _modeEngine.LineDecoded += l => _dispatcher.BeginInvoke(() => AddFaxLine(l));
            _modeEngine.ImageEnded += () => _dispatcher.BeginInvoke(SaveFaxImage);
            _modeEngine.Info += i => _dispatcher.BeginInvoke(() => ModeInfoText = i);
            ModeList = new System.Windows.Data.ListCollectionView(ModeCatalog.All.ToList());
            ModeList.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(ModeInfo.Group)));
            _sstvEngine.ImageStarted += OnSstvImageStarted;
            _sstvEngine.LineDecoded += OnSstvLineDecoded;
            _sstvEngine.ImageSaved += OnSstvImageSaved;
            _sstvEngine.StatusChanged += OnSstvStatus;
            LoadSstvGallery();
            LoadRecentStations();
            // dev aid: SDRCREW_FAKE_DECODE=1 injects three FT8 decodes after 8 s (checks the log file, the map and the statistics without a signal)
            if (Environment.GetEnvironmentVariable("SDRCREW_FAKE_DECODE") == "1")
            {
                var fake = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(8) };
                fake.Tick += (_, __) =>
                {
                    fake.Stop();
                    _fakeHz = 14_074_000;
                    var t = DateTime.UtcNow;
                    OnDigitalDecoded(new DigitalDecode(t, DigitalMode.Ft8, -12, 0.3, 1500, "CQ DX I2ABC JN45", "Italy", "JN45"));
                    OnDigitalDecoded(new DigitalDecode(t, DigitalMode.Ft8, -17, 0.1, 1800, "CQ K1ABC FN42", "USA", "FN42"));
                    OnDigitalDecoded(new DigitalDecode(t, DigitalMode.Ft8, -5, 0.2, 900, "JA1AA IW2XYZ -10", "Japan", null));
                };
                fake.Start();
            }

            ShowSpectrumCommand = new RelayCommand(() => DisplayMode = SdrDisplayMode.Spettro);
            ShowDigitalCommand = new RelayCommand(() => DisplayMode = SdrDisplayMode.Digitale);
            ShowSstvCommand = new RelayCommand(() => DisplayMode = SdrDisplayMode.Sstv);
            ShowModiCommand = new RelayCommand(() => DisplayMode = SdrDisplayMode.Modi);
            ClearModeTextCommand = new RelayCommand(() =>
            {
                lock (_modeText) _modeText.Clear();
                lock (_modeText2) _modeText2.Clear();
                if (IsModeDsc) DscHub.Shared?.Clear();
                OnPropertyChanged(nameof(ModeText)); OnPropertyChanged(nameof(ModeText2));
            });
            OpenDecodedFolderCommand = new RelayCommand(() =>
            {
                try { Directory.CreateDirectory(SDRCrew.Web.Services.Modes.DecodedTextLog.Folder); Process.Start(new ProcessStartInfo(SDRCrew.Web.Services.Modes.DecodedTextLog.Folder) { UseShellExecute = true }); }
                catch { /* best effort */ }
            });
            DeleteDecodedCommand = new RelayCommand(() =>
            {
                var ask = SDRCrew.Desktop.Controls.AppMessageBox.Show(Application.Current?.MainWindow,
                    SDRCrew.Web.Loc.T("Cancello tutti i testi salvati automaticamente dai decodificatori?", "Delete all the texts the decoders saved automatically?"),
                    SDRCrew.Web.Loc.T("Salvataggi automatici", "Automatic saves"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (ask != MessageBoxResult.Yes) return;
                var n = SDRCrew.Web.Services.Modes.DecodedTextLog.DeleteAll();
                OnModeText((char)10 + string.Format(SDRCrew.Web.Loc.T("[{0} file di salvataggio cancellati]", "[{0} saved files deleted]"), n) + (char)10);
            });
            ShowStatisticheCommand = new RelayCommand(() => DisplayMode = SdrDisplayMode.Statistiche);
            ShowMappaCommand = new RelayCommand(() => DisplayMode = SdrDisplayMode.Mappa);
            OpenDigitalLogCommand = new RelayCommand(() =>
            {
                try { Directory.CreateDirectory(DigitalLog.Folder); Process.Start(new ProcessStartInfo(DigitalLog.Folder) { UseShellExecute = true }); }
                catch { /* best effort */ }
            });
            ClearDigitalStatsCommand = new RelayCommand(() => { _digitalStats.Clear(); RefreshDigitalStats(); });
            OpenSstvFolderCommand = new RelayCommand(() =>
            {
                try
                {
                    Directory.CreateDirectory(SstvEngine.GalleryFolder);
                    Process.Start(new ProcessStartInfo(SstvEngine.GalleryFolder) { UseShellExecute = true });
                }
                catch { /* best effort */ }
            });
            ShowSstvLiveCommand = new RelayCommand(() => SelectedSstvImage = null);
            SelectSstvImageCommand = new RelayCommand(p => SelectedSstvImage = p as SstvGalleryItem);
            TuneToFrequencyCommand = new RelayCommand(p => TuneToPreset(Convert.ToInt64(p)));
            AutoCenterCommand = new RelayCommand(() => _ = AutoCenterAsync());
        }

        // ----- automatic centring: bring the signal to the audio frequency the decoder expects by retuning the receiver -----
        public ICommand AutoCenterCommand { get; }
        private readonly List<short> _centerBuf = new(); private int _centerNeed; private double _centerPhase; private bool _centering;

        /// <summary>The audio frequency (Hz, USB) at which each continuous-mode decoder wants its signal.</summary>
        private static double NominalAudioHz(string modeId) => modeId.StartsWith("stanag", StringComparison.OrdinalIgnoreCase) || modeId.StartsWith("mil", StringComparison.OrdinalIgnoreCase) ? 1800 : 1500;

        private void CaptureForCenter(ReadOnlySpan<byte> pcm, int rateHz)
        {
            var step = rateHz / 8000.0; var n = pcm.Length / 2;
            lock (_centerBuf)
            {
                for (var i = 0; i < n; i++)
                {
                    _centerPhase -= 1;
                    if (_centerPhase > 0) continue;
                    _centerPhase += step; if (_centerNeed <= 0) break;
                    _centerBuf.Add((short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8))); _centerNeed--;
                }
            }
        }

        private async Task AutoCenterAsync()
        {
            if (_centering || _source == null) return;
            _centering = true;
            void Say(string it, string en) => OnModeText((char)10 + "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + SDRCrew.Web.Loc.T(it, en) + (char)10);
            try
            {
                var id = _selectedModeInfo.Id; var nominal = NominalAudioHz(id); var dial = FrequencyHz;
                double? found = null; string how = "";
                // STANAG 4285 measures its own carrier once locked: far better than the spectrum of a signal that fills the whole passband
                if (id.StartsWith("stanag", StringComparison.OrdinalIgnoreCase)
                    && System.Text.RegularExpressions.Regex.Match(ModeInfoText ?? "", @"([-+]?\d+[.,]\d)\s*Hz") is { Success: true } m
                    && double.TryParse(m.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var carrierOffset))
                { found = nominal + carrierOffset; how = SDRCrew.Web.Loc.T("portante misurata dal decodificatore", "carrier measured by the decoder"); }
                else
                {
                    Say("Centratura: ascolto 6 secondi di audio...", "Centring: listening to 6 seconds of audio...");
                    lock (_centerBuf) { _centerBuf.Clear(); _centerNeed = 8000 * 6; _centerPhase = 0; }
                    for (var i = 0; i < 100; i++) { await Task.Delay(150); lock (_centerBuf) if (_centerNeed <= 0) break; }
                    short[] audio; lock (_centerBuf) { audio = _centerBuf.ToArray(); _centerNeed = 0; }
                    var r = await Task.Run(() => SDRCrew.Web.Services.Modes.SignalCenter.Find(audio));
                    if (r == null) { Say("Centratura: nessun segnale distinto nella banda audio (serve un segnale stretto, almeno 8 dB sopra il rumore).", "Centring: no distinct signal in the audio band (a narrow signal at least 8 dB above the noise is needed)."); return; }
                    found = r.CenterHz; how = string.Format(System.Globalization.CultureInfo.InvariantCulture, SDRCrew.Web.Loc.T("segnale a {0:0} Hz, largo {1:0} Hz, {2:0} dB sopra il rumore", "signal at {0:0} Hz, {1:0} Hz wide, {2:0} dB above the noise"), r.CenterHz, r.BandwidthHz, r.ExcessDb);
                }
                var delta = found.Value - nominal;
                if (Math.Abs(delta) < 8) { Say($"Centratura: gia' centrato ({how}).", $"Centring: already centred ({how})."); return; }
                if (Math.Abs(delta) > 2500) { Say("Centratura: spostamento troppo grande, non lo applico.", "Centring: the shift is too large, not applied."); return; }
                var newHz = dial + (long)Math.Round(delta);
                _source.TuneTo(newHz, false);
                Say(string.Format(System.Globalization.CultureInfo.InvariantCulture, "Centratura: {0}; sintonia spostata di {1:+0;-0} Hz a {2:0.000} kHz.", how, delta, newHz / 1000.0),
                    string.Format(System.Globalization.CultureInfo.InvariantCulture, "Centring: {0}; tuning moved by {1:+0;-0} Hz to {2:0.000} kHz.", how, delta, newHz / 1000.0));
            }
            catch (Exception ex) { Say("Centratura fallita: " + ex.Message, "Centring failed: " + ex.Message); }
            finally { lock (_centerBuf) _centerNeed = 0; _centering = false; }
        }

        private long _fakeHz;
        private long FrequencyHz => _source?.DecodeFrequencyHz is > 0 and var hz ? hz : _fakeHz;

        // ----- the receiver being listened to -----
        public IDecodeSource? Source => _source;
        public string SourceName => _source?.SourceName ?? "";
        public bool SourceIsSdr => _source?.IsSdr ?? false;
        public string FrequencyLabel => _source?.FrequencyLabel ?? "";
        public ICommand? StartCommand => _source?.StartCommand;
        public ICommand? StopCommand => _source?.StopCommand;

        /// <summary>The window was opened from <paramref name="source"/> (or it is now the receiver to listen to).</summary>
        public void SetSource(IDecodeSource source)
        {
            if (ReferenceEquals(_source, source)) return;
            var decoding = _displayMode != SdrDisplayMode.Spettro && _displayMode != SdrDisplayMode.Statistiche;
            if (_source != null)
            {
                _source.PropertyChanged -= OnSourceChanged;
                if (decoding) _source.EndDecode();
            }
            _source = source;
            source.PropertyChanged += OnSourceChanged;
            if (decoding) source.BeginDecode(_displayMode == SdrDisplayMode.Sstv);
            OnPropertyChanged(nameof(Source)); OnPropertyChanged(nameof(SourceName)); OnPropertyChanged(nameof(SourceIsSdr));
            OnPropertyChanged(nameof(FrequencyLabel)); OnPropertyChanged(nameof(StartCommand)); OnPropertyChanged(nameof(StopCommand));
            OnPropertyChanged(nameof(AvailableDigitalModes));
            if (!AvailableDigitalModes.Contains(_selectedDigitalMode)) SelectedDigitalMode = DigitalMode.Ft8;
            OnPropertyChanged(nameof(SuggestedDigitalFrequencies)); OnPropertyChanged(nameof(SuggestedSstvFrequencies)); OnPropertyChanged(nameof(MyLocator));
        }

        private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is "FrequencyLabel" or "FrequencyHz" or null)
            {
                OnPropertyChanged(nameof(FrequencyLabel));
                MarkActive(_digitalPresets); MarkActive(_sstvPresets);
            }
        }

        /// <summary>The receiver stopped: the decoders stop with it (the window stays open).</summary>
        public void SourceStopped(IDecodeSource source)
        {
            if (!ReferenceEquals(source, _source)) return;
            _digitalEngine.Stop(); _sstvEngine.Stop(); _modeEngine.Stop();
            _stoppedWithReceiver = true;
        }

        private bool _stoppedWithReceiver;

        private async void StartDigital()
        {
            _digitalEngine.Start(_selectedDigitalMode);
            await ClockSync.RefreshAsync();
            var off = ClockSync.Offset.TotalSeconds;
            if (off != 0)
                DigitalStatusText = SDRCrew.Web.Loc.T($"Orologio del PC sbagliato di {-off:+0.0;-0.0} s: la decodifica lo compensa. Conviene sincronizzarlo.",
                    $"PC clock wrong by {-off:+0.0;-0.0} s: decoding makes up for it. Better synchronise it.");
        }

        /// <summary>The receiver is running again: restart the decoder that was on when it stopped, or it would stay deaf while looking active.</summary>
        public void SourceStarted(IDecodeSource source)
        {
            if (!ReferenceEquals(source, _source) || !_stoppedWithReceiver) return;
            _stoppedWithReceiver = false;
            if (_displayMode is SdrDisplayMode.Digitale or SdrDisplayMode.Mappa) StartDigital();
            else if (_displayMode == SdrDisplayMode.Sstv) _sstvEngine.Start();
            else if (_displayMode == SdrDisplayMode.Modi) _modeEngine.Start(_selectedModeInfo.Id);
        }

        /// <summary>The window closed: decoders off, the receiver's mode and bandwidth back as they were.</summary>
        public void WindowClosed() => DisplayMode = SdrDisplayMode.Spettro;

        /// <summary>Audio from a receiver (16-bit mono PCM at <paramref name="rateHz"/>): decoded only if that receiver is the one being listened to.</summary>
        public void Feed(IDecodeSource from, ReadOnlySpan<byte> pcm, int rateHz)
        {
            if (!ReferenceEquals(from, _source)) return;
            if (_centerNeed > 0) CaptureForCenter(pcm, rateHz);
            var mode = _displayMode;
            if (mode is SdrDisplayMode.Digitale or SdrDisplayMode.Mappa)
            {
                if (_digitalEngine.InputRateHz != rateHz) _digitalEngine.InputRateHz = rateHz;
                _digitalEngine.Feed(pcm);
            }
            else if (mode is SdrDisplayMode.Sstv or SdrDisplayMode.Modi)
            {
                // SstvEngine and the continuous-mode decoders are written for 8 kHz audio; a receiver at another rate (KiwiSDR: 12 kHz) is resampled
                var p8 = rateHz == 8000 ? pcm.ToArray() : ResampleTo8k(pcm, rateHz);
                if (mode == SdrDisplayMode.Sstv) _sstvEngine.Feed(p8); else _modeEngine.Feed(p8);
            }
        }

        // linear-interpolation resampler, state kept between calls so the chunk boundaries do not click
        private byte[] ResampleTo8k(ReadOnlySpan<byte> pcm, int rateHz)
        {
            if (rateHz != _feedRate) { _feedRate = rateHz; _resPhase = 0; _resLast = 0; _resAa = rateHz > 8500 ? new SDRCrew.Web.Services.Dsp.AntiAliasFilter(rateHz, 3500) : null; }   // low-pass first: the noise above 4 kHz must not fold into the signals
            var step = rateHz / 8000.0;
            var n = pcm.Length / 2;
            _resBuf.Clear();
            for (var i = 0; i < n; i++)
            {
                var cur = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
                if (_resAa != null) cur = (short)Math.Clamp(_resAa.Process(cur), short.MinValue, short.MaxValue);
                while (_resPhase < 1.0)
                {
                    _resBuf.Add((short)(_resLast + (cur - _resLast) * _resPhase));
                    _resPhase += step;
                }
                _resPhase -= 1.0;
                _resLast = cur;
            }
            var res = new byte[_resBuf.Count * 2];
            for (var i = 0; i < _resBuf.Count; i++) { res[i * 2] = (byte)(_resBuf[i] & 0xff); res[i * 2 + 1] = (byte)(_resBuf[i] >> 8); }
            return res;
        }

        public ICommand ShowSpectrumCommand { get; }
        public ICommand ShowDigitalCommand { get; }
        public ICommand ShowSstvCommand { get; }
        public ICommand ShowModiCommand { get; }
        public ICommand ClearModeTextCommand { get; }
        public ICommand ShowStatisticheCommand { get; }
        public ICommand ShowMappaCommand { get; }
        public ICommand OpenDigitalLogCommand { get; }
        public ICommand OpenDecodedFolderCommand { get; }
        public ICommand DeleteDecodedCommand { get; }
        public ICommand ClearDigitalStatsCommand { get; }
        public ICommand OpenSstvFolderCommand { get; }
        public ICommand ShowSstvLiveCommand { get; }
        public ICommand SelectSstvImageCommand { get; }
        // ----- Spettro / Digitale / SSTV switch (three header buttons) -----
        public SdrDisplayMode DisplayMode
        {
            get => _displayMode;
            set
            {
                var old = _displayMode;
                if (!Set(ref _displayMode, value)) return;
                OnPropertyChanged(nameof(IsMappa));
                OnPropertyChanged(nameof(IsSpettro)); OnPropertyChanged(nameof(IsDigitale)); OnPropertyChanged(nameof(IsSstv)); OnPropertyChanged(nameof(IsModi));
                OnPropertyChanged(nameof(IsStatistiche));

                // FT8/FT4/FT2/WSPR... and SSTV are audio tones inside a USB passband (VHF SSTV, the ISS, is FM): the receiver is asked to switch,
                // and to put its mode and bandwidth back when the decoders stop
                var decodes = value is SdrDisplayMode.Digitale or SdrDisplayMode.Sstv or SdrDisplayMode.Modi or SdrDisplayMode.Mappa;
                if (decodes) _source?.BeginDecode(value == SdrDisplayMode.Sstv);
                else if (value is SdrDisplayMode.Spettro or SdrDisplayMode.Statistiche) _source?.EndDecode();

                // the map is the decode list drawn on a map: both keep the digital decoder running, switching between them must not restart it
                var digitalNow = value is SdrDisplayMode.Digitale or SdrDisplayMode.Mappa;
                var digitalBefore = old is SdrDisplayMode.Digitale or SdrDisplayMode.Mappa;
                if (digitalNow && !digitalBefore) StartDigital();
                else if (!digitalNow) _digitalEngine.Stop();

                if (value == SdrDisplayMode.Sstv) _sstvEngine.Start();
                else _sstvEngine.Stop();

                if (value == SdrDisplayMode.Modi) _modeEngine.Start(_selectedModeInfo.Id);
                else _modeEngine.Stop();

                if (value == SdrDisplayMode.Statistiche) RefreshDigitalStats();
            }
        }

        public bool IsSpettro => _displayMode == SdrDisplayMode.Spettro;
        public bool IsDigitale => _displayMode == SdrDisplayMode.Digitale;
        public bool IsSstv => _displayMode == SdrDisplayMode.Sstv;
        public bool IsModi => _displayMode == SdrDisplayMode.Modi;

        // ----- Modi: continuous signal modes (RTTY, CW, selcall tones...) decoded from the same audio -----
        public System.Windows.Data.ListCollectionView ModeList { get; }

        public ModeInfo SelectedModeInfo
        {
            get => _selectedModeInfo;
            set
            {
                if (value == null || !Set(ref _selectedModeInfo, value)) return;
                _modeEngine.SetMode(value.Id);
                ModeInfoText = "";
                OnPropertyChanged(nameof(ModeDescription)); OnPropertyChanged(nameof(IsModeImage)); OnPropertyChanged(nameof(IsModeText));
                OnPropertyChanged(nameof(IsModeDual)); OnPropertyChanged(nameof(IsModeSingleText)); OnPropertyChanged(nameof(IsModeDsc)); OnPropertyChanged(nameof(Dsc));
            }
        }

        public string ModeDescription => _selectedModeInfo.Description;
        public bool IsModeImage => _selectedModeInfo.IsImage;
        public bool IsModeText => !_selectedModeInfo.IsImage;
        /// <summary>Two decoders on the same audio, read side by side (classic and neural CW).</summary>
        public bool IsModeDual => _selectedModeInfo.Id == "cwboth";
        /// <summary>GMDSS DSC: a list of the calls and a map instead of a plain text box.</summary>
        public bool IsModeDsc => _selectedModeInfo.Id is "dsc" or "dscvhf" or "ccir493";
        public DscHub? Dsc => DscHub.Shared;
        public bool IsModeSingleText => IsModeText && !IsModeDual && !IsModeDsc;
        public string ModeHeader1 => SDRCrew.Web.Loc.T("Classico", "Classic");
        public string ModeHeader2 => SDRCrew.Web.Loc.T("Neurale (DeepCW)", "Neural (DeepCW)");

        // ----- pictures from the image modes (weather fax) -----
        private const int FaxMaxLines = 2400;
        private WriteableBitmap? _faxBitmap;
        private int _faxLines, _faxWidth;
        public WriteableBitmap? FaxBitmap { get => _faxBitmap; private set => Set(ref _faxBitmap, value); }

        private bool _faxReceiving; private string _faxProgressText = "";
        public bool FaxReceiving { get => _faxReceiving; private set => Set(ref _faxReceiving, value); }
        public string FaxProgressText { get => _faxProgressText; private set => Set(ref _faxProgressText, value); }

        private void StartFaxImage(int width)
        {
            FaxReceiving = true; FaxProgressText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Fax_Progress, 0);
            _faxWidth = width; _faxLines = 0;
            FaxBitmap = new WriteableBitmap(width, FaxMaxLines, 96, 96, PixelFormats.Gray8, null);
        }

        private void AddFaxLine(byte[] row)
        {
            if (_faxBitmap == null || _faxLines >= FaxMaxLines || row.Length != _faxWidth) return;
            _faxBitmap.WritePixels(new Int32Rect(0, _faxLines, _faxWidth, 1), row, _faxWidth, 0);
            _faxLines++;
            if (_faxLines % 4 == 0) FaxProgressText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Fax_Progress, _faxLines);
        }

        private void SaveFaxImage()
        {
            FaxReceiving = false;
            if (_faxBitmap == null || _faxLines < 5) return;
            try
            {
                var dir = System.IO.Path.Combine(SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir, "fax");
                System.IO.Directory.CreateDirectory(dir);
                var path = System.IO.Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".png");
                var crop = new CroppedBitmap(_faxBitmap, new Int32Rect(0, 0, _faxWidth, _faxLines));
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(crop));
                using (var fs = System.IO.File.Create(path)) enc.Save(fs);
                OnModeText((char)10 + Res.Strings.Modi_FaxSaved + " " + path + (char)10);
            }
            catch { /* the picture stays on screen even if it cannot be saved */ }
        }
        public string ModeInfoText { get => _modeInfoText; private set => Set(ref _modeInfoText, value); }

        public string ModeText { get { lock (_modeText) return _modeText.ToString(); } }

        public string ModeText2 { get { lock (_modeText2) return _modeText2.ToString(); } }

        private void OnModeText2(string t)
        {
            lock (_modeText2)
            {
                _modeText2.Append(t);
                if (_modeText2.Length > 30000) _modeText2.Remove(0, _modeText2.Length - 20000);
            }
            _dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(ModeText2)));
        }

        private void OnModeText(string t)
        {
            lock (_modeText)
            {
                _modeText.Append(t);
                if (_modeText.Length > 30000) _modeText.Remove(0, _modeText.Length - 20000);
            }
            _dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(ModeText)));
        }
        public bool IsStatistiche => _displayMode == SdrDisplayMode.Statistiche;
        public bool IsMappa => _displayMode == SdrDisplayMode.Mappa;

        public static DigitalMode[] DigitalModes { get; } =
            { DigitalMode.Ft8, DigitalMode.Ft4, DigitalMode.Ft2, DigitalMode.Lq8, DigitalMode.Lq4, DigitalMode.Lq2, DigitalMode.Lq16, DigitalMode.Jt65, DigitalMode.Msk144, DigitalMode.Wspr,
          DigitalMode.Q65A15, DigitalMode.Q65A30, DigitalMode.Q65A60, DigitalMode.Q65A120,
          DigitalMode.Q65B60, DigitalMode.Q65C60, DigitalMode.Q65D60, DigitalMode.Q65E60, DigitalMode.Q65B120, DigitalMode.Q65C120, DigitalMode.Q65D120, DigitalMode.Q65E120,
          DigitalMode.Js8A, DigitalMode.Js8B, DigitalMode.Js8C, DigitalMode.Js8E, DigitalMode.Js8I };

        public DigitalMode SelectedDigitalMode
        {
            get => _selectedDigitalMode;
            set
            {
                if (!Set(ref _selectedDigitalMode, value)) return;
                _digitalEngine.SetMode(value);
                OnPropertyChanged(nameof(SuggestedDigitalFrequencies));
            }
        }

        // ----- frequency suggestions (click a band to tune there) - shared by Digitale and SSTV -----
        // only what the receiver can actually tune: a KiwiSDR has no 6 m / 2 m / 70 cm, an RTL-SDR has everything from the lower HF end
        /// <summary>A band button; lit while the receiver is tuned to it (within half a kHz).</summary>
        public class PresetItem : ObservableObject
        {
            private bool _isActive;
            public PresetItem(FrequencyPreset p) { Band = p.Band; Hz = p.Hz; }
            public string Band { get; }
            public long Hz { get; }
            public bool IsActive { get => _isActive; set => Set(ref _isActive, value); }
        }

        private PresetItem[] _digitalPresets = Array.Empty<PresetItem>(), _sstvPresets = Array.Empty<PresetItem>();
        private PresetItem[] BuildPresets(IEnumerable<FrequencyPreset> list)
        {
            var items = list.Where(f => f.Hz <= MaxHz).Select(f => new PresetItem(f)).ToArray();
            MarkActive(items);
            return items;
        }
        private void MarkActive(PresetItem[] items)
        {
            var hz = FrequencyHz;
            foreach (var i in items) i.IsActive = hz > 0 && Math.Abs(i.Hz - hz) <= 500;
        }
        public PresetItem[] SuggestedDigitalFrequencies => _digitalPresets = BuildPresets(DigitalModeInfo.SuggestedFrequencies(_selectedDigitalMode));
        public PresetItem[] SuggestedSstvFrequencies => _sstvPresets = BuildPresets(SstvModeInfo.SuggestedFrequencies);
        private long MaxHz => _source?.MaxFrequencyHz ?? long.MaxValue;
        /// <summary>The digital modes that make sense on the current receiver (the VHF-only ones are not offered on a KiwiSDR).</summary>
        public DigitalMode[] AvailableDigitalModes => DigitalModes.Where(m => { var p = DigitalModeInfo.SuggestedFrequencies(m); return p.Length == 0 || p.Any(f => f.Hz <= MaxHz); }).ToArray();
        public ICommand TuneToFrequencyCommand { get; }

        private void TuneToPreset(long hz) => _source?.TuneTo(hz, _displayMode == SdrDisplayMode.Sstv);

        public ObservableCollection<DigitalDecode> DigitalDecodes { get; } = new();

        // ----- the map: stations heard on the digital modes (the last 48 h of the log, plus what decodes now) -----
        public ObservableCollection<DigitalStation> DigitalStations { get; } = new();
        private readonly Dictionary<string, DigitalStation> _stationIndex = new();
        private int _stationsVersion;
        public int StationsVersion { get => _stationsVersion; private set => Set(ref _stationsVersion, value); }

        public record MapAgeChoice(int Minutes, string Label);
        public static string MapAllLabel => Res.Strings.Map_All;
        public static string[] MapBandChoices => new[] { MapAllLabel }.Concat(HamBand.OrderedLabels).ToArray();
        public static MapAgeChoice[] MapAgeChoices => new MapAgeChoice[]
        {
            new(15, Res.Strings.Map_Age15), new(60, Res.Strings.Map_Age60), new(360, Res.Strings.Map_Age360), new(1440, Res.Strings.Map_Age1440), new(0, Res.Strings.Map_AgeAll),
        };
        private string _mapBand = "";
        private int _mapAgeMinutes = 60;
        // "" (all bands) is what the map wants; the combo box shows and returns the localized "All"
        public string MapBand
        {
            get => _mapBand.Length == 0 ? MapAllLabel : _mapBand;
            set
            {
                var v = value == MapAllLabel ? "" : value ?? "";
                if (Set(ref _mapBand, v)) { StationsVersion++; OnPropertyChanged(nameof(MapBandFilter)); OnPropertyChanged(nameof(MapSummary)); }
            }
        }
        public string MapBandFilter => _mapBand;
        public int MapAgeMinutes { get => _mapAgeMinutes; set { if (Set(ref _mapAgeMinutes, value)) { StationsVersion++; OnPropertyChanged(nameof(MapSummary)); } } }
        public string MapSummary => $"{DigitalStations.Count(s => (_mapBand.Length == 0 || s.Band == _mapBand) && (_mapAgeMinutes == 0 || (DateTime.UtcNow - s.LastUtc).TotalMinutes <= _mapAgeMinutes))} / {DigitalStations.Count}";

        public void RefreshMap() { StationsVersion++; OnPropertyChanged(nameof(MapSummary)); }

        private void NoteStation(string callsign, string? band, string mode, string? country, string? grid, int snr, double? km, DateTime utc)
        {
            if (band == null) return;
            var key = $"{callsign}|{band}|{mode}";
            if (!_stationIndex.TryGetValue(key, out var st))
            {
                st = new DigitalStation { Callsign = callsign, Band = band, Mode = mode };
                _stationIndex[key] = st;
                DigitalStations.Insert(0, st);
            }
            else if (utc >= st.LastUtc) DigitalStations.Move(DigitalStations.IndexOf(st), 0);
            if (utc >= st.LastUtc) { st.LastUtc = utc; st.SnrDb = snr; }
            st.Count++;
            st.Country ??= country;
            if (grid != null) st.Grid = grid;                      // a station's locator is only in some of its messages: keep the last one seen
            if (km != null) st.DistanceKm = km;
            StationsVersion++;
            OnPropertyChanged(nameof(MapSummary));
        }

        private void LoadRecentStations()
        {
            _ = Task.Run(() =>
            {
                var entries = DigitalLog.Read(DateTime.UtcNow.AddHours(-48));
                _dispatcher.BeginInvoke(() =>
                {
                    foreach (var e in entries)
                        if (e.Callsign != null) NoteStation(e.Callsign, e.Band, e.Mode, e.Country, e.Grid, e.SnrDb, e.DistanceKm, e.UtcTime);
                    // NoteStation counts every message: that is what "Count" means (how many times heard)
                });
            });
        }
        public string DigitalStatusText { get => _digitalStatusText; private set => Set(ref _digitalStatusText, value); }

        // Own QTH locator, for the "Distanza" column and the Statistiche tab. Free text (no strict
        // validation beyond what MaidenheadLocator.TryParse already tolerates) - an invalid/empty
        // value just means distance stays blank, same graceful degradation as an unresolved Country.
        public string MyLocator
        {
            get => _myLocator;
            set
            {
                var v = (value ?? "").Trim().ToUpperInvariant();
                if (_myLocator == v) return;
                _myLocator = v;
                OnPropertyChanged();
                SDRCrew.Web.Services.StationLocator.Set(v);
            }
        }

        public ObservableCollection<DigitalBandStatsRow> DigitalStatsRows { get; } = new();

        private void RefreshDigitalStats()
        {
            DigitalStatsRows.Clear();
            foreach (var row in DigitalStatsStore.BuildRows(_digitalStats.Snapshot())) DigitalStatsRows.Add(row);
        }

        // ----- SSTV -----
        public ObservableCollection<SstvGalleryItem> SstvGallery { get; } = new();
        public WriteableBitmap? SstvLiveBitmap { get => _sstvLiveBitmap; private set => Set(ref _sstvLiveBitmap, value); }
        public string SstvStatusText { get => _sstvStatusText; private set => Set(ref _sstvStatusText, value); }

        // Reception progress, so the user can tell the decoder is working before the picture is complete.
        private double _sstvProgress; private bool _sstvReceiving; private string _sstvProgressText = ""; private int _sstvHeight; private string _sstvLabel = "";
        public double SstvProgress { get => _sstvProgress; private set => Set(ref _sstvProgress, value); }
        public bool SstvReceiving { get => _sstvReceiving; private set => Set(ref _sstvReceiving, value); }
        public string SstvProgressText { get => _sstvProgressText; private set => Set(ref _sstvProgressText, value); }
        public SstvGalleryItem? SelectedSstvImage { get => _selectedSstvImage; set { if (Set(ref _selectedSstvImage, value)) _sstvRetouch?.Reset(); } }

        // AI enhance / complete of the selected picture (a new copy, shown first in the gallery)
        private SstvRetouch? _sstvRetouch;
        public SstvRetouch SstvRetouch => _sstvRetouch ??= new SstvRetouch(() => SelectedSstvImage, item => { SstvGallery.Insert(0, item); SelectedSstvImage = item; });

        // Rows arrive off the jt9 subprocess's own background task, one per decoded message. Distance
        // is computed here (not in DigitalModeEngine): it needs the user's own locator, a desktop
        // setting the web-layer decoder has no business knowing about.
        private void OnDigitalDecoded(DigitalDecode d)
        {
            double? distanceKm = null;
            if (d.Grid != null && MaidenheadLocator.TryParse(_myLocator, out var myLat, out var myLon) &&
                MaidenheadLocator.TryParse(d.Grid, out var theirLat, out var theirLon))
            {
                distanceKm = GeoDistance.Km(myLat, myLon, theirLat, theirLon);
            }
            if (distanceKm.HasValue) d = d with { DistanceKm = distanceKm };

            var bandLabel = HamBand.Classify(FrequencyHz);
            if (d.Country != null && bandLabel is string band)
                _digitalStats.Record(band, d.Country, distanceKm, d.Message);

            // every decode goes into the monthly log file straight away (statistics and map are built from it)
            DigitalLog.Append(new DigitalLogEntry(d.PeriodStartUtc.ToUniversalTime(), DigitalModeInfo.DisplayName(d.Mode), FrequencyHz / 1e6, bandLabel,
                d.SnrDb, d.DtSeconds, d.AudioFreqHz, d.Message, d.Callsign, d.Country, d.Grid, distanceKm));

            // the SWL tool only reports what the user's own receiver heard, never a remote KiwiSDR
            if (_source is not Views.Kiwi.KiwiViewModel)
                SwlService.OnDecoded(new DigitalLogEntry(d.PeriodStartUtc.ToUniversalTime(), DigitalModeInfo.DisplayName(d.Mode), FrequencyHz / 1e6, bandLabel,
                    d.SnrDb, d.DtSeconds, d.AudioFreqHz, d.Message, d.Callsign, d.Country, d.Grid, distanceKm));

            _dispatcher.BeginInvoke(() =>
            {
                if (d.Callsign != null) NoteStation(d.Callsign, bandLabel, DigitalModeInfo.DisplayName(d.Mode), d.Country, d.Grid, d.SnrDb, distanceKm, d.PeriodStartUtc.ToUniversalTime());
                DigitalDecodes.Insert(0, d);
                while (DigitalDecodes.Count > 500) DigitalDecodes.RemoveAt(DigitalDecodes.Count - 1);
                if (_displayMode == SdrDisplayMode.Statistiche) RefreshDigitalStats();
            });
        }

        private void OnDigitalStatus(string s) => _dispatcher.BeginInvoke(() => DigitalStatusText = s);

        private void OnSstvImageStarted(SstvMode mode, int width, int height) => _dispatcher.BeginInvoke(() =>
        {
            SstvLiveBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Rgb24, null);
            _sstvHeight = height; _sstvLabel = SstvModeInfo.Label(mode);
            SstvProgress = 0; SstvReceiving = true;
            SstvProgressText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Sstv_Progress, _sstvLabel, 0, height, 0);
        });

        // Rows arrive off the decoder's own audio-feed thread, one per completed scan line.
        private void OnSstvLineDecoded(int row, byte[] rgb) => _dispatcher.BeginInvoke(() =>
        {
            var bmp = _sstvLiveBitmap;
            if (bmp == null || row >= bmp.PixelHeight) return;
            // sourceRect addresses rgb (a single fresh row, so it starts at 0,0); destinationX/Y place it in the bitmap.
            bmp.WritePixels(new Int32Rect(0, 0, bmp.PixelWidth, 1), rgb, bmp.PixelWidth * 3, 0, row);
            if (_sstvHeight > 0)
            {
                SstvProgress = Math.Min(1, (row + 1) / (double)_sstvHeight);
                SstvProgressText = string.Format(CultureInfo.InvariantCulture, Res.Strings.Sstv_Progress, _sstvLabel, row + 1, _sstvHeight, (int)Math.Round(SstvProgress * 100));
            }
        });

        private void OnSstvImageSaved(SstvImageInfo info) => _dispatcher.BeginInvoke(() =>
        {
            SstvGallery.Insert(0, new SstvGalleryItem(info));
            SstvReceiving = false;
        });

        private void OnSstvStatus(string s) => _dispatcher.BeginInvoke(() =>
        {
            SstvStatusText = s;
            if (!s.StartsWith("Ricezione ", StringComparison.Ordinal) || s.StartsWith("Ricezione interrotta", StringComparison.Ordinal)) SstvReceiving = false;
        });

        private void LoadSstvGallery()
        {
            try
            {
                if (!Directory.Exists(SstvEngine.GalleryFolder)) return;
                var files = Directory.GetFiles(SstvEngine.GalleryFolder, "*.png")
                    .OrderByDescending(f => File.GetLastWriteTimeUtc(f));
                foreach (var f in files) SstvGallery.Add(new SstvGalleryItem(ParseSstvFileName(f)));
            }
            catch { /* best effort */ }
        }

        // Recovers what BeginImage/SaveImage encoded into the filename (SDRCrew_SSTV_yyyyMMdd_HHmmss_Mode[_incompleta].png)
        // so past receptions can repopulate the gallery without a sidecar metadata file.
        private static SstvImageInfo ParseSstvFileName(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var parts = name.Split('_');
            var mode = SstvMode.MartinM1;
            var partial = name.Contains("_incompleta", StringComparison.Ordinal);   // an AI copy adds "_IA" after it
            var receivedUtc = File.GetLastWriteTimeUtc(path);
            if (parts.Length >= 5 &&
                DateTime.TryParseExact(parts[2] + "_" + parts[3], "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                receivedUtc = parsed;
                Enum.TryParse(parts[4], out mode);
            }
            var (w, h) = SstvModeInfo.Size(mode);
            return new SstvImageInfo(path, receivedUtc, mode, w, h, partial);
        }

    }
}
