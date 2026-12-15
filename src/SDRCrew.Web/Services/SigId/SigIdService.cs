using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>The signal database loaded once for the whole program, and a search that needs no window (automatic identification).</summary>
    public static class SigIdService
    {
        private static SigIdDatabase? _db;
        private static bool _tried;
        private static readonly object Lock = new();

        public static SigIdDatabase? Database
        {
            get
            {
                lock (Lock)
                {
                    if (_tried) return _db;
                    _tried = true;
                    try { var f = SigIdDatabase.InstalledFolder(); if (f != null) _db = SigIdDatabase.Load(f); } catch { _db = null; }
                    return _db;
                }
            }
        }

        /// <summary>Forget the loaded database (after a new download).</summary>
        public static void Reload() { lock (Lock) { _tried = false; _db = null; } }

        /// <summary>The best <paramref name="count"/> candidates for a measured signal, or an empty list when there is no database or nothing matches.
        /// Same two steps as the "Identifica" button: with the measured bandwidth first, then on the frequency alone.</summary>
        public static List<SigIdHit> Identify(long frequencyHz, SignalMeasurement m, int count = 3)
        {
            var db = Database;
            if (db == null) return new();
            var tol = Math.Min(Math.Max(m.Bandwidth99Hz / 2, 1000), 25_000);
            var q = new SigIdQuery { FrequencyHz = frequencyHz, FrequencyToleranceHz = tol, BandwidthHz = m.Bandwidth99Hz, Traits = m.Traits, Guesses = SignalClassifier.Shared?.Classify(m), Measurement = m };
            var hits = SigIdSearch.Run(db, q);
            if (hits.Count == 0 && q.BandwidthHz > 0) { q.BandwidthHz = 0; hits = SigIdSearch.Run(db, q); }
            return hits.Take(count).ToList();
        }
    }
}
