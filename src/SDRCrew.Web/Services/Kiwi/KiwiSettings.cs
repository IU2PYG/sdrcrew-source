using System;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Kiwi
{
    public class KiwiSettings
    {
        public string Address { get; set; } = "";          // host[:port] of the last receiver
        public double FrequencyKHz { get; set; } = 14_074;
        public string Mode { get; set; } = "usb";
        public int Zoom { get; set; } = 7;
        public int VolumePercent { get; set; } = 80;
        public bool Muted { get; set; }
        public string Search { get; set; } = "";
        public bool OnlyFreeSlots { get; set; } = true;
        public double StepKHz { get; set; } = 1;
        /// <summary>Passwords of the receivers that asked for one, by address, encrypted with the Windows account (see SecretStore).</summary>
        public System.Collections.Generic.Dictionary<string, string> SavedPasswords { get; set; } = new();

        private static string Key(string address) => address.Trim().ToLowerInvariant();

        public string? PasswordFor(string address) =>
            string.IsNullOrWhiteSpace(address) || !SavedPasswords.TryGetValue(Key(address), out var p) ? null : SDRCrew.Web.Services.SecretStore.Unprotect(p);

        public void RememberPassword(string address, string password)
        {
            if (string.IsNullOrWhiteSpace(address) || string.IsNullOrEmpty(password)) return;
            if (SDRCrew.Web.Services.SecretStore.Protect(password) is { } enc) SavedPasswords[Key(address)] = enc;
        }
    }

    /// <summary>Persists <see cref="KiwiSettings"/> under %AppData%\SDRCrew (receiver passwords are stored encrypted with the Windows account).</summary>
    public class KiwiSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "kiwi_settings.json");
        private readonly object _lock = new();
        private KiwiSettings? _cached;
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        public KiwiSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<KiwiSettings>(File.ReadAllText(_path), Options); }
                catch { /* corrupt file: defaults */ }
                return _cached ??= new KiwiSettings();
            }
        }

        public void Save(KiwiSettings settings)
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
