using System;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    // One band of the audio equalizer, with the ranges of a Yaesu three-band parametric EQ
    // (FTDX10/FTDX101): centre frequency in 100 Hz steps inside the band's own range, level -20..+10 dB,
    // bandwidth 1..10 (1 = narrowest).
    public sealed class EqBand : INotifyPropertyChanged
    {
        private bool _enabled; private double _freqHz; private double _gainDb; private int _width = 5;

        public EqBand(string title, double minHz, double maxHz, double defaultHz) { Title = title; MinHz = minHz; MaxHz = maxHz; _freqHz = defaultHz; }

        public string Title { get; }
        public double MinHz { get; }
        public double MaxHz { get; }
        public const double MinGainDb = -20, MaxGainDb = 10;

        public bool Enabled { get => _enabled; set => Set(ref _enabled, value, nameof(Enabled)); }
        public double FreqHz { get => _freqHz; set => Set(ref _freqHz, Math.Clamp(Math.Round(value / 100) * 100, MinHz, MaxHz), nameof(FreqHz), nameof(FreqLabel)); }
        public double GainDb { get => _gainDb; set => Set(ref _gainDb, Math.Clamp(Math.Round(value), MinGainDb, MaxGainDb), nameof(GainDb), nameof(GainLabel)); }
        public int Width { get => _width; set => Set(ref _width, Math.Clamp(value, 1, 10), nameof(Width), nameof(WidthLabel)); }

        public string FreqLabel => $"{FreqHz:0} Hz";
        public string GainLabel => $"{GainDb:+0;-0;0} dB";
        public string WidthLabel => $"BW {Width}";

        // Bandwidth 1..10 -> quality factor of the peaking filter, 4 (narrow) down to 0.5 (very wide).
        public double Q => 4.0 * Math.Pow(0.5 / 4.0, (Width - 1) / 9.0);
        public bool Active => Enabled && Math.Abs(GainDb) >= 0.5;

        public event PropertyChangedEventHandler? PropertyChanged;
        internal event Action? Changed;

        private void Set<T>(ref T field, T value, params string[] names)
        {
            if (Equals(field, value)) return;
            field = value;
            foreach (var n in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
            Changed?.Invoke();
        }
    }

    // The equalizer shared by every audio player of the program: one setting, edited from the panel of any tab,
    // remembered between runs (%AppData%\SDRCrew\audio_eq.json).
    public sealed class ParametricEq : INotifyPropertyChanged
    {
        // PathName must be initialised BEFORE Shared: the constructor loads the file, and static initialisers run in textual order
        // (with the order reversed the path was still null while loading, so the saved settings were never read back).
        private static readonly string PathName = Path.Combine(Rtl433SettingsStore.AppDataDir, "audio_eq.json");

        public static ParametricEq Shared { get; } = new ParametricEq();
        private bool _enabled; private bool _loading;
        private readonly bool _persist = true;
        private int _version;
        private System.Threading.Timer? _saveTimer;

        public EqBand Low { get; } = new("LOW", 100, 700, 300);
        public EqBand Mid { get; } = new("MID", 700, 1500, 1000);
        public EqBand High { get; } = new("HIGH", 1500, 3200, 2400);

        public bool Enabled { get => _enabled; set { if (_enabled == value) return; _enabled = value; Touch(nameof(Enabled)); } }

        /// <summary>Increments at every change; the players recompute their filters when they notice it.</summary>
        public int Version => _version;
        public bool Active => Enabled && (Low.Active || Mid.Active || High.Active);

        public event PropertyChangedEventHandler? PropertyChanged;

        private ParametricEq() : this(true) { }

        /// <summary>For tests: <paramref name="persist"/> false keeps the setting in memory only (the user's saved equalizer is neither read nor overwritten).</summary>
        internal ParametricEq(bool persist)
        {
            _persist = persist;
            if (persist) Load();
            foreach (var b in new[] { Low, Mid, High }) b.Changed += () => Touch(null);
        }

        public void Reset()
        {
            _loading = true;
            Low.Enabled = Mid.Enabled = High.Enabled = false;
            Low.FreqHz = 300; Mid.FreqHz = 1000; High.FreqHz = 2400;
            Low.GainDb = Mid.GainDb = High.GainDb = 0;
            Low.Width = Mid.Width = High.Width = 5;
            _loading = false;
            Touch(null);
        }

        private void Touch(string? name)
        {
            if (_loading) return;
            System.Threading.Interlocked.Increment(ref _version);
            if (name != null) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            if (!_persist) return;
            _saveTimer?.Dispose();
            _saveTimer = new System.Threading.Timer(_ => Save(), null, 800, System.Threading.Timeout.Infinite);
        }

        private sealed class BandDto { public bool On { get; set; } public double Hz { get; set; } public double Db { get; set; } public int Bw { get; set; } = 5; }
        private sealed class Dto { public bool Enabled { get; set; } public BandDto? Low { get; set; } public BandDto? Mid { get; set; } public BandDto? High { get; set; } }

        private void Load()
        {
            _loading = true;
            try
            {
                if (!File.Exists(PathName)) return;
                var d = JsonSerializer.Deserialize<Dto>(File.ReadAllText(PathName));
                if (d == null) return;
                _enabled = d.Enabled;
                Apply(Low, d.Low); Apply(Mid, d.Mid); Apply(High, d.High);
            }
            catch { /* corrupt file: defaults */ }
            finally { _loading = false; }

            static void Apply(EqBand b, BandDto? s) { if (s == null) return; b.Enabled = s.On; b.FreqHz = s.Hz; b.GainDb = s.Db; b.Width = s.Bw; }
        }

        private void Save()
        {
            try
            {
                static BandDto Of(EqBand b) => new() { On = b.Enabled, Hz = b.FreqHz, Db = b.GainDb, Bw = b.Width };
                Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
                File.WriteAllText(PathName, JsonSerializer.Serialize(new Dto { Enabled = Enabled, Low = Of(Low), Mid = Of(Mid), High = Of(High) }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* best effort */ }
        }
    }

    // The filter itself, one instance per player: three peaking biquads per channel working on 16-bit PCM.
    internal sealed class EqProcessor
    {
        private readonly int _channels, _rate;
        private readonly double[][] _coef = new double[3][];           // b0 b1 b2 a1 a2 per band
        private readonly double[][,] _state;                            // [band][channel, x1 x2 y1 y2]
        private readonly bool[] _on = new bool[3];
        private int _seen = -1;

        public EqProcessor(int sampleRate, int channels)
        {
            _rate = sampleRate; _channels = channels;
            _state = new[] { new double[channels, 4], new double[channels, 4], new double[channels, 4] };
            for (var i = 0; i < 3; i++) _coef[i] = new double[5];
        }

        private void Refresh(ParametricEq eq)
        {
            _seen = eq.Version;
            var bands = new[] { eq.Low, eq.Mid, eq.High };
            for (var i = 0; i < 3; i++)
            {
                var b = bands[i];
                var was = _on[i];
                _on[i] = eq.Enabled && b.Active && b.FreqHz < _rate / 2.2;
                if (!_on[i]) { if (was) Array.Clear(_state[i]); continue; }
                var amp = Math.Pow(10, b.GainDb / 40);
                var w0 = 2 * Math.PI * b.FreqHz / _rate;
                var alpha = Math.Sin(w0) / (2 * b.Q);
                var cos = Math.Cos(w0);
                var a0 = 1 + alpha / amp;
                _coef[i][0] = (1 + alpha * amp) / a0;
                _coef[i][1] = -2 * cos / a0;
                _coef[i][2] = (1 - alpha * amp) / a0;
                _coef[i][3] = _coef[i][1];
                _coef[i][4] = (1 - alpha / amp) / a0;
            }
        }

        /// <summary>Filters <paramref name="count"/> bytes of interleaved 16-bit PCM in place.</summary>
        public void Process(byte[] pcm, int count, ParametricEq eq)
        {
            if (_seen != eq.Version) Refresh(eq);
            var frames = count / (2 * _channels);
            for (var band = 0; band < 3; band++)
            {
                if (!_on[band]) continue;
                var c = _coef[band]; var st = _state[band];
                for (var ch = 0; ch < _channels; ch++)
                {
                    double x1 = st[ch, 0], x2 = st[ch, 1], y1 = st[ch, 2], y2 = st[ch, 3];
                    for (var f = 0; f < frames; f++)
                    {
                        var o = (f * _channels + ch) * 2;
                        double x = (short)(pcm[o] | (pcm[o + 1] << 8));
                        var y = c[0] * x + c[1] * x1 + c[2] * x2 - c[3] * y1 - c[4] * y2;
                        x2 = x1; x1 = x; y2 = y1; y1 = y;
                        var s = (int)Math.Round(Math.Clamp(y, short.MinValue, short.MaxValue));
                        pcm[o] = (byte)s; pcm[o + 1] = (byte)(s >> 8);
                        // the next band reads the clipped value from the buffer; the state keeps the unclipped y
                    }
                    st[ch, 0] = x1; st[ch, 1] = x2; st[ch, 2] = y1; st[ch, 3] = y2;
                }
            }
        }
    }
}
