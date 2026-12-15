using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Desktop.Views.Spectrum;
using SDRCrew.Web;
using SDRCrew.Web.Services.Jt65;

namespace SDRCrew.Desktop.Views.LineIn
{
    /// <summary>One audio input of the PC: a microphone or line-in, or the sound another program is playing (loopback of an output).</summary>
    public sealed class LineInDevice
    {
        public string Id { get; }
        public string Name { get; }
        public bool Loopback { get; }
        public LineInDevice(string id, string name, bool loopback) { Id = id; Name = name; Loopback = loopback; }
        public string Label => (Loopback ? "🔊 " : "🎤 ") + Name + (Loopback ? Loc.T(" (audio in riproduzione)", " (what is playing)") : "");
        public override string ToString() => Label;
    }

    /// <summary>
    /// "Line in": any audio input of the PC (microphone, line-in, USB sound card, or the audio another program plays) shown on a spectrum and waterfall, and handed to the
    /// digital-modes window (FT8, WSPR, SSTV, RTTY, STANAG...: the same decoders as the receivers) as an <see cref="IDecodeSource"/>. No radio needed: it decodes what the sound card hears.
    /// </summary>
    public class LineInViewModel : ObservableObject, IDecodeSource
    {
        private const int Bins = 600;
        private readonly Dispatcher _dispatcher;
        private WasapiCapture? _capture;
        private LineInDevice? _selected;
        private bool _running;
        private string _status = Loc.T("Fermo", "Stopped");
        private double _gainDb, _levelDb = -90, _maxHz = 4000;
        private int _rate = 48_000;
        private readonly List<float> _ring = new();
        private Fft2? _fft; private int _fftN; private Complex[] _fin = Array.Empty<Complex>(), _fout = Array.Empty<Complex>(); private double[] _win = Array.Empty<double>();
        private DateTime _lastRow = DateTime.MinValue;

        public event Action<double[]>? RowReady;
        public event Action? Cleared;

        public ObservableCollection<LineInDevice> Devices { get; } = new();
        public IReadOnlyList<double> RangeOptions { get; } = new double[] { 3000, 4000, 6000, 12000, 24000 };
        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand RefreshCommand { get; }

        public LineInViewModel(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            StartCommand = new RelayCommand(Start, () => !_running && _selected != null);
            StopCommand = new RelayCommand(Stop, () => _running);
            RefreshCommand = new RelayCommand(LoadDevices);
            var saved = Load();
            _gainDb = saved.GainDb; _maxHz = saved.MaxHz > 0 ? saved.MaxHz : 4000;
            LoadDevices();
            _selected = Devices.FirstOrDefault(d => d.Id == saved.DeviceId && d.Loopback == saved.Loopback) ?? Devices.FirstOrDefault();
        }

        // ----- bindable state -----
        public string Title => Loc.T("Line in", "Line in");
        public string Subtitle => Loc.T("Un ingresso audio del PC su spettro e waterfall, con i decodificatori dei modi digitali", "An audio input of the PC on a spectrum and waterfall, with the digital-mode decoders");
        public string StatusLabel { get => _status; private set => Set(ref _status, value); }
        public bool IsRunning { get => _running; private set { if (Set(ref _running, value)) { OnPropertyChanged(nameof(CanChangeDevice)); OnPropertyChanged(nameof(FrequencyLabel)); OnPropertyChanged(nameof(SourceName)); CommandManager.InvalidateRequerySuggested(); } } }
        public bool CanChangeDevice => !_running;
        public LineInDevice? SelectedDevice
        {
            get => _selected;
            set { if (Set(ref _selected, value)) { Save(); OnPropertyChanged(nameof(SourceName)); OnPropertyChanged(nameof(FrequencyLabel)); CommandManager.InvalidateRequerySuggested(); } }
        }
        public double GainDb { get => _gainDb; set { if (Set(ref _gainDb, Math.Clamp(value, -30, 50))) { OnPropertyChanged(nameof(GainText)); Save(); } } }
        public string GainText => (_gainDb >= 0 ? "+" : "") + _gainDb.ToString("0", CultureInfo.InvariantCulture) + " dB";
        public double MaxHz { get => _maxHz; set { if (Set(ref _maxHz, value)) { Save(); Cleared?.Invoke(); } } }
        public double LevelDb { get => _levelDb; private set => Set(ref _levelDb, value); }
        public string LevelText => _running ? _levelDb.ToString("0", CultureInfo.InvariantCulture) + " dBFS" : "–";
        public string DeviceLabel => Loc.T("Ingresso audio", "Audio input");
        public string GainLabel => Loc.T("Guadagno digitale", "Digital gain");
        public string GainTip => Loc.T("Alza o abbassa il livello prima della decodifica. Il livello giusto fa arrivare i picchi a circa -6 dBFS senza toccare 0 (distorsione).", "Raises or lowers the level before decoding. The right level brings the peaks to about -6 dBFS without touching 0 (distortion).");
        public string RangeLabel => Loc.T("Frequenze mostrate", "Frequencies shown");
        public string LevelLabel => Loc.T("Livello", "Level");
        public string RefreshTip => Loc.T("Rilegge l'elenco degli ingressi (utile dopo aver collegato una scheda audio)", "Reads the list of inputs again (useful after plugging in a sound card)");
        public string OpenDigitalLabel => Loc.T("Modi digitali ↗", "Digital modes ↗");
        public string OpenDigitalTooltip => Loc.T("Apre la finestra dei decodificatori (FT8/FT4/FT2, WSPR, SSTV, RTTY, STANAG...) sull'audio di questo ingresso, con log, mappa e statistiche.",
            "Opens the decoders' window (FT8/FT4/FT2, WSPR, SSTV, RTTY, STANAG...) on this input's audio, with log, map and statistics.");
        public string Hint => Loc.T("Scegli il microfono, la presa line-in o una scheda audio USB. Per decodificare l'audio di un altro programma (per esempio un ricevitore SDR con il suo audio) scegli la voce 🔊 \"audio in riproduzione\" dell'uscita che usa.",
            "Choose the microphone, the line-in jack or a USB sound card. To decode the audio of another program (for example an SDR receiver playing its audio) pick the 🔊 \"what is playing\" entry of the output it uses.");

