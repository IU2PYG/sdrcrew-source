using System;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    public class RadioSettings
    {
        public int DeviceIndex { get; set; }
        public long FrequencyHz { get; set; } = 100_000_000;
        public DemodMode Mode { get; set; } = DemodMode.Wfm;

        // VFO memory slots (A/B), as in a hardware transceiver.
        public long SlotAHz { get; set; } = 100_000_000;
        public long SlotBHz { get; set; } = 100_000_000;
        public string ActiveSlot { get; set; } = "A";

        // Source (tuner) settings.
        public int DirectSamplingMode { get; set; }
        public bool OffsetTuning { get; set; }
        public bool RtlAgc { get; set; }
        public bool TunerAgc { get; set; } = true;
        public int ManualGainTenthsDb { get; set; } = 364;
        public int FrequencyCorrectionPpm { get; set; }

        // Audio.
        public int VolumePercent { get; set; } = 80;
        public bool Muted { get; set; }
    }

    /// <summary>Persists <see cref="RadioSettings"/> under %AppData%\SDRCrew.</summary>
    public class RadioSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "radio_settings.json");
        private readonly object _lock = new();
        private RadioSettings? _cached;

        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        };

        public RadioSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try
                {
                    if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<RadioSettings>(File.ReadAllText(_path), Options);
                }
                catch { /* corrupt file - defaults */ }
                return _cached ??= new RadioSettings();
            }
        }

        public void Save(RadioSettings settings)
        {
            lock (_lock)
            {
                _cached = settings;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(settings, Options)); } catch { /* best effort */ }
            }
        }
    }
}
