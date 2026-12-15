using System;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>Finds a latitude/longitude written inside an ACARS text or inside a decoded VDL2 frame (ADS-C, CPDLC).</summary>
    public static class AirPositions
    {
        // N44512E012301 = N 44°51.2', E 012°30.1' (degrees, minutes, tenths of a minute); also "POSN44512E012301"
        private static readonly Regex Compact = new(@"(?<!\d)([NS])(\d{2})(\d{2})(\d)\s?([EW])(\d{3})(\d{2})(\d)(?!\d)", RegexOptions.Compiled);
        // N4451.2E01230.1 (degrees, decimal minutes)
        private static readonly Regex DegMin = new(@"(?<!\d)([NS])\s?(\d{2})(\d{2}\.\d{1,3})\s?([EW])\s?(\d{3})(\d{2}\.\d{1,3})(?!\d)", RegexOptions.Compiled);
        // N 44.852 E 012.502 (decimal degrees)
        private static readonly Regex Decimal = new(@"(?<!\d)([NS])\s?(\d{1,2}\.\d{2,6})\s?([EW])\s?(\d{1,3}\.\d{2,6})(?!\d)", RegexOptions.Compiled);

        private static double Num(string s) => double.Parse(s, CultureInfo.InvariantCulture);

        private static bool Valid(double lat, double lon) =>
            Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 && !(lat == 0 && lon == 0);

        /// <summary>The first position written in an ACARS text, if any.</summary>
        public static bool TryFromText(string? text, out double lat, out double lon)
        {
            lat = lon = 0;
            if (string.IsNullOrEmpty(text)) return false;

            foreach (Match m in Compact.Matches(text))
            {
                var laMin = Num(m.Groups[3].Value) + Num(m.Groups[4].Value) / 10.0;
                var loMin = Num(m.Groups[7].Value) + Num(m.Groups[8].Value) / 10.0;
                if (laMin >= 60 || loMin >= 60) continue;
                var la = Num(m.Groups[2].Value) + laMin / 60.0;
                var lo = Num(m.Groups[6].Value) + loMin / 60.0;
                if (m.Groups[1].Value == "S") la = -la;
                if (m.Groups[5].Value == "W") lo = -lo;
                if (!Valid(la, lo)) continue;
                lat = la; lon = lo; return true;
            }
            foreach (Match m in DegMin.Matches(text))
            {
                var laMin = Num(m.Groups[3].Value);
                var loMin = Num(m.Groups[6].Value);
                if (laMin >= 60 || loMin >= 60) continue;
                var la = Num(m.Groups[2].Value) + laMin / 60.0;
                var lo = Num(m.Groups[5].Value) + loMin / 60.0;
                if (m.Groups[1].Value == "S") la = -la;
                if (m.Groups[4].Value == "W") lo = -lo;
                if (!Valid(la, lo)) continue;
                lat = la; lon = lo; return true;
            }
            foreach (Match m in Decimal.Matches(text))
            {
                var la = Num(m.Groups[2].Value);
                var lo = Num(m.Groups[4].Value);
                if (m.Groups[1].Value == "S") la = -la;
                if (m.Groups[3].Value == "W") lo = -lo;
                if (!Valid(la, lo)) continue;
                lat = la; lon = lo; return true;
            }
            return false;
        }

        /// <summary>The first object of a decoded frame that has numeric "lat" and "lon" fields (ADS-C reports, CPDLC position reports).</summary>
        public static bool TryFromFrame(JsonElement frame, out double lat, out double lon)
        {
            lat = lon = 0;
            return Scan(frame, 0, ref lat, ref lon);
        }

        private static bool Scan(JsonElement e, int depth, ref double lat, ref double lon)
        {
            if (depth > 14) return false;
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    if (Read(e, "lat", "latitude", out var la) && Read(e, "lon", "longitude", out var lo) && Valid(la, lo))
                    {
                        lat = la; lon = lo; return true;
                    }
                    foreach (var p in e.EnumerateObject())
                        if (Scan(p.Value, depth + 1, ref lat, ref lon)) return true;
                    return false;
                case JsonValueKind.Array:
                    foreach (var x in e.EnumerateArray())
                        if (Scan(x, depth + 1, ref lat, ref lon)) return true;
                    return false;
                default:
                    return false;
            }
        }

        private static bool Read(JsonElement obj, string shortName, string longName, out double value)
        {
            value = 0;
            foreach (var name in new[] { shortName, longName })
            {
                if (!obj.TryGetProperty(name, out var v)) continue;
                if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out value)) return true;
                if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
            }
            return false;
        }
    }
}
