using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SDRCrew.Web.Models.Dab;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Dab
{
    /// <summary>One DAB ensemble (multiplex) heard on a Band III channel, with the stations it carries.</summary>
    public sealed class CatalogEnsemble
    {
        public string ChannelLabel { get; set; } = "";
        public long FrequencyHz { get; set; }
        public string? EnsembleLabel { get; set; }
        public int EnsembleId { get; set; }
        public int FibsOk { get; set; }
        /// <summary>Share of service-information blocks received correctly when the station list was made (0 = not measured).</summary>
        public int FibPercent { get; set; }
        /// <summary>Tune the dongle this far from the channel centre to decode it (a strong neighbour hides it otherwise); 0 = on the channel.</summary>
        public int TuneOffsetHz { get; set; }
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
        public List<DabServiceRow> Services { get; set; } = new();
    }

    /// <summary>
    /// The station list the DAB tab shows, kept across restarts in %AppData%\SDRCrew\dab_stations.json
    /// (the old scan results lived next to the exe, which an update replaces, and held no stations at all).
    /// Filled by "Prima sintonizzazione" (DabChannelScanner) and kept fresh by whatever ensemble the user tunes.
    /// </summary>
    public sealed class DabStationCatalog
    {
        private static readonly string FilePath = Path.Combine(Rtl433SettingsStore.AppDataDir, "dab_stations.json");

        private readonly object _lock = new();
        private readonly Dictionary<string, CatalogEnsemble> _byChannel;

        /// <summary>Raised (on whatever thread changed the catalog) after every modification.</summary>
        public event Action? Changed;

        public DabStationCatalog() => _byChannel = Load();

        private static Dictionary<string, CatalogEnsemble> Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new();
                var list = JsonSerializer.Deserialize<List<CatalogEnsemble>>(File.ReadAllText(FilePath)) ?? new();
                return list.Where(e => !string.IsNullOrEmpty(e.ChannelLabel)).GroupBy(e => e.ChannelLabel).ToDictionary(g => g.Key, g => g.Last());
            }
            catch { return new(); } // corrupt cache: start empty, the next tuning refills it
        }

        private void Persist()
        {
            List<CatalogEnsemble> ordered;
            lock (_lock) ordered = OrderedUnlocked();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(ordered, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* best-effort cache */ }
        }

        // Band III frequency order, like the old scan table.
        private List<CatalogEnsemble> OrderedUnlocked() =>
            DabChannelTable.BandIII.Where(c => _byChannel.ContainsKey(c.Label)).Select(c => _byChannel[c.Label]).ToList();

        /// <summary>The tuning offset that worked for this channel when it was last heard (0 when none is known).</summary>
        public int TuneOffsetFor(string channelLabel)
        {
            lock (_lock) { return _byChannel.TryGetValue(channelLabel, out var e) ? e.TuneOffsetHz : 0; }
        }

        public IReadOnlyList<CatalogEnsemble> GetAll()
        {
            lock (_lock) return OrderedUnlocked();
        }

        public int ServiceCount
        {
            get { lock (_lock) return _byChannel.Values.Sum(e => e.Services.Count); }
        }

        public bool IsEmpty
        {
            get { lock (_lock) return _byChannel.Count == 0; }
        }

        /// <summary>
        /// Stores one ensemble as read by the sweep. A reading that is SMALLER than what is already saved for that channel is
        /// taken to be partial (a FIC that had not delivered every label yet - seen live: 15 of 19 stations) and is merged into
        /// the saved list instead of replacing it; a reading at least as large replaces it.
        /// </summary>
        public void Upsert(CatalogEnsemble ensemble)
        {
            lock (_lock)
            {
                if (_byChannel.TryGetValue(ensemble.ChannelLabel, out var existing) && existing.Services.Count > ensemble.Services.Count)
                {
                    foreach (var s in ensemble.Services)
                    {
                        var i = existing.Services.FindIndex(x => x.SId == s.SId);
                        if (i < 0) existing.Services.Add(s); else existing.Services[i] = s;
                    }
                    existing.EnsembleLabel = ensemble.EnsembleLabel ?? existing.EnsembleLabel;
                    if (ensemble.EnsembleId != 0) existing.EnsembleId = ensemble.EnsembleId;
                    existing.FibsOk = Math.Max(existing.FibsOk, ensemble.FibsOk);
                    existing.TuneOffsetHz = ensemble.TuneOffsetHz;
                    existing.UpdatedUtc = DateTime.UtcNow;
                }
                else _byChannel[ensemble.ChannelLabel] = ensemble;
            }
            Persist();
            Changed?.Invoke();
        }

        public void SetQuality(string channelLabel, int fibPercent)
        {
            lock (_lock)
            {
                if (!_byChannel.TryGetValue(channelLabel, out var e) || e.FibPercent == fibPercent) return;
                e.FibPercent = fibPercent;
            }
            Persist();
            Changed?.Invoke();
        }

        /// <summary>
        /// Merges what a live session currently sees on <paramref name="channelLabel"/>: services are added or relabelled
        /// but never dropped (a partial FIC must not shrink a good list). Returns true when the stored data changed.
        /// </summary>
        public bool MergeLive(string channelLabel, long frequencyHz, string? ensembleLabel, int ensembleId, IReadOnlyList<DabServiceRow> services)
        {
            if (string.IsNullOrEmpty(channelLabel) || services.Count == 0) return false;
            var changed = false;
            lock (_lock)
            {
                if (!_byChannel.TryGetValue(channelLabel, out var e))
                {
                    e = new CatalogEnsemble { ChannelLabel = channelLabel, FrequencyHz = frequencyHz };
                    _byChannel[channelLabel] = e;
                    changed = true;
                }
                if (!string.IsNullOrEmpty(ensembleLabel) && e.EnsembleLabel != ensembleLabel) { e.EnsembleLabel = ensembleLabel; changed = true; }
                if (ensembleId != 0 && e.EnsembleId != ensembleId) { e.EnsembleId = ensembleId; changed = true; }
                foreach (var s in services)
                {
                    var i = e.Services.FindIndex(x => x.SId == s.SId);
                    if (i < 0) { e.Services.Add(s); changed = true; }
                    else if (e.Services[i] != s) { e.Services[i] = s; changed = true; }
                }
                if (changed) e.UpdatedUtc = DateTime.UtcNow;
            }
            if (changed) { Persist(); Changed?.Invoke(); }
            return changed;
        }

        /// <summary>After a complete sweep: drops ensembles on channels where nothing was heard this time.</summary>
        public void RemoveExcept(IReadOnlyCollection<string> channelLabelsToKeep)
        {
            bool removed;
            lock (_lock)
            {
                var gone = _byChannel.Keys.Where(k => !channelLabelsToKeep.Contains(k)).ToList();
                foreach (var k in gone) _byChannel.Remove(k);
                removed = gone.Count > 0;
            }
            if (removed) { Persist(); Changed?.Invoke(); }
        }

        public void Clear()
        {
            lock (_lock) _byChannel.Clear();
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { /* best effort */ }
            Changed?.Invoke();
        }
    }
}
