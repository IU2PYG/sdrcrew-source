using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Drm;
using SDRCrew.Web.Models;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Drm
{
    public record DrmSourceOption(string Label, int Mode);

    public class DrmViewModel : ObservableObject
    {
        private readonly ModuleManager _manager;
        private readonly DrmEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly DrmSettings _settings;
        private readonly DispatcherTimer _clock;
        private PcmAudioPlayer? _player;
        private DeviceInfo? _selectedDevice;
        private DrmSourceOption _selectedSource;
        private string _freqText, _ppmText;
        private bool _wasRunning;
        private double _level, _volume = 0.8;
        private int _gainIndex;

        public DrmViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager; _engine = manager.Drm; _enumerator = enumerator; _dispatcher = dispatcher;
            _settings = _engine.SettingsStore.Load();
            Sources = new List<DrmSourceOption>
            {
                new(Loc.T("Campionamento diretto, ingresso Q (dongle senza convertitore)", "Direct sampling, Q input (dongle without upconverter)"), 2),
                new(Loc.T("Campionamento diretto, ingresso I", "Direct sampling, I input"), 1),
                new(Loc.T("Sintonizzatore (RTL-SDR Blog V4 / con convertitore)", "Tuner (RTL-SDR Blog V4 / with upconverter)"), 0),
            };
            _selectedSource = Sources.FirstOrDefault(o => o.Mode == _settings.DirectSamplingMode) ?? Sources[0];
            _freqText = _settings.FrequencyKHz.ToString("0.###", CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_settings.GainTenthsDb);
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopDrm(), () => _engine.IsRunning);
            _wasRunning = _engine.IsRunning;
            _engine.AudioReady += OnAudio;
            _engine.SlideReceived += (data, name) => _dispatcher.BeginInvoke(() => ShowSlide(data, name));
            _engine.StatusChanged += () => _dispatcher.BeginInvoke(OnStatusChanged);
            _ = LoadDevicesAsync();
            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, __) =>
            {
                Level = _engine.IsRunning ? _engine.Level : 0;
                OnPropertyChanged(nameof(DecodeLabel)); OnPropertyChanged(nameof(DetailText)); PollServices(); PollJournaline(); PollEpg();
                if (_wasRunning && !_engine.IsRunning) OnStatusChanged();
            }, dispatcher);
            _clock.Start();
        }

        public string TitleText => "DRM · Digital Radio Mondiale";
        public string SubtitleText => Loc.T("Radio digitale in onde corte (3-26 MHz), decodificata dal ricevitore integrato", "Digital radio on shortwave (3-26 MHz), decoded by the built-in receiver");
        public string FreqLabel => Loc.T("Frequenza del segnale DRM (kHz)", "DRM signal frequency (kHz)");
        public string SourceLabel => Loc.T("Ingresso HF", "HF input");
        public string FlipLabel => Loc.T("Inverti lo spettro (se non decodifica)", "Flip the spectrum (if it does not decode)");
        public string VolumeLabel => Loc.T("Volume", "Volume");
        public string SignalLabel => Loc.T("Segnale", "Signal");
        public string HintText => Loc.T(
            "Inserisci la frequenza centrale di una trasmissione DRM (cerca nelle liste delle stazioni, categoria digitale). Serve un'antenna per onde corte; con un dongle senza convertitore si usa il campionamento diretto, che a 8 bit è debole: il DRM va ricevuto con un segnale forte. Il ricevitore decodifica da solo: quando aggancia, l'audio parte entro qualche secondo.",
            "Enter the centre frequency of a DRM broadcast (look it up in the station lists, digital category). You need a shortwave antenna; a dongle without an upconverter uses direct sampling, which is weak at 8 bits: DRM needs a strong signal. The receiver decodes on its own: once it locks, the audio starts within a few seconds.");
        public string DetailText => !_engine.IsRunning ? "" : _engine.NativeDetails;
        public string DecodeLabel => !_engine.IsRunning ? "" : _engine.HasAudio ? Loc.T("Audio decodificato", "Audio decoded") + (string.IsNullOrEmpty(_engine.NativeInfo) ? "" : " - " + _engine.NativeInfo) : Loc.T("In attesa di agganciare il segnale DRM…", "Waiting to lock on the DRM signal…");

        public IReadOnlyList<DrmSourceOption> Sources { get; }
        public ObservableCollection<DeviceInfo> Devices { get; } = new();
        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public bool IsLive => _engine.IsRunning;
        public string StatusLabel => _engine.IsRunning ? Res.Strings.Common_ReceptionActive
            : _engine.LastError != null ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, _engine.LastError) : Res.Strings.Common_NotStarted;
        public double Level { get => _level; private set => Set(ref _level, value); }

        public double Volume
        {
            get => _volume;
            set { if (Set(ref _volume, value) && _player != null) _player.Volume = (float)value; }
        }

        public bool Flip
        {
            get => _settings.FlipSpectrum;
            set { _settings.FlipSpectrum = value; Save(); OnPropertyChanged(); }
        }

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _settings.DeviceIndex = value.Index; Save(); } }
        }

        public DrmSourceOption SelectedSource
        {
            get => _selectedSource;
            set { if (value != null && Set(ref _selectedSource, value)) { _settings.DirectSamplingMode = value.Mode; Save(); } }
        }

        public string FreqText
        {
            get => _freqText;
            set { if (Set(ref _freqText, value ?? "") && double.TryParse(_freqText.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f is >= 500 and <= 30000) { _settings.FrequencyKHz = f; Save(); } }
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

        // ---- Journaline: a small browser over the objects received so far
        public record JlLink(string Text, int Target, bool Available);
        private DrmJournalineService? _jlService; private int _jlSeen = -1, _jlId; private readonly Stack<int> _jlHistory = new();
        private bool _jlVisible; private string _jlTitle = "", _jlBody = "", _jlStatus = "";
        public ObservableCollection<JlLink> JlLinks { get; } = new();
        public bool JlVisible { get => _jlVisible; private set => Set(ref _jlVisible, value); }
        public string JlTitle { get => _jlTitle; private set => Set(ref _jlTitle, value); }
        public string JlBody { get => _jlBody; private set => Set(ref _jlBody, value); }
        public string JlStatus { get => _jlStatus; private set => Set(ref _jlStatus, value); }
        public string JlLabel => "Journaline";
        public string JlHomeText => Loc.T("⌂ Inizio", "⌂ Home");
        public string JlBackText => Loc.T("← Indietro", "← Back");
        public ICommand JlOpenCommand => new RelayCommand(p => { if (p is int id) { _jlHistory.Push(_jlId); _jlId = id; RefreshJournaline(); } });
        public ICommand JlBackCommand => new RelayCommand(() => { _jlId = _jlHistory.Count > 0 ? _jlHistory.Pop() : 0; RefreshJournaline(); });
        public ICommand JlHomeCommand => new RelayCommand(() => { _jlHistory.Clear(); _jlId = 0; RefreshJournaline(); });

        // Audio service selection: a DRM multiplex can carry up to four audio services
        public ObservableCollection<DrmServiceEntry> ServiceOptions { get; } = new(); private DrmServiceEntry? _selectedServiceOption; private string _serviceSig = ""; private bool _syncingService;
        public bool ServicesVisible => ServiceOptions.Count > 1;
        public string ServiceLabelText => Loc.T("Servizio audio", "Audio service");
        public DrmServiceEntry? SelectedServiceOption
        {
            get => _selectedServiceOption;
            set { if (value != null && !_syncingService && Set(ref _selectedServiceOption, value)) _engine.SelectedService = value.ShortId; }
        }
        private void PollServices()
        {
            var list = _engine.IsRunning ? _engine.Services : Array.Empty<DrmServiceEntry>();
            var sig = string.Join("|", list.Select(s => $"{s.ShortId}:{s.Label}:{s.Codec}:{s.Language}")); var active = _engine.IsRunning ? _engine.ActiveServiceId : -1;
            if (sig != _serviceSig)
            {
                _serviceSig = sig; _syncingService = true;
                try { ServiceOptions.Clear(); foreach (var s in list) ServiceOptions.Add(s); } finally { _syncingService = false; }
                OnPropertyChanged(nameof(ServicesVisible));
            }
            var cur = ServiceOptions.FirstOrDefault(s => s.ShortId == active);
            if (cur != null && !ReferenceEquals(cur, _selectedServiceOption)) { _syncingService = true; try { _selectedServiceOption = cur; OnPropertyChanged(nameof(SelectedServiceOption)); } finally { _syncingService = false; } }
        }

        // Electronic programme guide (EPG): services and their next programmes, as broadcast in the SPI carousel
        private DrmEpgService? _epgService; private int _epgSeen = -1; private bool _epgVisible; private string _epgText = "", _epgStatus = "";
        public bool EpgVisible { get => _epgVisible; private set => Set(ref _epgVisible, value); }
        public string EpgText { get => _epgText; private set => Set(ref _epgText, value); }
        public string EpgStatus { get => _epgStatus; private set => Set(ref _epgStatus, value); }
        public string EpgLabel => Loc.T("Guida programmi", "Programme guide");

        private void PollEpg()
        {
            var s = _engine.IsRunning ? _engine.Epg : null; var seen = s == null ? -1 : s.Updates;
            if (ReferenceEquals(s, _epgService) && seen == _epgSeen) return;
            _epgService = s; _epgSeen = seen; RefreshEpg();
        }

        private void RefreshEpg()
        {
            var s = _epgService; if (s == null || s.ProgrammeCount == 0 && s.Services.Count == 0) { EpgVisible = false; EpgText = EpgStatus = ""; return; }
            EpgVisible = true; var now = DateTime.UtcNow; var sb = new System.Text.StringBuilder();
            foreach (var sv in s.Services.Where(x => s.Programmes(x.Sid).Count > 0).Concat(s.Services.Where(x => s.Programmes(x.Sid).Count == 0)))
            {
                var list = s.Programmes(sv.Sid); if (sb.Length > 0) sb.AppendLine();
                sb.AppendLine(sv.Name.Length > 0 ? sv.Name : "0x" + sv.Sid.ToString("X6"));
                foreach (var p in list.Where(x => x.End == null || x.End > now).Take(8))
                {
                    var t = p.Start == null ? "     " : (p.LocalOffsetMinutes != 0 ? p.LocalStart!.Value : p.Start.Value.ToLocalTime()).ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
                    sb.AppendLine($"  {t}  {p.Name}"); if (p.Description.Length > 0) sb.AppendLine("        " + p.Description);
                }
            }
            EpgText = sb.ToString().TrimEnd();
            EpgStatus = string.Format(CultureInfo.InvariantCulture, Loc.T("{0} programmi, {1} servizi", "{0} programmes, {1} services"), s.ProgrammeCount, s.Services.Count);
        }

        private void PollJournaline()
        {
            var s = _engine.IsRunning ? _engine.Journaline : null;
            var seen = s?.Updates ?? -1;
            if (ReferenceEquals(s, _jlService) && seen == _jlSeen) return;
            if (!ReferenceEquals(s, _jlService)) { _jlHistory.Clear(); _jlId = 0; }
            _jlService = s; _jlSeen = seen; RefreshJournaline();
        }

        private void RefreshJournaline()
        {
            var s = _jlService; JlLinks.Clear();
            if (s == null || s.Count == 0) { JlVisible = false; JlTitle = JlBody = JlStatus = ""; return; }
            JlVisible = true;
            JlStatus = s.TocObjectCount > 0 ? string.Format(CultureInfo.InvariantCulture, Loc.T("{0} oggetti ricevuti su {1}", "{0} of {1} objects received"), s.Count, s.TocObjectCount) : string.Format(CultureInfo.InvariantCulture, Loc.T("{0} oggetti ricevuti", "{0} objects received"), s.Count);
            var o = s.Get(_jlId);
            if (o == null) { JlTitle = Loc.T("In attesa di questa pagina…", "Waiting for this page…"); JlBody = Loc.T("Il servizio trasmette le pagine a rotazione: arriverà tra poco.", "The service sends its pages in a loop: it will arrive shortly."); return; }
            JlTitle = o.Title;
            JlBody = string.Join(Environment.NewLine, new[] { o.Body }.Concat(o.Rows.Select(r => string.Join("   ", r))).Where(t => t.Length > 0));
            foreach (var l in o.Links) JlLinks.Add(new JlLink(l.text, l.target, s.Has(l.target)));
        }

        private System.Windows.Media.ImageSource? _slide; private string _slideCaption = "";
        /// <summary>The latest slideshow picture received over the DRM data service (null until one arrives).</summary>
        public System.Windows.Media.ImageSource? Slide { get => _slide; private set { if (Set(ref _slide, value)) OnPropertyChanged(nameof(HasSlide)); } }
        public bool HasSlide => _slide != null;
        public string SlideCaption { get => _slideCaption; private set => Set(ref _slideCaption, value); }
        public string SlideLabel => Loc.T("Immagine ricevuta (slideshow)", "Received picture (slideshow)");

        private void ShowSlide(byte[] data, string name)
        {
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit(); bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bmp.StreamSource = new System.IO.MemoryStream(data); bmp.EndInit(); bmp.Freeze();
                Slide = bmp; SlideCaption = (string.IsNullOrEmpty(name) ? "" : name + " · ") + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            }
            catch (Exception) { /* a damaged picture: keep the previous one */ }
        }

        private void Save() => _engine.SettingsStore.Save(_settings);

        private void OnAudio(byte[] pcm, int rate)
        {
            var p = _player;
            if (p == null || p.SampleRate != rate)
            {
                p?.Dispose();
                p = _player = new PcmAudioPlayer(rate, 2, 400) { Volume = (float)_volume };
            }
            p.Write(pcm, pcm.Length);
        }

        private async System.Threading.Tasks.Task StartAsync()
        {
            try { await LoadDevicesAsync(); await _manager.StartDrmAsync(_selectedDevice?.Index ?? _settings.DeviceIndex); }   // fresh receiver list: it is only refilled on status changes, so a swapped dongle left the old index
            catch (Exception ex)
            {
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Loc.T("Impossibile avviare DRM: {0}", "Could not start DRM: {0}"), ex.Message), "DRM", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            OnStatusChanged();
        }

        private void OnStatusChanged()
        {
            _wasRunning = _engine.IsRunning;
            if (!_engine.IsRunning) { _player?.Dispose(); _player = null; }
            OnPropertyChanged(nameof(IsLive)); OnPropertyChanged(nameof(StatusLabel)); OnPropertyChanged(nameof(DecodeLabel)); OnPropertyChanged(nameof(DetailText));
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
    }
}
