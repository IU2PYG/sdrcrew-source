using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace SDRCrew.Web.Services
{
    /// <summary>Offline notes about aircraft types, airlines and manufacturers, from the embedded JSON tables
    /// (Services/AircraftData, texts and figures from Wikipedia, CC BY-SA 4.0 - every entry lists its sources).</summary>
    public static class AircraftKnowledge
    {
        public const string Credit = "Wikipedia (CC BY-SA 4.0)";

        private static readonly Lazy<Dictionary<string, JsonElement>> Types = new(() => Load("aircraft_types.json"));
        private static readonly Lazy<Dictionary<string, JsonElement>> Airlines = new(() => Load("airlines.json"));
        private static readonly Lazy<Dictionary<string, JsonElement>> Makers = new(() => Load("manufacturers.json"));

        private static Dictionary<string, JsonElement> Load(string name)
        {
            var d = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var s = typeof(AircraftKnowledge).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.AircraftData." + name);
                if (s == null) return d;
                using var doc = JsonDocument.Parse(s);
                foreach (var p in doc.RootElement.EnumerateObject()) d[p.Name] = p.Value.Clone();
            }
            catch { /* optional data */ }
            return d;
        }

        private static string Text(JsonElement e)
        {
            var code = Loc.Code;
            if (code == "it" && e.TryGetProperty("text_it", out var it)) return it.GetString() ?? "";
            var en = e.TryGetProperty("text_en", out var t) ? t.GetString() ?? "" : "";
            return code == "en" ? en : Loc.Translate(code, en);
        }

        private static string Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        private static double? Num(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        private static bool IsApprox(JsonElement e, string k) => e.TryGetProperty("approx", out var a) && a.ValueKind == JsonValueKind.Array && a.EnumerateArray().Any(x => x.GetString() == k);

        /// <summary>Description and key figures of a type by ICAO type designator (e.g. "A320"); empty if unknown.</summary>
        public static string TypeNotes(string? typeCode)
        {
            if (string.IsNullOrWhiteSpace(typeCode) || !Types.Value.TryGetValue(typeCode.Trim(), out var e)) return "";
            var inv = CultureInfo.InvariantCulture;
            string Ap(string k, string v) => IsApprox(e, k) ? "~" + v : v;
            var f = new List<string>();
            if (Str(e, "entered_service") is { Length: > 0 } es) f.Add(Loc.T("in servizio dal ", "in service since ") + Ap("entered_service", es));
            if (Num(e, "typical_seats") is double seats) f.Add(Ap("typical_seats", seats.ToString("0", inv)) + Loc.T(" posti", " seats"));
            if (Str(e, "engines") is { Length: > 0 } en) f.Add(Loc.T("motori: ", "engines: ") + en);
            if (Num(e, "range_km") is double r) f.Add(Loc.T("autonomia ", "range ") + Ap("range_km", r.ToString("N0", inv)) + " km");
            if (Num(e, "cruise_kmh") is double c) f.Add(Loc.T("crociera ", "cruise ") + Ap("cruise_kmh", c.ToString("N0", inv)) + " km/h");
            if (Num(e, "length_m") is double l) f.Add(Loc.T("lunghezza ", "length ") + Ap("length_m", l.ToString("0.#", inv)) + " m");
            if (Num(e, "wingspan_m") is double w) f.Add(Loc.T("apertura alare ", "wingspan ") + Ap("wingspan_m", w.ToString("0.#", inv)) + " m");
            if (Num(e, "mtow_kg") is double m) f.Add("MTOW " + Ap("mtow_kg", (m / 1000).ToString("0.#", inv)) + " t");
            var t = Text(e);
            return (t + (f.Count > 0 ? "\n" + string.Join("  ·  ", f) : "")).Trim();
        }

        /// <summary>Notes on the maker of a type (by ICAO type designator).</summary>
        public static string MakerNotes(string? typeCode)
        {
            if (string.IsNullOrWhiteSpace(typeCode) || !Types.Value.TryGetValue(typeCode.Trim(), out var e)) return "";
            var name = Str(e, "manufacturer");
            if (name.Length == 0) return "";
            if (!Makers.Value.TryGetValue(name, out var m)) return name;
            var year = Str(m, "founded");
            return $"{name}{(year.Length >= 4 ? " (" + year[..4] + ")" : "")}: {Text(m)}".Trim();
        }

        /// <summary>Notes on an airline by ICAO code (3 letters), or by the callsign whose first three letters are the code.</summary>
        public static string AirlineNotes(string? operatorCode, string? callsign)
        {
            foreach (var key in new[] { operatorCode, Prefix(callsign) })
            {
                if (string.IsNullOrWhiteSpace(key) || !Airlines.Value.TryGetValue(key.Trim(), out var e)) continue;
                var year = Str(e, "founded");
                return $"{Str(e, "name")}{(year.Length >= 4 ? " (" + year[..4] + ")" : "")}: {Text(e)}".Trim();
            }
            return "";
        }

        private static string Prefix(string? callsign)
        {
            var c = (callsign ?? "").Trim();
            return c.Length >= 4 && c.Take(3).All(char.IsLetter) && char.IsDigit(c[3]) ? c[..3].ToUpperInvariant() : "";
        }
    }
}
