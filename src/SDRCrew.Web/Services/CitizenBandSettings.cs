using System;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    public class CitizenBandSettings
    {
        public int DeviceIndex { get; set; }
        public long FrequencyHz { get; set; } = 26_965_000; // channel 1 (band D) the first time; afterwards the last tuned frequency is saved and restored
        public DemodMode Mode { get; set; } = DemodMode.Am;

        // Source (tuner) settings. Unlike Shortwave, default is the normal tuner path: 27 MHz is inside the R820T's
        // range (and a V4 dongle's upconverter covers it), while direct sampling only aliases down from above ~14 MHz.
        public int NeuralLevel { get; set; }   // RNNoise noise suppression, 0 = off
        public int DirectSamplingMode { get; set; }
        public bool OffsetTuning { get; set; }
        public bool RtlAgc { get; set; }
        public bool TunerAgc { get; set; } = true;
        public int ManualGainTenthsDb { get; set; } = 364;
        public int FrequencyCorrectionPpm { get; set; }

        public long StepHz { get; set; } = 10_000; // 1, 5 or 10 kHz
        public int SquelchPercent { get; set; }
        public int SMeterCalDb { get; set; }
        public int VolumePercent { get; set; } = 80;
        public bool Muted { get; set; }

        public bool ScanSkipsQuiet { get; set; } = true;
    }

    /// <summary>Persists <see cref="CitizenBandSettings"/> under %AppData%\SDRCrew.</summary>
    public class CitizenBandSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "citizenband_settings.json");
        private readonly object _lock = new();
        private CitizenBandSettings? _cached;

        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        };

        public CitizenBandSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try
                {
                    if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<CitizenBandSettings>(File.ReadAllText(_path), Options);
                }
                catch { /* corrupt/old file: fall back to defaults */ }
                return _cached ??= new CitizenBandSettings();
            }
        }

        public void Save(CitizenBandSettings settings)
        {
            lock (_lock)
            {
                _cached = settings;
                try
                {
                    Directory.CreateDirectory(Rtl433SettingsStore.AppDataDir);
                    File.WriteAllText(_path, JsonSerializer.Serialize(settings, Options));
                }
                catch { /* best effort */ }
            }
        }
    }
}
