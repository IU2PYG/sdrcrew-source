using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services
{
    // Best-effort DXCC country lookup for a callsign, used to show a "Paese" column next to Digitale
    // decodes (FT8/FT4/FT2/JT65/MSK144 - see DigitalModeEngine). Data comes from AD1C's cty.dat/cty.csv
    // (Jim Reisert, country-files.com), whose own copyright page (country-files.com/copyright) is an
    // MIT-style grant: "free of charge... to use, copy, modify, merge, publish, distribute, sublicense,
    // and/or sell copies... subject to including this notice" - the same kind of explicit redistribution
    // permission that made EiBi (see ShortwaveSchedule.cs) and RadioID.net (see DmrUserDirectory.cs) fine
    // to vendor. cty.csv (CTY-3631, 2026-09-15) was flattened once, offline, into data/cty_prefixes.csv:
    // one "Key,Country" row per alias token in the original file, with cty.csv's own annotations resolved
    // away (a leading "=" kept to mark an exact full-callsign override rather than a prefix; trailing
    // "(nn)"/"[nn]" CQ/ITU-zone overrides stripped, since only the country matters here). Refresh by
    // downloading a newer cty-*.zip's cty.csv from country-files.com and re-running that same flattening
    // (see git history of this file for the exact one-off script, not worth keeping as a build step for
    // something that changes a few times a year).
    //
    // This is deliberately NOT full DXCC adjudication (no lat/lon, no CQ/ITU zone, no "as of this date"
    // entity-change history) - just "which country does this callsign most likely belong to", good enough
    // for a decode table, not for contest logging.
    public static class CallsignCountry
    {
        private static readonly Dictionary<string, string> ExactCalls = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> Prefixes = new(StringComparer.Ordinal);
        private static readonly Lazy<bool> Loaded = new(Load);

        private static bool Load()
        {
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, "data", "cty_prefixes.csv");
                if (!File.Exists(path)) return false;

                foreach (var line in File.ReadLines(path))
                {
                    if (line.Length == 0) continue;
                    var comma = line.IndexOf(',');
                    if (comma < 0) continue;
                    var key = line[..comma];
                    var country = line[(comma + 1)..];
                    if (key.Length == 0 || country.Length == 0) continue;

                    if (key[0] == '=') ExactCalls[key[1..]] = country;
                    else Prefixes[key] = country;
                }
                return true;
            }
            catch { return false; } // best effort - the "Paese" column just stays empty
        }

        // Returns the country name, or null if the table isn't loaded or no prefix matches.
        public static string? Lookup(string callsign)
        {
            var english = LookupEnglish(callsign);
            return english == null ? null : Loc.Country(english);
        }

        private static readonly Lazy<Dictionary<string, (int Cq, string Continent)>> Zones = new(LoadZones);

        private static Dictionary<string, (int, string)> LoadZones()
        {
            var map = new Dictionary<string, (int, string)>(StringComparer.Ordinal);
            try
            {
                foreach (var line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "data", "cty_zones.csv")))
                {
                    var f = line.Split(',');
                    if (f.Length == 3 && int.TryParse(f[1], out var cq)) map[f[0]] = (cq, f[2]);
                }
            }
            catch { /* best effort: with no table no zone is known */ }
            return map;
        }

        /// <summary>CQ zone and continent (EU, AS, AF, NA, SA, OC) of a call sign, or null when no prefix matches.</summary>
        public static (int Cq, string Continent)? Zone(string callsign)
        {
            var call = (callsign ?? "").Trim().ToUpperInvariant();
            var map = Zones.Value;
            if (map.TryGetValue("=" + call, out var exact)) return exact;
            var slash = call.IndexOf('/');
            var baseCall = slash >= 0 ? call[..slash] : call;
            for (var len = baseCall.Length; len >= 1; len--)
                if (map.TryGetValue(baseCall[..len], out var z)) return z;
            return null;
        }

        public static string? LookupEnglish(string callsign)
        {
            if (string.IsNullOrWhiteSpace(callsign)) return null;
            if (!Loaded.Value) return null;

            var call = callsign.Trim().ToUpperInvariant();

            if (ExactCalls.TryGetValue(call, out var exact)) return exact;

            // Portable suffixes (/P, /MM, /QRP, a numeral call-area digit, ...) don't change the DXCC
            // entity for the vast majority of cases - match on the portion before the first "/".
            var slash = call.IndexOf('/');
            var baseCall = slash >= 0 ? call[..slash] : call;
            if (baseCall.Length == 0) return null;

            if (ExactCalls.TryGetValue(baseCall, out exact)) return exact;

            // Longest-prefix match: try the whole base call, then progressively shorter leading
            // substrings, so e.g. "IU2PYG" matches "IU2" (if that specific sub-prefix exists) before
            // falling back to plain "I".
            for (var len = baseCall.Length; len >= 1; len--)
            {
                if (Prefixes.TryGetValue(baseCall[..len], out var country)) return country;
            }
            return null;
        }
    }
}
