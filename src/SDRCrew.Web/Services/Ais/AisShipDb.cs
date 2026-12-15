using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Ais
{
    /// <summary>What is known about one ship from the static AIS messages (types 5, 19, 24), kept between sessions.</summary>
    public sealed class AisShipRecord
    {
        public string? Name { get; set; }
        public string? CallSign { get; set; }
        public int? ShipType { get; set; }
        public int? Imo { get; set; }
        public int? Length { get; set; }
        public int? Beam { get; set; }
        public string? Destination { get; set; }
        public DateTime LastSeen { get; set; }
    }

    /// <summary>
    /// The ships heard so far, by MMSI, saved in AppData. A position report carries no name (the static data comes every six
    /// minutes), so a ship heard again, even days later, shows its name and details at once.
    /// </summary>
    public sealed class AisShipDb
    {
        private const int MaxShips = 20000;
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "ais_ships.json");
        private readonly object _lock = new();
        private Dictionary<int, AisShipRecord>? _ships;
        private bool _dirty;
        private DateTime _lastSave = DateTime.UtcNow;

        private Dictionary<int, AisShipRecord> Ships()
        {
            if (_ships != null) return _ships;
            try { if (File.Exists(_path)) _ships = JsonSerializer.Deserialize<Dictionary<int, AisShipRecord>>(File.ReadAllText(_path)); }
            catch { /* corrupt file: start again */ }
            return _ships ??= new Dictionary<int, AisShipRecord>();
        }

        public int Count { get { lock (_lock) return Ships().Count; } }

        public AisShipRecord? Find(int mmsi)
        {
            lock (_lock) return Ships().TryGetValue(mmsi, out var r) ? r : null;
        }

        /// <summary>Remembers the static data of a vessel (only what it actually has).</summary>
        public void Learn(AisVessel v)
        {
            if (v.Mmsi == 0) return;
            if (string.IsNullOrWhiteSpace(v.Name) && string.IsNullOrWhiteSpace(v.CallSign) && v.ShipType == null) return;
            lock (_lock)
            {
                var ships = Ships();
                if (!ships.TryGetValue(v.Mmsi, out var r)) ships[v.Mmsi] = r = new AisShipRecord();
                if (!string.IsNullOrWhiteSpace(v.Name)) r.Name = v.Name;
                if (!string.IsNullOrWhiteSpace(v.CallSign)) r.CallSign = v.CallSign;
                if (v.ShipType is > 0) r.ShipType = v.ShipType;
                if (v.Imo is > 0) r.Imo = v.Imo;
                if (v.Length is > 0) r.Length = v.Length;
                if (v.Beam is > 0) r.Beam = v.Beam;
                if (!string.IsNullOrWhiteSpace(v.Destination)) r.Destination = v.Destination;
                r.LastSeen = DateTime.UtcNow;
                _dirty = true;
                if (ships.Count > MaxShips)
                    foreach (var k in ships.OrderBy(kv => kv.Value.LastSeen).Take(ships.Count - MaxShips + 500).Select(kv => kv.Key).ToList()) ships.Remove(k);
            }
        }

        /// <summary>Writes the file if something changed (at most once a minute, unless forced).</summary>
        public void SaveIfDue(bool force = false)
        {
            lock (_lock)
            {
                if (!_dirty || _ships == null) return;
                if (!force && DateTime.UtcNow - _lastSave < TimeSpan.FromSeconds(60)) return;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(_ships)); _dirty = false; _lastSave = DateTime.UtcNow; } catch { }
            }
        }
    }
}