        // ----- IDecodeSource -----
        public string SourceName => "Line in" + (_selected != null ? " · " + _selected.Name : "");
        public bool IsSdr => false;
        public long DecodeFrequencyHz => 0;
        public long MaxFrequencyHz => 30_000_000;
        public string FrequencyLabel => (_running ? Loc.T("Audio", "Audio") : Loc.T("Audio (fermo)", "Audio (stopped)")) + (_selected != null ? " · " + _selected.Name : "");
        public void BeginDecode(bool sstv) { }
        public void EndDecode() { }
        public void TuneTo(long hz, bool sstv) { }

        // ----- devices -----
        public void LoadDevices()
        {
            var keep = _selected;
            Devices.Clear();
            try
            {
                using var en = new MMDeviceEnumerator();
                foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)) Devices.Add(new LineInDevice(d.ID, d.FriendlyName, false));
                foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)) Devices.Add(new LineInDevice(d.ID, d.FriendlyName, true));
            }
            catch (Exception ex) { StatusLabel = Loc.T("Elenco degli ingressi non disponibile: ", "Input list not available: ") + ex.Message; }
            if (keep != null) { var same = Devices.FirstOrDefault(d => d.Id == keep.Id && d.Loopback == keep.Loopback); if (same != null) { _selected = same; OnPropertyChanged(nameof(SelectedDevice)); } }
            OnPropertyChanged(nameof(Devices));
        }

        // ----- capture -----
        private void Start()
        {
            if (_running) return;
            if (_selected == null) { StatusLabel = Loc.T("Scegli prima un ingresso audio", "Choose an audio input first"); return; }
            StatusLabel = Loc.T("Apro l'ingresso…", "Opening the input…");
            try
            {
                using var en = new MMDeviceEnumerator();
                var dev = en.GetDevice(_selected.Id);
                _capture = _selected.Loopback ? new WasapiLoopbackCapture(dev) : new WasapiCapture(dev);
                _rate = _capture.WaveFormat.SampleRate;
                _capture.DataAvailable += OnData;
                _capture.RecordingStopped += (_, e) => _dispatcher.BeginInvoke(() => { if (e.Exception != null) StatusLabel = Loc.T("Ingresso interrotto: ", "Input stopped: ") + e.Exception.Message; });
                _ring.Clear(); _lastRow = DateTime.MinValue; SetupFft();
                Cleared?.Invoke();
                _capture.StartRecording();
                IsRunning = true;
                StatusLabel = string.Format(CultureInfo.InvariantCulture, Loc.T("In ascolto · {0} kHz", "Listening · {0} kHz"), (_rate / 1000.0).ToString("0.#", CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                StatusLabel = Loc.T("Impossibile aprire l'ingresso: ", "Cannot open the input: ") + ex.Message;
                try { _capture?.Dispose(); } catch { }
                _capture = null;
            }
        }

        private void Stop()
        {
            var c = _capture; _capture = null;
            if (c != null) { try { c.DataAvailable -= OnData; c.StopRecording(); c.Dispose(); } catch { } }
            IsRunning = false; LevelDb = -90; OnPropertyChanged(nameof(LevelText));
            StatusLabel = Loc.T("Fermo", "Stopped");
            DigitalHub.Shared.SourceStopped(this);
        }

        public void Shutdown() { if (_running) Stop(); }

        private void SetupFft()
        {
            _fftN = 1; while (_fftN < _rate / 12.0) _fftN <<= 1;              // about 12 Hz per bin
            _fft = new Fft2(_fftN); _fin = new Complex[_fftN]; _fout = new Complex[_fftN];
            _win = new double[_fftN]; for (var i = 0; i < _fftN; i++) _win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (_fftN - 1));
        }

        private void OnData(object? sender, WaveInEventArgs e)
        {
            var c = _capture; if (c == null) return;
            var wf = c.WaveFormat; var ch = Math.Max(1, wf.Channels);
            var bytesPer = wf.BitsPerSample / 8; var frames = e.BytesRecorded / (bytesPer * ch);
            if (frames <= 0) return;
            var isFloat = bytesPer == 4 && (wf.Encoding == WaveFormatEncoding.IeeeFloat || wf.Encoding == WaveFormatEncoding.Extensible);      // the shared-mode mix of Windows is 32-bit float
            var pcm = new byte[frames * 2]; var gain = Math.Pow(10, _gainDb / 20.0); double sumSq = 0;
            var mono = new float[frames];
            for (var f = 0; f < frames; f++)
            {
                double acc = 0;
                for (var k = 0; k < ch; k++)
                {
                    var o = (f * ch + k) * bytesPer;
                    acc += isFloat
                        ? BitConverter.ToSingle(e.Buffer, o)
                        : bytesPer == 2 ? BitConverter.ToInt16(e.Buffer, o) / 32768.0
                        : bytesPer == 3 ? ((e.Buffer[o] << 8 | e.Buffer[o + 1] << 16 | e.Buffer[o + 2] << 24) >> 8) / 8388608.0
                        : BitConverter.ToInt32(e.Buffer, o) / 2147483648.0;
                }
                var v = Math.Clamp(acc / ch * gain, -1.0, 1.0);
                mono[f] = (float)v; sumSq += v * v;
                var s = (short)(v * 32767); pcm[2 * f] = (byte)(s & 0xFF); pcm[2 * f + 1] = (byte)((s >> 8) & 0xFF);
            }
            DigitalHub.Shared.Feed(this, pcm, _rate);                    // decoded only while the digital window listens to this input
            var db = 10 * Math.Log10(Math.Max(sumSq / frames, 1e-12));
            _ring.AddRange(mono);
            if (_ring.Count > _fftN * 4) _ring.RemoveRange(0, _ring.Count - _fftN * 2);
            var now = DateTime.UtcNow;
            double[]? row = null;
            if (_ring.Count >= _fftN && (now - _lastRow).TotalMilliseconds >= 50) { _lastRow = now; row = Spectrum(); }
            _dispatcher.BeginInvoke(() => { LevelDb = db; OnPropertyChanged(nameof(LevelText)); if (row != null) RowReady?.Invoke(row); });
        }


        // dB per column from 0 Hz to MaxHz (the highest bin of a column wins, so a narrow carrier is not averaged away)
        private double[] Spectrum()
        {
            var start = _ring.Count - _fftN;
            for (var i = 0; i < _fftN; i++) _fin[i] = new Complex(_ring[start + i] * _win[i], 0);
            _fft!.Forward(_fin, _fout);
            var maxHz = Math.Min(_maxHz, _rate / 2.0); var hzPerBin = _rate / (double)_fftN; var lastBin = Math.Max(8, (int)(maxHz / hzPerBin));
            var cols = new double[Bins];
            for (var x = 0; x < Bins; x++)
            {
                var b0 = x * lastBin / Bins; var b1 = Math.Max(b0 + 1, (x + 1) * lastBin / Bins); double peak = 0;
                for (var b = b0; b < b1 && b < _fftN / 2; b++) peak = Math.Max(peak, _fout[b].Magnitude);
                cols[x] = 20 * Math.Log10(peak / _fftN + 1e-9);
            }
            return cols;
        }

        // ----- saved choices -----
        private sealed class Saved { public string DeviceId { get; set; } = ""; public bool Loopback { get; set; } public double GainDb { get; set; } public double MaxHz { get; set; } = 4000; }
        private static string FilePath => Path.Combine(SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir, "line-in.json");
        private static Saved Load() { try { return JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath)) ?? new Saved(); } catch { return new Saved(); } }
        private void Save()
        {
            try { File.WriteAllText(FilePath, JsonSerializer.Serialize(new Saved { DeviceId = _selected?.Id ?? "", Loopback = _selected?.Loopback ?? false, GainDb = _gainDb, MaxHz = _maxHz })); } catch { }
        }
    }
}
