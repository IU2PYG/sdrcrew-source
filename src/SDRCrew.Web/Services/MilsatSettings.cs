using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    public class MilsatSettings
    {
        public int DeviceIndex { get; set; }
        public long FrequencyHz { get; set; } = 255_550_000;
        public DemodMode Mode { get; set; } = DemodMode.Nfm;
        public bool OffsetTuning { get; set; }
        public bool RtlAgc { get; set; }
        public bool TunerAgc { get; set; }
        public int ManualGainTenthsDb { get; set; } = 400;
        public int FrequencyCorrectionPpm { get; set; }
        public long StepHz { get; set; } = 5_000;
        public int SquelchPercent { get; set; } = 20;
        public int SMeterCalDb { get; set; }
        public int VolumePercent { get; set; } = 80;
        public bool Muted { get; set; }
        public string GroupId { get; set; } = "reported";
        /// <summary>The band the sweep covers (MHz) and how far above the noise a signal has to stand to be looked at (dB).</summary>
        public double ScanLowMHz { get; set; } = 243;
        public double ScanHighMHz { get; set; } = 270;
        public double ScanThresholdDb { get; set; } = 9;
        /// <summary>Record the audio to a WAV file whenever the squelch opens (and a few seconds after it closes).</summary>
        public bool AutoRecord { get; set; }
        public List<MilsatFavorite> Favorites { get; set; } = new();
        public List<MilsatNote> Notes { get; set; } = new();
    }

    /// <summary>Persists <see cref="MilsatSettings"/> under %AppData%\SDRCrew.</summary>
    public class MilsatSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "milsat_settings.json");
        private readonly object _lock = new();
        private MilsatSettings? _cached;
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

        public MilsatSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<MilsatSettings>(File.ReadAllText(_path), Options); }
                catch { /* corrupt file: defaults */ }
                return _cached ??= new MilsatSettings();
            }
        }

        public void Save(MilsatSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { Directory.CreateDirectory(Rtl433SettingsStore.AppDataDir); File.WriteAllText(_path, JsonSerializer.Serialize(s, Options)); } catch { }
            }
        }
    }
}
