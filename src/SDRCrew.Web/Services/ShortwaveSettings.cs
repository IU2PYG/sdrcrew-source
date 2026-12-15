using System;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    /// <summary>A starred broadcast: remembered by name and frequency, so it can be tuned from the list whatever the schedule says.</summary>
    public class ShortwaveFavorite
    {
        public string Name { get; set; } = "";
        public long FrequencyHz { get; set; }
    }

    public class ShortwaveSettings
    {
        public int DeviceIndex { get; set; }
        public long FrequencyHz { get; set; } = 9_410_000; // BBC World Service, 31m band: usually something is on
        public DemodMode Mode { get; set; } = DemodMode.Am;

        // Source (tuner) settings - mirrors SpectrumSettings. DirectSamplingMode defaults to I-ADC: unlike the SDR
        // tab (general purpose, defaults to the tuner), shortwave broadcast (2.3-26.1 MHz) is below most RTL-SDR
        // tuners' lower limit (~24-28.8 MHz), so direct sampling is what actually receives anything here without
        // an upconverter.
        public int DirectSamplingMode { get; set; } = 1;
        /// <summary>0 = 2.048 MS/s (default), 1 = 1.024 MS/s (less USB traffic and CPU, narrower view).</summary>
        public int SampleRateIndex { get; set; }
        public bool OffsetTuning { get; set; }
        public bool RtlAgc { get; set; }
        public bool TunerAgc { get; set; } = true;
        public int ManualGainTenthsDb { get; set; } = 364;
        public int FrequencyCorrectionPpm { get; set; }

        public long StepHz { get; set; } = 5_000;
        public int SquelchPercent { get; set; }
        public int SMeterCalDb { get; set; }
        public int VolumePercent { get; set; } = 80;
        public bool Muted { get; set; }

        // Station search (Views/Shortwave/ShortwaveViewModel.cs)
        public string SearchStation { get; set; } = "";
        public string SearchLanguage { get; set; } = "";
        public bool OnAirNowOnly { get; set; } = true;
        /// <summary>Receiver bandwidth in Hz set from the passband view; 0 = the mode's default.</summary>
        public int BandwidthHz { get; set; }
        public System.Collections.Generic.List<ShortwaveFavorite> Favorites { get; set; } = new();
    }

    /// <summary>Persists <see cref="ShortwaveSettings"/> under %AppData%\SDRCrew.</summary>
    public class ShortwaveSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "shortwave_settings.json");
        private readonly object _lock = new();
        private ShortwaveSettings? _cached;

        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        };

        public ShortwaveSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try
                {
                    if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<ShortwaveSettings>(File.ReadAllText(_path), Options);
                }
                catch { /* corrupt/old file: fall back to defaults */ }
                return _cached ??= new ShortwaveSettings();
            }
        }

        public void Save(ShortwaveSettings settings)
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
