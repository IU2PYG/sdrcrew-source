using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SDRCrew.Web.Services.Rtl433
{
    /// <summary>
    /// In-memory registry of all devices seen since the app started, plus a small persisted metadata
    /// file (custom name/location per device) that survives restarts. Readings themselves are not
    /// persisted: the history chart only covers time the app was actually listening.
    /// </summary>
    public class Rtl433DeviceStore
    {
        private const int MaxRecentReadingsPerDevice = 200;
        private const int MaxHistoryPointsPerDevice = 4000;

        private readonly object _lock = new();
        private readonly Dictionary<string, Rtl433DeviceState> _devices = new();
        private readonly string _metadataPath = Path.Combine(Rtl433SettingsStore.AppDataDir, "rtl433_devices_meta.json");

        public Rtl433DeviceState AddReading(Rtl433Reading reading)
        {
            lock (_lock)
            {
                var now = reading.ReceivedAt;
                if (!_devices.TryGetValue(reading.DeviceKey, out var state))
                {
                    state = new Rtl433DeviceState(reading.DeviceKey, reading.Model ?? Loc.T("(sconosciuto)", "(unknown)"), reading.IdText, reading.ChannelText)
                    {
                        FirstSeen = now,
                    };
                    ApplyStoredMetadata(state);
                    _devices[reading.DeviceKey] = state;
                }

                state.LastReading = reading;
                state.LastSeen = now;
                state.ReadingCount++;

                state.RecentReadings.Add(reading);
                if (state.RecentReadings.Count > MaxRecentReadingsPerDevice) state.RecentReadings.RemoveAt(0);

                if (reading.TemperatureC.HasValue || reading.Humidity.HasValue || reading.RainMm.HasValue || reading.Rssi.HasValue)
                {
                    state.History.Add(new HistoryPoint
                    {
                        Time = now,
                        TemperatureC = reading.TemperatureC,
                        Humidity = reading.Humidity,
                        RainMm = reading.RainMm,
                        Rssi = reading.Rssi,
                    });
                    if (state.History.Count > MaxHistoryPointsPerDevice) state.History.RemoveAt(0);
                }

                return state;
            }
        }

        public IReadOnlyList<Rtl433DeviceState> GetAll()
        {
            lock (_lock) { return _devices.Values.OrderByDescending(d => d.LastSeen).ToList(); }
        }

        public Rtl433DeviceState? Get(string deviceKey)
        {
            lock (_lock) { return _devices.TryGetValue(deviceKey, out var s) ? s : null; }
        }

        /// <summary>Consistent snapshot of the collections a view needs to draw one device, taken under
        /// the store lock (readings arrive on another thread and mutate these lists).</summary>
        public (List<Rtl433Reading> Recent, List<HistoryPoint> History) Snapshot(Rtl433DeviceState state)
        {
            lock (_lock) { return (state.RecentReadings.ToList(), state.History.ToList()); }
        }

        public void Clear()
        {
            lock (_lock) { _devices.Clear(); }
        }

        public bool SetMetadata(string deviceKey, string? name, string? location)
        {
            lock (_lock)
            {
                if (!_devices.TryGetValue(deviceKey, out var state)) return false;
                state.CustomName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
                state.Location = string.IsNullOrWhiteSpace(location) ? null : location.Trim();
                SaveMetadata();
                return true;
            }
        }

        private class StoredMetadata
        {
            public string? CustomName { get; set; }
            public string? Location { get; set; }
        }

        private Dictionary<string, StoredMetadata> LoadMetadataFile()
        {
            if (!File.Exists(_metadataPath)) return new();
            try { return JsonSerializer.Deserialize<Dictionary<string, StoredMetadata>>(File.ReadAllText(_metadataPath)) ?? new(); }
            catch { return new(); }
        }

        private void ApplyStoredMetadata(Rtl433DeviceState state)
        {
            if (LoadMetadataFile().TryGetValue(state.DeviceKey, out var meta))
            {
                state.CustomName = meta.CustomName;
                state.Location = meta.Location;
            }
        }

        private void SaveMetadata()
        {
            var all = LoadMetadataFile();
            foreach (var state in _devices.Values)
            {
                if (state.CustomName == null && state.Location == null) all.Remove(state.DeviceKey);
                else all[state.DeviceKey] = new StoredMetadata { CustomName = state.CustomName, Location = state.Location };
            }
            File.WriteAllText(_metadataPath, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
