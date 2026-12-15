using System;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Tetra
{
    public class TetraSettings
    {
        public int DeviceIndex { get; set; }
        public long FrequencyHz { get; set; } = 390_900_000;
        public int ManualGainTenthsDb { get; set; } = 400;
        public long ScanLowHz { get; set; } = 380_000_000;
        public long ScanHighHz { get; set; } = 400_000_000;
        public int PpmError { get; set; }
        public bool RecordCalls { get; set; }
        public int RecordFormat { get; set; }      // 0 WAV, 1 MP3, 2 FLAC
        public bool LogActivity { get; set; }
    }

    /// <summary>Persists <see cref="TetraSettings"/> under %AppData%\SDRCrew.</summary>
    public class TetraSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "tetra_settings.json");
        private readonly object _lock = new();
        private TetraSettings? _cached;
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        public TetraSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<TetraSettings>(File.ReadAllText(_path), Options); }
                catch { /* corrupt file: defaults */ }
                _cached ??= new TetraSettings();
                // No saved file yet, or one from before PpmError existed (System.Text.Json leaves a missing
                // property at its type default, 0): start from the dongle calibration the SDR tab already has.
                // There is no separate ppm control on the TETRA tab itself, so 0 can only mean "never set".
                if (_cached.PpmError == 0) _cached.PpmError = DongleDefaults.FromSpectrum().PpmError;
                return _cached;
            }
        }

        public void Save(TetraSettings settings)
        {
            lock (_lock)
            {
                _cached = settings;
                try { Directory.CreateDirectory(Path.GetDirectoryName(_path)!); File.WriteAllText(_path, JsonSerializer.Serialize(settings, Options)); }
                catch { /* best effort */ }
            }
        }
    }
}
