using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    public class DabSettings
    {
        public int DeviceIndex { get; set; }
        public string ChannelLabel { get; set; } = "12A";
        public int SeedPpmCorrection { get; set; }   // crystal correction: no honest default for a dongle we've never seen, starts at 0; the channel scan calibrates this automatically once it locks a real ensemble (see DabChannelScanner)
        // Gain defaults match the hardcoded value DabEngine used before this was a user-facing
        // setting (see DabEngine.ReadLoop): manual 49.6dB, proven to work well across the dongles
        // tested so far. The "Prima sintonizzazione" scan always uses its own DabEngine instance
        // with these same defaults, unaffected by whatever the user sets here for live listening.
        public bool GainAuto { get; set; }
        public int GainTenthsDb { get; set; } = 496;
        public bool RtlAgc { get; set; }
        // Keyed "{ChannelLabel}|{SId}" (hex), one entry per station starred as a favourite; favourites
        // always sort first in the saved station list regardless of the chosen sort order.
        public List<string> FavoriteStations { get; set; } = new();
        public int VolumePercent { get; set; } = 80;
        public bool Muted { get; set; }
        // "AUTO" resolves via GeoLocationService (IP, falling back to the OS region) each time
        // Calibrate runs; any ISO 3166-1 alpha-2 code is an explicit user override that skips detection.
        // Scan: a multiplex whose FIC decodes less often than this (percent) is dropped as not listenable.
        public int MinListenablePercent { get; set; } = 65;
        /// <summary>0 = saved before the default threshold went from 60 to 65.</summary>
        public int Version { get; set; }
        public string CalibrateCountry { get; set; } = "AUTO";
    }

    /// <summary>Persists <see cref="DabSettings"/> under %AppData%\SDRCrew.</summary>
    public class DabSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "dab_settings.json");
        private readonly object _lock = new();
        private DabSettings? _cached;

        public DabSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<DabSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                _cached ??= new DabSettings();
                if (_cached.Version < 1)
                {
                    if (_cached.MinListenablePercent == 60) _cached.MinListenablePercent = 65;
                    _cached.Version = 1;
                }
                return _cached;
            }
        }

        public void Save(DabSettings settings)
        {
            lock (_lock)
            {
                _cached = settings;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }
}
