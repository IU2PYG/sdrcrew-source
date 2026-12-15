using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Ais
{
    /// <summary>Where a fixed station (an AIS base station, which is usually a coast station too) is.</summary>
    public sealed class FixedStation
    {
        public double Lat { get; set; }
        public double Lon { get; set; }
        public string? Name { get; set; }
        public DateTime LastSeen { get; set; }
    }

    /// <summary>
    /// The fixed stations heard on AIS (base stations, message 4), by MMSI, kept in AppData. A coast station answers on DSC with the same
    /// MMSI it uses on AIS, so a DSC call to or from "00MID..." can be put on the map once its AIS base station has been heard. Only fixed
    /// stations are kept: ship positions are never saved.
    /// </summary>
    public sealed class CoastStationDb
    {
        public static CoastStationDb Shared { get; } = new();

        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "coast_stations.json");
        private readonly object _lock = new();
        private Dictionary<int, FixedStation>? _stations;
        private bool _dirty;
        private DateTime _lastSave = DateTime.UtcNow;

        public event Action? Changed;

        private Dictionary<int, FixedStation> Stations()
        {
            if (_stations != null) return _stations;
            try { if (File.Exists(_path)) _stations = JsonSerializer.Deserialize<Dictionary<int, FixedStation>>(File.ReadAllText(_path)); }
            catch { /* damaged file: start again */ }
            _stations ??= new Dictionary<int, FixedStation>();
            ImportList(_stations);
            return _stations;
        }

        /// <summary>The user's own list of coast stations (the official lists are not free to download): <c>coast_stations_list.csv</c> in the data folder.</summary>
        public static string ListPath => Path.Combine(Rtl433SettingsStore.AppDataDir, "coast_stations_list.csv");

        // One station per line: MMSI;name;latitude;longitude  or  MMSI;name;UN/LOCODE (the position of that port, from the places archive).
        // Separator ';' or ','; decimal point or comma; lines starting with '#' are comments. A position heard on AIS later replaces it.
        private static void ImportList(Dictionary<int, FixedStation> into)
        {
            try
            {
                if (!File.Exists(ListPath)) return;
                foreach (var raw in File.ReadLines(ListPath))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    var f = line.Split(line.Contains(';') ? ';' : ',', StringSplitOptions.TrimEntries);
                    if (f.Length < 3 || !int.TryParse(f[0], out var mmsi) || mmsi <= 0) continue;
                    double lat, lon;
                    if (f.Length >= 4 && double.TryParse(f[2].Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out lat)
                        && double.TryParse(f[3].Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out lon)) { }
                    else if (Places.PlaceDb.ByCode(f[2]) is { } place) { lat = place.Lat; lon = place.Lon; }
                    else continue;
                    if (!into.ContainsKey(mmsi)) into[mmsi] = new FixedStation { Lat = lat, Lon = lon, Name = f[1], LastSeen = DateTime.MinValue };
                }
            }
            catch { /* a bad list must not stop the program */ }
        }

        public int Count { get { lock (_lock) return Stations().Count; } }

        public void Update(int mmsi, double lat, double lon, string? name = null)
        {
            if (mmsi <= 0 || Math.Abs(lat) > 90 || Math.Abs(lon) > 180) return;
            bool changed;
            lock (_lock)
            {
                var st = Stations();
                if (!st.TryGetValue(mmsi, out var s)) { st[mmsi] = s = new FixedStation(); changed = true; }
                else changed = Math.Abs(s.Lat - lat) > 1e-4 || Math.Abs(s.Lon - lon) > 1e-4;
                s.Lat = lat; s.Lon = lon; s.LastSeen = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(name)) s.Name = name;
                if (changed) _dirty = true;
                if (_dirty && DateTime.UtcNow - _lastSave > TimeSpan.FromMinutes(1)) Save();
            }
            if (changed) Changed?.Invoke();
        }

        public FixedStation? Get(int mmsi) { lock (_lock) return Stations().TryGetValue(mmsi, out var s) ? s : null; }

        /// <summary>Looks a DSC address ("002470001") up.</summary>
        public FixedStation? Get(string dscMmsi) => int.TryParse(dscMmsi, out var n) ? Get(n) : null;

        public void Save()
        {
            lock (_lock)
            {
                if (_stations == null) return;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(_stations)); _dirty = false; _lastSave = DateTime.UtcNow; } catch { /* best effort */ }
            }
        }
    }
}
