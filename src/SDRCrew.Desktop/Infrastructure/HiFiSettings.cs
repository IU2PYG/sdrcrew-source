using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    public class HiFiSettings
    {
        // Empty = AudioRecorder.DefaultRecordingsFolder (Music\SDRCrew).
        public string RecordingsFolder { get; set; } = "";
    }

    /// <summary>Persists <see cref="HiFiSettings"/> under %AppData%\SDRCrew.</summary>
    public class HiFiSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "hifi_settings.json");
        private readonly object _lock = new();
        private HiFiSettings? _cached;
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        public HiFiSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<HiFiSettings>(File.ReadAllText(_path), Options); }
                catch { /* corrupt file: defaults */ }
                return _cached ??= new HiFiSettings();
            }
        }

        public void Save(HiFiSettings settings)
        {
            lock (_lock)
            {
                _cached = settings;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    File.WriteAllText(_path, JsonSerializer.Serialize(settings, Options));
                }
                catch { /* best effort */ }
            }
        }
    }
}
