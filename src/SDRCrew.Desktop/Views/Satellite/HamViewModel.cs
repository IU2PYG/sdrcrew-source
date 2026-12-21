using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Aprs;
using SDRCrew.Web.Services.Satellite;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Satellite
{
    public sealed class HamRecItem
    {
        public HamRecItem(string path, long bytes) { Path = path; Bytes = bytes; }
        public string Path { get; }
        public long Bytes { get; }
        public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
        public string Info
        {
            get
            {
                string time = "";
                try { var rate = 0; using var fs = File.OpenRead(Path); var h = new byte[44]; if (fs.Read(h, 0, 44) == 44) rate = h[24] | (h[25] << 8) | (h[26] << 16) | (h[27] << 24); if (rate > 0) { var s = (int)((Bytes - 44) / 2 / rate); time = $"{s / 60}:{s % 60:00} · "; } } catch { }
                return time + (Bytes / 1024) + " KB";
            }
        }
    }

    /// <summary>
    /// HAM satellites: listens to a satellite's downlink live (FM repeaters, linear SSB/CW transponders) and, while it is above the
    /// horizon, retunes the receiver every second to follow the Doppler shift. Receive only.
    /// </summary>
    public class HamViewModel : ObservableObject
    {
        private readonly ModuleManager _manager;
        private readonly SpectrumEngine _engine;
        private readonly SatelliteEngine _sat;
        private readonly SatSettings _s;
        private readonly Action _save;
        private readonly Func<(bool Ok, double Lat, double Lon)> _observer;

        private PcmAudioPlayer? _player;
        private Guid _subscription;
        private bool _running, _busy;
        private string _status = "";
        private SatTargetItem? _selected;
        private long _tunedHz;
        private SatPosition? _pos;
        private double _offsetKHz;
        private readonly SstvEngine _sstv = new();
        private SDRCrew.Web.Services.Modes.CwDecoder? _cw;
        private bool _cwOn;
        private string _cwText = "", _cwInfo = "";
        private readonly System.Windows.Threading.Dispatcher _ui = Application.Current.Dispatcher;
        private bool _sstvOn;
        private WriteableBitmap? _sstvBitmap;
        private BitmapImage? _lastImage;
        private string _sstvStatus = "";
        private int _sstvHeight;
        private readonly List<short> _resBuf = new();

        // ---- FT4 from satellites (the same decoder as the SDR tab)
        private readonly DigitalModeEngine _ft4 = new();
        private bool _ft4On;

        // ---- SSDV (JPEG pictures in packets) from AX.25 1200 baud
        private readonly object _ssdvLock = new();
        private readonly Dictionary<string, SsdvImage> _ssdvImages = new();
        private readonly Dictionary<string, string> _ssdvSaved = new();
        private AfskDemodulator? _afsk; private int _afskRate;
        private SDRCrew.Web.Services.Satellite.G3ruhDemodulator? _g3ruh;
        private bool _packet9600On;
        private SsdvImage? _ssdvCurrent;
        private bool _ssdvOn, _ssdvDirty;
        private int _ssdvPackets;
        private BitmapImage? _ssdvPicture;
        private string _ssdvText = "";

        // ---- audio recording
        private FileStream? _wav; private long _wavBytes; private readonly object _wavLock = new();
        private bool _recordAudio;
        private PcmAudioPlayer? _playPlayer; private System.Threading.CancellationTokenSource? _playCts;
        private string? _playingPath;
        private double _resPhase; private short _resLast; private int _feedRate;

        public HamViewModel(ModuleManager manager, SatelliteEngine sat, SatSettings settings, Action save, Func<(bool, double, double)> observer)
        {
            _manager = manager; _engine = manager.Ham; _sat = sat; _s = settings; _save = save; _observer = observer;
            _engine.SetSquelch(_s.HamSquelchPercent);
            _running = _engine.IsRunning;
            _sstv.ImageStarted += (mode, w, h) => _ui.BeginInvoke(() => { SstvBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Rgb24, null); _sstvHeight = h; SstvStatus = Loc.T("Ricezione immagine SSTV…", "Receiving an SSTV picture…"); });
            _sstv.LineDecoded += (row, rgb) => _ui.BeginInvoke(() =>
            {
                var bmp = _sstvBitmap;
                if (bmp == null || row >= bmp.PixelHeight) return;
                bmp.WritePixels(new Int32Rect(0, 0, bmp.PixelWidth, 1), rgb, bmp.PixelWidth * 3, 0, row);
                if (_sstvHeight > 0) SstvStatus = Loc.T($"Ricezione SSTV: riga {row + 1} di {_sstvHeight}", $"Receiving SSTV: line {row + 1} of {_sstvHeight}");
            });
            _sstv.ImageSaved += info => _ui.BeginInvoke(() =>
            {
                try
                {
                    var b = new BitmapImage(); b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.UriSource = new Uri(info.FilePath); b.EndInit(); b.Freeze();
                    LastImage = b;
                }
                catch { }
                SstvStatus = Loc.T("Immagine salvata: ", "Picture saved: ") + Path.GetFileName(info.FilePath);
            });
            _sstv.StatusChanged += s => _ui.BeginInvoke(() => { if (!s.StartsWith("Ricezione ", StringComparison.Ordinal)) SstvStatus = s; });
            OpenSstvFolderCommand = new RelayCommand(() => { try { Directory.CreateDirectory(SstvEngine.GalleryFolder); Process.Start(new ProcessStartInfo(SstvEngine.GalleryFolder) { UseShellExecute = true }); } catch { } });
            CenterCommand = new RelayCommand(() => OffsetKHz = 0);
            _ft4.Decoded += d => _ui.BeginInvoke(() =>
            {
                Ft4Lines.Insert(0, $"{d.PeriodStartUtc:HH:mm:ss} {d.SnrDb,4} dB {d.AudioFreqHz,5} Hz  {d.Message}");
                while (Ft4Lines.Count > 100) Ft4Lines.RemoveAt(Ft4Lines.Count - 1);
                OnPropertyChanged(nameof(HasFt4Lines));
            });
            OpenSsdvFileCommand = new RelayCommand(OpenSsdvFile);
            OpenSsdvFolderCommand2 = new RelayCommand(() => { try { Directory.CreateDirectory(SsdvFolder); Process.Start(new ProcessStartInfo(SsdvFolder) { UseShellExecute = true }); } catch { } });
            PlayCommand = new RelayCommand(p => { if (p is HamRecItem r) TogglePlay(r); });
            DeleteRecCommand = new RelayCommand(p => { if (p is HamRecItem r) DeleteRec(r); });
            OpenAudioFolderCommand = new RelayCommand(() => { try { Directory.CreateDirectory(AudioFolder); Process.Start(new ProcessStartInfo(AudioFolder) { UseShellExecute = true }); } catch { } });
            ReloadRecordings();
            NudgeCommand = new RelayCommand(p => { if (double.TryParse(p?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) OffsetKHz = Math.Clamp(OffsetKHz + d, -PassbandHalf, PassbandHalf); });
            ToggleCommand = new RelayCommand(() => { if (_running) Stop(); else _ = StartAsync(); }, () => !_busy && (_running || _selected != null));
            MutualCommand = new RelayCommand(OpenMutual, () => _selected != null);
        }

        public ICommand MutualCommand { get; }
        public string MutualText => Loc.T("Visibilità reciproca con un'altra stazione…", "Mutual visibility with another station…");
        public string MutualTip => Loc.T("Quando tu e un altro radioamatore potete vedere insieme questo satellite, per fissare un collegamento.", "When you and another amateur can both see this satellite, to arrange a contact.");

        private void OpenMutual()
        {
            if (_selected == null) return;
            var (ok, lat, lon) = _observer();
            var mine = ok ? string.Format(CultureInfo.InvariantCulture, "{0:0.####}, {1:0.####}", lat, lon) : "";
            new MutualVisibilityWindow(_sat, _selected.Target, mine).Show();
        }

        public ICommand ToggleCommand { get; }
        public ICommand OpenSstvFolderCommand { get; }
        public ICommand OpenSsdvFileCommand { get; }
        public ICommand OpenSsdvFolderCommand2 { get; }
        public ICommand PlayCommand { get; }
        public ICommand DeleteRecCommand { get; }
        public ICommand OpenAudioFolderCommand { get; }
        public ICommand CenterCommand { get; }
        public ICommand NudgeCommand { get; }
        public Func<int> DeviceIndex { get; set; } = () => 0;

        public SatTargetItem? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                _pos = null;
                _offsetKHz = 0;
                if (value != null) { SDRCrew.Web.Services.Satellite.SatTelemetry.Norad = value.Target.Norad; SstvDecode = value.Target.Sstv; Ft4Decode = value.Target.Ft4; FuncubeDecode = value.Target.Funcube; }
                if (_running && value != null) Retune(force: true);
                RefreshTlm(force: true);
                OnPropertyChanged(nameof(OffsetKHz)); OnPropertyChanged(nameof(HasPassband)); OnPropertyChanged(nameof(PassbandHalf)); OnPropertyChanged(nameof(OffsetText));
                RaiseAll();
            }
        }

        // ---- linear transponders: tune anywhere inside the passband, the Doppler still follows
        public double PassbandHalf => _selected?.Target.PassbandKHz ?? 0;
        public bool HasPassband => PassbandHalf > 0;
        public double OffsetKHz
        {
            get => _offsetKHz;
            set
            {
                var v = Math.Round(Math.Clamp(value, -PassbandHalf, PassbandHalf), 1);
                if (Math.Abs(v - _offsetKHz) < 0.001) return;
                _offsetKHz = v; OnPropertyChanged(); OnPropertyChanged(nameof(OffsetText));
                if (_running) Retune(force: true);
                RaiseAll();
            }
        }
        public string OffsetText => (_offsetKHz >= 0 ? "+" : "−") + Math.Abs(_offsetKHz).ToString("0.0", CultureInfo.InvariantCulture) + " kHz";

        // ---- SSTV from satellites (ISS, QMR-KWT-2...): the listening audio goes to the same decoder the SDR tab uses
        public bool SstvDecode
        {
            get => _sstvOn;
            set
            {
                if (_sstvOn == value) return;
                _sstvOn = value; OnPropertyChanged();
                if (value && _running) _sstv.Start(); else if (!value) _sstv.Stop();
            }
        }
        public WriteableBitmap? SstvBitmap { get => _sstvBitmap; private set { if (Set(ref _sstvBitmap, value)) OnPropertyChanged(nameof(HasSstvPreview)); } }
        public BitmapImage? LastImage { get => _lastImage; private set { if (Set(ref _lastImage, value)) OnPropertyChanged(nameof(HasLastImage)); } }
        public bool HasSstvPreview => _sstvBitmap != null;
        public bool HasLastImage => _lastImage != null;
        public string SstvStatus { get => _sstvStatus; private set => Set(ref _sstvStatus, value); }

        public bool CwDecode
        {
            get => _cwOn;
            set
            {
                if (_cwOn == value) return;
                _cwOn = value; OnPropertyChanged();
                if (value)
                {
                    var d = new SDRCrew.Web.Services.Modes.CwDecoder();
                    d.Text += t => _ui.BeginInvoke(() => { CwText = (_cwText + t); if (_cwText.Length > 600) CwText = _cwText.Substring(_cwText.Length - 600); });
                    d.Info += i => _ui.BeginInvoke(() => CwInfo = i);
                    _cw = d; CwText = ""; CwInfo = "";
                }
                else { var d = _cw; _cw = null; d?.Dispose(); CwInfo = ""; }
            }
        }
        public string CwText { get => _cwText; private set { if (Set(ref _cwText, value)) OnPropertyChanged(nameof(HasCwText)); } }
        public string CwInfo { get => _cwInfo; private set => Set(ref _cwInfo, value); }
        public bool HasCwText => _cwText.Length > 0;

        public bool Ft4Decode
        {
            get => _ft4On;
            set
            {
                if (_ft4On == value) return;
                _ft4On = value; OnPropertyChanged();
                if (value && _running) StartFt4(); else if (!value) _ft4.Stop();
            }
        }
        public ObservableCollection<string> Ft4Lines { get; } = new();

        // ---- 9600 baud G3RUH packets (cubesat telemetry, SSDV): decoded from the raw IQ of the dongle, not from the 8 kHz audio
        public ObservableCollection<string> PacketLines { get; } = new();
        public bool HasPacketLines => PacketLines.Count > 0;
        public bool Packet9600
        {
            get => _packet9600On;
            set { if (_packet9600On == value) return; _packet9600On = value; if (_running) { if (value) StartPacket9600(); else StopPacket9600(); } OnPropertyChanged(); }
        }

        // ---- every other cubesat downlink we know (Lucky-7, FOSSASAT-2, AAUSAT-4, SMOG-P...): a bank of receivers tries all the frame formats on the same IQ; only frames whose CRC or Reed-Solomon passed are shown
        private SDRCrew.Web.Services.Satellite.SatHamLive? _satFrames; private bool _satFramesOn;
        public ObservableCollection<string> SatFrameLines { get; } = new();
        public bool HasSatFrameLines => SatFrameLines.Count > 0;

        // ---- telemetry over time: a field of the packets received from the chosen satellite, drawn as a line
        private string _tlmField = ""; private DateTime _tlmAt = DateTime.MinValue;
        public ObservableCollection<string> TlmFields { get; } = new();
        public bool HasTlm => TlmFields.Count > 0;
        public string TlmTitle => Loc.T("Telemetria nel tempo", "Telemetry over time");
        public PointCollection TlmPoints { get; private set; } = new();
        public string TlmRange { get; private set; } = "";
        public string TlmField { get => _tlmField; set { if (Set(ref _tlmField, value ?? "")) DrawTlm(); } }

        /// <summary>Reads the stored readings of the chosen satellite again (at most every few seconds unless <paramref name="force"/>).</summary>
        public void RefreshTlm(bool force = false)
        {
            if (!force && DateTime.UtcNow - _tlmAt < TimeSpan.FromSeconds(5)) return;
            _tlmAt = DateTime.UtcNow;
            var norad = _selected?.Target.Norad ?? 0;
            var fields = norad > 0 ? SatTelemetryLog.Fields(norad) : Array.Empty<string>();
            if (!fields.SequenceEqual(TlmFields)) { TlmFields.Clear(); foreach (var f in fields) TlmFields.Add(f); OnPropertyChanged(nameof(HasTlm)); }
            if (!fields.Contains(_tlmField)) { _tlmField = fields.Count > 0 ? fields[0] : ""; OnPropertyChanged(nameof(TlmField)); }
            DrawTlm();
        }

        private void DrawTlm()
        {
            var norad = _selected?.Target.Norad ?? 0;
            var series = norad > 0 && _tlmField.Length > 0 ? SatTelemetryLog.Series(norad, _tlmField) : Array.Empty<(DateTime T, double V)>();
            var pts = new PointCollection();
            foreach (var (x, y) in SatTelemetryLog.Scale(series, 300, 80)) pts.Add(new Point(x, y));
            pts.Freeze(); TlmPoints = pts;
            TlmRange = series.Count == 0 ? "" : string.Format(CultureInfo.InvariantCulture, "{0:0.###} … {1:0.###}  ·  {2} {3}", series.Min(s => s.V), series.Max(s => s.V), series.Count, Loc.T("letture", "readings"));
            OnPropertyChanged(nameof(TlmPoints)); OnPropertyChanged(nameof(TlmRange));
        }
        public bool SatFramesDecode
        {
            get => _satFramesOn;
            set { if (_satFramesOn == value) return; _satFramesOn = value; if (_running) { if (value) StartSatFrames(); else StopSatFrames(); } OnPropertyChanged(); }
        }

        private void StartSatFrames()
        {
            StopSatFrames();
            var live = SDRCrew.Web.Services.Satellite.SatHamLive.ForIq(SpectrumEngine.CaptureSampleRateHz);
            live.FrameDecoded += f => _ui.BeginInvoke(() =>
            {
                SatFrameLines.Insert(0, DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + f.Text);
                while (SatFrameLines.Count > 40) SatFrameLines.RemoveAt(SatFrameLines.Count - 1);
                OnPropertyChanged(nameof(HasSatFrameLines));
                RefreshTlm();
            });
            // the bank needs about 40% of real time at 2 MS/s: it runs on its own thread so that a slow PC drops blocks for the bank only, not for the receiver
            var queue = new System.Collections.Concurrent.BlockingCollection<(byte[] Iq, int Frames)>(new System.Collections.Concurrent.ConcurrentQueue<(byte[], int)>(), 64);
            _satQueue = queue;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { foreach (var (iq, frames) in queue.GetConsumingEnumerable()) live.ProcessIq(iq, frames); }
                catch (Exception) { /* a bank error must not take the application down */ }
            });
            _satFrames = live; UpdateIqSubscription();
        }

        private System.Collections.Concurrent.BlockingCollection<(byte[] Iq, int Frames)>? _satQueue;

        private void StopSatFrames() { _satFrames = null; var q = _satQueue; _satQueue = null; q?.CompleteAdding(); UpdateIqSubscription(); }

        private void StartPacket9600()
        {
            StopPacket9600();
            _g3ruh = new SDRCrew.Web.Services.Satellite.G3ruhDemodulator(SpectrumEngine.CaptureSampleRateHz);
            _g3ruh.FrameDecoded += OnPacket9600;
            UpdateIqSubscription();
        }

        private void StopPacket9600()
        {
            _g3ruh = null;
            UpdateIqSubscription();
        }

        // the raw IQ feeds the 9600 baud packet decoder and the FUNcube receiver: one subscription, whichever of them is on
        private void UpdateIqSubscription()
        {
            _engine.IqBlock -= OnIqBlock;
            if (_g3ruh != null || _fun != null || _satFrames != null) _engine.IqBlock += OnIqBlock;
        }

        private void OnIqBlock(byte[] iq, int frames) { _g3ruh?.ProcessIq(iq, frames); _fun?.ProcessIq(iq, frames); if (_satQueue is { } q && !q.IsAddingCompleted) { var copy = new byte[frames * 2]; Buffer.BlockCopy(iq, 0, copy, 0, copy.Length); try { q.TryAdd((copy, frames)); } catch (InvalidOperationException) { /* stopped meanwhile */ } } }

        // ---- FUNcube-1 (AO-73) telemetry: 1200 baud BPSK with the AO-40 error correction, decoded natively from the IQ
        private FuncubeIqReceiver? _fun; private bool _funOn;
        private readonly FuncubeTelemetry.Collector _funCollector = new();
        private string _funLatest = "", _funOrbit = "";
        private int _funFrames;
        public ObservableCollection<string> FuncubeLines { get; } = new();
        public bool HasFuncubeLines => FuncubeLines.Count > 0;
        public string FuncubeLatest { get => _funLatest; private set { if (Set(ref _funLatest, value)) OnPropertyChanged(nameof(HasFuncubeLatest)); } }
        public bool HasFuncubeLatest => _funLatest.Length > 0;
        public string FuncubeOrbit { get => _funOrbit; private set { if (Set(ref _funOrbit, value)) OnPropertyChanged(nameof(HasFuncubeOrbit)); } }
        public bool HasFuncubeOrbit => _funOrbit.Length > 0;
        public bool FuncubeDecode
        {
            get => _funOn;
            set { if (_funOn == value) return; _funOn = value; if (_running) { if (value) StartFuncube(); else StopFuncube(); } OnPropertyChanged(); }
        }

        private void StartFuncube()
        {
            StopFuncube();
            _funFrames = 0;
            _fun = new FuncubeIqReceiver(SpectrumEngine.CaptureSampleRateHz);
            _fun.FrameDecoded += OnFuncubeFrame;
            _funCollector.OnWholeOrbit = (id, w) => _ui.BeginInvoke(() =>
            {
                if (w.Count == 0) return;
                var t = w.Select(x => x.BlackChassis).ToList(); var b = w.Select(x => x.BatterymV).ToList();
                FuncubeOrbit = Loc.T($"Orbita intera ({id}): {w.Count} campioni al minuto · telaio {t.Min():0.0}…{t.Max():0.0} °C · batteria {b.Min() / 1000.0:0.00}…{b.Max() / 1000.0:0.00} V",
                                     $"Whole orbit ({id}): {w.Count} one-minute samples · chassis {t.Min():0.0}…{t.Max():0.0} °C · battery {b.Min() / 1000.0:0.00}…{b.Max() / 1000.0:0.00} V");
            });
            UpdateIqSubscription();
        }

        private void StopFuncube() { _fun = null; UpdateIqSubscription(); }

        private void OnFuncubeFrame(byte[] frame, int corrected)
        {
            var lines = FuncubeTelemetry.Describe(frame);
            _funCollector.Add(frame);
            _ui.BeginInvoke(() =>
            {
                _funFrames++;
                FuncubeLatest = string.Join(Environment.NewLine, lines);
                var msg = lines.FirstOrDefault(l => l.StartsWith("Messaggio: ", StringComparison.Ordinal) || l.StartsWith("Message: ", StringComparison.Ordinal));
                var head = lines.Count > 0 ? lines[0] : "";
                FuncubeLines.Insert(0, DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + (msg ?? head)
                    + (corrected > 0 ? Loc.T($"  ({corrected} byte corretti)", $"  ({corrected} bytes corrected)") : ""));
                while (FuncubeLines.Count > 60) FuncubeLines.RemoveAt(FuncubeLines.Count - 1);
                OnPropertyChanged(nameof(HasFuncubeLines));
            });
        }

        private void OnPacket9600(byte[] frame)
        {
            var text = DescribeAx25(frame);
            _ui.BeginInvoke(() =>
            {
                PacketLines.Insert(0, DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + text);
                while (PacketLines.Count > 40) PacketLines.RemoveAt(PacketLines.Count - 1);
                OnPropertyChanged(nameof(HasPacketLines));
            });
            OnAx25Frame(frame);          // a 9600 baud SSDV picture lands in the same viewer as the 1200 baud ones
        }

        /// <summary>"SRC>DEST[,VIA]: text" for an AX.25 frame (the info field shown as text, or as hex when it is binary telemetry).</summary>
        public static string DescribeAx25(byte[] f) => SDRCrew.Web.Services.Satellite.Ax25Text.Describe(f);
        public bool HasFt4Lines => Ft4Lines.Count > 0;
        private void StartFt4() { _ft4.InputRateHz = _engine.AudioSampleRateHz; _ft4.ResidualShiftHz = ResidualDopplerHz; _ft4.Start(DigitalMode.Ft4); }

        // How far the audio of the pass is still moved by Doppler at a UTC instant: the real Doppler minus what the stepwise retuning already took out.
        // Only for sideband modes (in FM the tones do not move with the carrier the same way). The history of the retuning is kept for the slot being decoded.
        private readonly List<(DateTime Utc, double Hz)> _tuneHistory = new();
        private void NoteTuning(double offsetHz) { lock (_tuneHistory) { _tuneHistory.Add((DateTime.UtcNow, offsetHz)); if (_tuneHistory.Count > 400) _tuneHistory.RemoveRange(0, 200); } }
        private double ResidualDopplerHz(DateTime utc)
        {
            var sel = _selected; if (sel == null) return 0;
            var sign = (sel.Target.ListenMode ?? DemodMode.Nfm) switch { DemodMode.Usb => 1.0, DemodMode.Lsb => -1.0, _ => 0.0 };
            if (sign == 0) return 0;
            var ob = _observer(); if (!ob.Ok) return 0;
            var pos = _sat.GetPosition(sel.Target, ob.Lat, ob.Lon, utc, _sat.FrequencyOf(sel.Target)); if (pos == null || pos.ElevationDeg < 0) return 0;
            double tuned = 0; lock (_tuneHistory) foreach (var h in _tuneHistory) { if (h.Utc <= utc) tuned = h.Hz; else break; }
            return sign * (pos.DopplerHz - tuned);
        }

        public static string SsdvFolder => Path.Combine(SstvEngine.GalleryFolder, "SSDV");
        public static string AudioFolder => Path.Combine(SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir, "satellite", "ham_audio");

        public bool SsdvDecode
        {
            get => _ssdvOn;
            set { if (_ssdvOn == value) return; _ssdvOn = value; OnPropertyChanged(); if (!value) SaveSsdvCurrent(); }
        }
        public BitmapImage? SsdvPicture { get => _ssdvPicture; private set { if (Set(ref _ssdvPicture, value)) OnPropertyChanged(nameof(HasSsdvPicture)); } }
        public bool HasSsdvPicture => _ssdvPicture != null;
        public string SsdvText { get => _ssdvText; private set => Set(ref _ssdvText, value); }

        // ---- audio recording of the pass
        public bool RecordAudio
        {
            get => _recordAudio;
            set
            {
                if (_recordAudio == value) return;
                _recordAudio = value; OnPropertyChanged();
                if (value && _running) StartWav(); else if (!value) StopWav();
            }
        }
        public ObservableCollection<HamRecItem> Recordings { get; } = new();
        public string PlayingPath => _playingPath ?? "";
        public bool HasRecordings => Recordings.Count > 0;

        public bool IsRunning => _running;
        public string ToggleText => _running ? Loc.T("■ Ferma", "■ Stop") : Loc.T("▶ Ascolta", "▶ Listen");

        public bool AutoDoppler { get => _s.HamAutoDoppler; set { if (_s.HamAutoDoppler != value) { _s.HamAutoDoppler = value; _save(); OnPropertyChanged(); } } }

        public int SquelchPercent
        {
            get => _s.HamSquelchPercent;
            set { var v = Math.Clamp(value, 0, 100); if (_s.HamSquelchPercent == v) return; _s.HamSquelchPercent = v; _engine.SetSquelch(v); _save(); OnPropertyChanged(); OnPropertyChanged(nameof(SquelchLabel)); }
        }
        public string SquelchLabel => _s.HamSquelchPercent == 0 ? "off" : $"{_s.HamSquelchPercent * 0.30:0} dB";

        public int Volume
        {
            get => _s.HamVolumePercent;
            set { if (_s.HamVolumePercent == value) return; _s.HamVolumePercent = Math.Clamp(value, 0, 100); if (_player != null) _player.Volume = _s.HamVolumePercent / 100f; _save(); OnPropertyChanged(); }
        }

        public bool Muted
        {
            get => _s.HamMuted;
            set { if (_s.HamMuted == value) return; _s.HamMuted = value; if (_player != null) _player.Muted = value; _save(); OnPropertyChanged(); }
        }

        // ---- live readout
        public string Status => _running ? StateText : _status;

        private string StateText
        {
            get
            {
                if (_selected == null) return "";
                if (_pos == null) return Loc.T("In ascolto (TLE non ancora scaricati: niente Doppler)", "Listening (no TLEs yet: no Doppler)");
                return _pos.ElevationDeg >= 0 ? Loc.T("In ascolto, satellite sopra l'orizzonte", "Listening, satellite above the horizon")
                                              : Loc.T("In ascolto, satellite sotto l'orizzonte", "Listening, satellite below the horizon");
            }
        }

        public string NominalText => _selected == null ? "" : (_sat.FrequencyOf(_selected.Target)).ToString("0.000", CultureInfo.InvariantCulture) + " MHz · " + ModeName;
        private string ModeName => _selected?.Target.ListenMode == DemodMode.Usb ? "USB/CW" : "FM";
        public string PositionText => _pos == null ? "—" : $"Az {_pos.AzimuthDeg:0}° {SatPassItem.Compass(_pos.AzimuthDeg)} · El {_pos.ElevationDeg:0}° · {_pos.RangeKm:0} km";
        public string DopplerText => _pos == null ? "—" : $"{_pos.DopplerHz / 1000.0:+0.00;-0.00} kHz";
        public string TunedText => _tunedHz == 0 ? "—" : (_tunedHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture) + " MHz";
        public string AudioInfo => _player == null ? "—" : $"{_player.SampleRate / 1000.0:0.#} kHz · buffer {_player.BufferedMilliseconds:0} ms";

        private double _signalDbm = -150;
        public double SignalDbm { get => _signalDbm; private set { if (Set(ref _signalDbm, value)) { OnPropertyChanged(nameof(SMeterReadingText)); OnPropertyChanged(nameof(SMeterDbmText)); } } }
        public double SMeterS9Dbm => -93;
        public bool SMeterActive => _running;
        public string SMeterReadingText => _running ? SMeter.SText(_signalDbm, SMeterS9Dbm) : "–";
        public string SMeterDbmText => _running ? _signalDbm.ToString("0", CultureInfo.InvariantCulture).Replace('-', '−') + " dBm" : "";

        /// <summary>Called every second by the tab.</summary>
        public void Tick()
        {
            RefreshSsdv();
            if (_selected == null) return;
            var ob = _observer();
            _pos = ob.Ok ? _sat.GetPosition(_selected.Target, ob.Lat, ob.Lon, DateTime.UtcNow, _sat.FrequencyOf(_selected.Target)) : null;
            if (_running && !_engine.IsRunning)
            {
                _engine.UnsubscribeAudio(_subscription); DisposePlayer();
                _running = false; _status = Res.Strings.Common_StreamLost; Raise();
            }
            if (_running)
            {
                Retune(force: false);
                var gain = _s.GainAuto ? 30 : _engine.ManualGainTenthsDb / 10.0;
                SignalDbm = _engine.ChannelPowerDbfs - gain - 45;
            }
            RaiseAll();
        }

        // The corrected downlink: nominal + Doppler (satellite approaching = received higher). Rounded to 100 Hz and only changed when it moved
        // by 200 Hz or more, so the audio does not stutter.
        private void Retune(bool force)
        {
            if (!_running || _selected == null) return;
            var nominal = (long)Math.Round(_sat.FrequencyOf(_selected.Target) * 1e6 + _offsetKHz * 1000);
            var target = nominal;
            var gran = _ft4On ? 20.0 : 100.0;                        // FT4 tones are about 20 Hz apart: follow the Doppler more closely
            if (_s.HamAutoDoppler && _pos is { ElevationDeg: >= 0 } p) target = nominal + (long)(Math.Round(p.DopplerHz / gran) * gran);
            if (!force && Math.Abs(target - _tunedHz) < (_ft4On ? 20 : 200)) return;
            try
            {
                _manager.RetuneHam(target);
                if (_tunedHz != 0) _fun?.ShiftCarrier(target - _tunedHz);
                NoteTuning(target - nominal);
                _manager.SetHamAudioMode(_selected.Target.ListenMode ?? DemodMode.Nfm);
                _tunedHz = target;
                if (_player != null && _player.SampleRate != _engine.AudioSampleRateHz) CreatePlayer();
            }
            catch (Exception ex) { _status = ex.Message; }
        }

        private async Task StartAsync()
        {
            if (_running || _busy || _selected == null) return;
            _busy = true; Raise();
            try
            {
                var device = DeviceIndex();
                _engine.SetGain(_s.GainAuto, _s.GainTenthsDb);
                _engine.SetRtlAgc(_s.RtlAgc);
                _engine.SetOffsetTuning(false);
                _engine.SetDirectSampling(0);
                _engine.SetFrequencyCorrection(_s.PpmError);
                var nominal = (long)Math.Round(_sat.FrequencyOf(_selected.Target) * 1e6 + _offsetKHz * 1000);
                await _manager.StartHamAsync(device, nominal, _selected.Target.ListenMode ?? DemodMode.Nfm);
                _tunedHz = nominal; NoteTuning(0);
                CreatePlayer();
                var (id, reader) = _engine.SubscribeAudio();
                _subscription = id;
                _ = Task.Run(() => PumpAsync(reader));
                _running = true;
                if (_sstvOn) _sstv.Start();
                if (_ft4On) StartFt4();
                if (_packet9600On) StartPacket9600();
                if (_satFramesOn) StartSatFrames();
                if (_funOn) StartFuncube();
                if (_recordAudio) StartWav();
            }
            catch (Exception ex)
            {
                _status = string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, ex.Message);
                AppMessageBox.Show(Application.Current?.MainWindow, ex.Message, "HAM", MessageBoxButton.OK, MessageBoxImage.Warning);
                try { _manager.StopHam(); } catch { }
                DisposePlayer();
            }
            finally { _busy = false; }
            Raise();
        }

        public void Stop()
        {
            _sstv.Stop(); _ft4.Stop(); StopPacket9600(); StopSatFrames(); StopFuncube();
            StopWav(); SaveSsdvCurrent();
            try { _manager.StopHam(); } catch { }
            _engine.UnsubscribeAudio(_subscription);
            DisposePlayer();
            _running = false; _tunedHz = 0; _status = Res.Strings.Common_Stopped;
            Raise();
        }

        private async Task PumpAsync(ChannelReader<byte[]> reader)
        {
            try
            {
                await foreach (var chunk in reader.ReadAllAsync())
                {
                    _player?.Write(chunk, chunk.Length);
                    if (_sstvOn) _sstv.Feed(ResampleTo8k(chunk, _engine.AudioSampleRateHz));
                    if (_ssdvOn) FeedSsdv(chunk);
                    if (_cwOn) _cw?.Feed(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(ResampleTo8k(chunk, _engine.AudioSampleRateHz)));
                    if (_ft4On) { var r = _engine.AudioSampleRateHz; if (_ft4.InputRateHz != r) _ft4.InputRateHz = r; _ft4.Feed(chunk); }
                    if (_wav != null) WriteWav(chunk);
                }
            }
            catch { }
        }

        // linear-interpolation resampler to the 8 kHz the SSTV decoder expects (state kept between chunks)
        private byte[] ResampleTo8k(byte[] pcm, int rateHz)
        {
            if (rateHz == 8000) return pcm;
            if (rateHz != _feedRate) { _feedRate = rateHz; _resPhase = 0; _resLast = 0; }
            var step = rateHz / 8000.0;
            var n = pcm.Length / 2;
            _resBuf.Clear();
            for (var i = 0; i < n; i++)
            {
                var cur = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
                while (_resPhase < 1.0) { _resBuf.Add((short)(_resLast + (cur - _resLast) * _resPhase)); _resPhase += step; }
                _resPhase -= 1.0; _resLast = cur;
            }
            var res = new byte[_resBuf.Count * 2];
            for (var i = 0; i < _resBuf.Count; i++) { res[i * 2] = (byte)(_resBuf[i] & 0xff); res[i * 2 + 1] = (byte)(_resBuf[i] >> 8); }
            return res;
        }

        // ================================================================== SSDV
        private void FeedSsdv(byte[] pcm)
        {
            var rate = _engine.AudioSampleRateHz;
            if (_afsk == null || _afskRate != rate)
            {
                _afsk = new AfskDemodulator(rate); _afskRate = rate;
                _afsk.FrameDecoded += OnAx25Frame;
            }
            var n = pcm.Length / 2;
            var f = new float[n];
            for (var i = 0; i < n; i++) f[i] = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8)) / 32768f;
            _afsk.Process(f);
        }

        private void OnAx25Frame(byte[] frame)
        {
            // AX.25: addresses (7 bytes each, the last one has bit 0 set), control, PID, then the information field
            var i = 0;
            while (i + 7 <= frame.Length && (frame[i + 6] & 1) == 0) i += 7;
            var infoStart = i + 7 + 2;
            if (infoStart >= frame.Length) return;
            var info = frame.AsSpan(infoStart).ToArray();
            var pkt = Ssdv.FromAx25Info(info);
            if (pkt != null) AddSsdvPacket(pkt);
        }

        private void AddSsdvPacket(SsdvPacket pkt)
        {
            lock (_ssdvLock)
            {
                if (!_ssdvImages.TryGetValue(pkt.Key, out var img)) { _ssdvImages[pkt.Key] = img = new SsdvImage(pkt.Key); }
                if (img.Add(pkt)) { _ssdvPackets++; _ssdvCurrent = img; _ssdvDirty = true; }
            }
        }

        private void RefreshSsdv()
        {
            SsdvImage? img; byte[]? jpg = null;
            lock (_ssdvLock)
            {
                if (!_ssdvDirty || _ssdvCurrent == null) return;
                _ssdvDirty = false; img = _ssdvCurrent;
                jpg = img.BuildJpeg();
            }
            if (jpg == null) return;
            try
            {
                var b = new BitmapImage();
                using (var ms = new MemoryStream(jpg)) { b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.StreamSource = ms; b.EndInit(); }
                b.Freeze();
                SsdvPicture = b;
            }
            catch { }
            var expected = img.ExpectedPackets;
            SsdvText = Loc.T($"{img.Callsign} · immagine {img.ImageId} · {img.Received}" + (expected > 0 ? $" di {expected}" : "") + " pacchetti" + (img.Complete ? " · completa" : ""),
                             $"{img.Callsign} · picture {img.ImageId} · {img.Received}" + (expected > 0 ? $" of {expected}" : "") + " packets" + (img.Complete ? " · complete" : ""));
            if (img.Complete) SaveSsdv(img);
        }

        private void SaveSsdvCurrent() { SsdvImage? img; lock (_ssdvLock) img = _ssdvCurrent; if (img != null && img.Received > 1) SaveSsdv(img); }

        private void SaveSsdv(SsdvImage img)
        {
            try
            {
                byte[]? jpg; lock (_ssdvLock) jpg = img.BuildJpeg();
                if (jpg == null) return;
                Directory.CreateDirectory(SsdvFolder);
                if (!_ssdvSaved.TryGetValue(img.Key, out var path))
                    _ssdvSaved[img.Key] = path = Path.Combine(SsdvFolder, $"{img.Callsign}_{img.ImageId}_{DateTime.Now:yyyyMMdd_HHmmss}.jpg");
                File.WriteAllBytes(path, jpg);
            }
            catch { }
        }

        private void OpenSsdvFile()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = Loc.T("Pacchetti SSDV|*.bin;*.ssdv;*.dat|Tutti i file|*.*", "SSDV packets|*.bin;*.ssdv;*.dat|All files|*.*") };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var data = File.ReadAllBytes(dlg.FileName);
                var n = 0;
                for (var off = 0; off + Ssdv.PacketSize <= data.Length; off += Ssdv.PacketSize)
                    if (Ssdv.TryParse(data.AsSpan(off, Ssdv.PacketSize), out var p)) { AddSsdvPacket(p); n++; }
                SsdvText = n > 0 ? "" : Loc.T("Nessun pacchetto SSDV valido nel file.", "No valid SSDV packet in the file.");
                _ssdvOn = true; OnPropertyChanged(nameof(SsdvDecode));
            }
            catch (Exception ex) { SsdvText = ex.Message; }
        }

        // ================================================================== audio recording (WAV, 16 bit mono)
        private void StartWav()
        {
            lock (_wavLock)
            {
                if (_wav != null) return;
                try
                {
                    Directory.CreateDirectory(AudioFolder);
                    var name = (_selected?.Name.Split(" · ")[0] ?? "HAM");
                    foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
                    var path = Path.Combine(AudioFolder, $"{name.Replace(' ', '_')}_{DateTime.Now:yyyyMMdd_HHmmss}.wav");
                    _wav = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                    _wavBytes = 0;
                    var hdr = new byte[44]; _wav.Write(hdr, 0, 44);          // header is written when the file is closed
                }
                catch { _wav = null; }
            }
        }

        private void WriteWav(byte[] chunk)
        {
            lock (_wavLock) { if (_wav == null) return; _wav.Write(chunk, 0, chunk.Length); _wavBytes += chunk.Length; }
        }

        private void StopWav()
        {
            lock (_wavLock)
            {
                if (_wav == null) return;
                try
                {
                    var rate = _engine.AudioSampleRateHz;
                    var h = new byte[44];
                    void P(int o, string s) { for (var i = 0; i < s.Length; i++) h[o + i] = (byte)s[i]; }
                    void I(int o, int v) { h[o] = (byte)v; h[o + 1] = (byte)(v >> 8); h[o + 2] = (byte)(v >> 16); h[o + 3] = (byte)(v >> 24); }
                    P(0, "RIFF"); I(4, (int)Math.Min(uint.MaxValue, 36 + _wavBytes)); P(8, "WAVE"); P(12, "fmt "); I(16, 16);
                    h[20] = 1; h[22] = 1; I(24, rate); I(28, rate * 2); h[32] = 2; h[34] = 16; P(36, "data"); I(40, (int)_wavBytes);
                    _wav.Seek(0, SeekOrigin.Begin); _wav.Write(h, 0, 44); _wav.Dispose();
                }
                catch { }
                _wav = null;
            }
            _ui.BeginInvoke(ReloadRecordings);
        }

        public void ReloadRecordings()
        {
            Recordings.Clear();
            try
            {
                if (Directory.Exists(AudioFolder))
                    foreach (var f in new DirectoryInfo(AudioFolder).GetFiles("*.wav").OrderByDescending(x => x.CreationTimeUtc).Take(30))
                        Recordings.Add(new HamRecItem(f.FullName, f.Length));
            }
            catch { }
            OnPropertyChanged(nameof(HasRecordings));
        }

        private void DeleteRec(HamRecItem r)
        {
            if (_playingPath == r.Path) StopPlay();
            try { File.Delete(r.Path); } catch { }
            ReloadRecordings();
        }

        private void TogglePlay(HamRecItem r)
        {
            var wasThis = _playingPath == r.Path;
            StopPlay();
            if (wasThis) return;
            _playingPath = r.Path; OnPropertyChanged(nameof(PlayingPath));
            _playCts = new System.Threading.CancellationTokenSource();
            var token = _playCts.Token; var path = r.Path;
            _ = Task.Run(async () =>
            {
                try
                {
                    var data = File.ReadAllBytes(path);
                    if (data.Length < 44) return;
                    var rate = data[24] | (data[25] << 8) | (data[26] << 16) | (data[27] << 24);
                    using var player = new PcmAudioPlayer(rate) { Volume = _s.HamVolumePercent / 100f };
                    _playPlayer = player;
                    var chunk = rate / 5 * 2;                                  // 200 ms
                    for (var off = 44; off < data.Length && !token.IsCancellationRequested; off += chunk)
                    {
                        var n = Math.Min(chunk, data.Length - off);
                        var buf = new byte[n]; Array.Copy(data, off, buf, 0, n);
                        while (player.BufferedMilliseconds > 600 && !token.IsCancellationRequested) await Task.Delay(50, token);
                        player.Write(buf, n);
                    }
                    while (player.BufferedMilliseconds > 50 && !token.IsCancellationRequested) await Task.Delay(100, token);
                }
                catch { }
                finally { _playPlayer = null; _ui.BeginInvoke(() => { if (_playingPath == path) { _playingPath = null; OnPropertyChanged(nameof(PlayingPath)); } }); }
            }, token);
        }

        private void StopPlay()
        {
            try { _playCts?.Cancel(); } catch { }
            _playingPath = null; OnPropertyChanged(nameof(PlayingPath));
        }

        private void CreatePlayer() { DisposePlayer(); _player = new PcmAudioPlayer(_engine.AudioSampleRateHz) { Volume = _s.HamVolumePercent / 100f, Muted = _s.HamMuted }; }
        private void DisposePlayer() { var p = _player; _player = null; p?.Dispose(); }

        private void Raise()
        {
            OnPropertyChanged(nameof(IsRunning)); OnPropertyChanged(nameof(ToggleText)); OnPropertyChanged(nameof(Status));
            CommandManager.InvalidateRequerySuggested();
        }

        private void RaiseAll()
        {
            OnPropertyChanged(nameof(Status)); OnPropertyChanged(nameof(NominalText)); OnPropertyChanged(nameof(PositionText));
            OnPropertyChanged(nameof(DopplerText)); OnPropertyChanged(nameof(TunedText)); OnPropertyChanged(nameof(AudioInfo));
            OnPropertyChanged(nameof(SMeterActive)); OnPropertyChanged(nameof(SMeterReadingText)); OnPropertyChanged(nameof(SMeterDbmText));
        }
    }
}
