using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Azimuth / elevation of the Moon, the planets and the space probes from the JPL Horizons service (public, no key), for pointing an antenna at something that has no TLE.
    /// One request returns a whole table (a few hours at one-minute steps); positions in between are interpolated.
    /// </summary>
    public sealed class HorizonsClient
    {
        public sealed record Body(string Id, string Name, string Command);
        public sealed record Point(DateTime TimeUtc, double AzimuthDeg, double ElevationDeg);

        /// <summary>Bodies worth pointing at with a ham or SDR station. The command is the Horizons identifier (negative numbers are spacecraft).</summary>
        public static readonly Body[] Catalog =
        {
            new("moon", "Luna / Moon (EME)", "301"), new("sun", "Sole / Sun", "10"), new("mars", "Marte / Mars", "499"), new("jupiter", "Giove / Jupiter", "599"),
            new("voyager1", "Voyager 1", "-31"), new("voyager2", "Voyager 2", "-32"), new("jwst", "James Webb (JWST)", "-170"), new("juice", "Juice", "-121"),
            new("tgo", "ExoMars TGO", "-143"), new("mro", "Mars Reconnaissance Orbiter", "-74"), new("lro", "Lunar Reconnaissance Orbiter", "-85"), new("psyche", "Psyche", "-255"),
        };

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
        private readonly string _baseUrl;
        public HorizonsClient(string baseUrl = "https://ssd.jpl.nasa.gov/api/horizons.api") { _baseUrl = baseUrl; }

        public async Task<List<Point>> GetTrackAsync(string command, double latDeg, double lonDeg, double altKm, DateTime startUtc, DateTime stopUtc, int stepMinutes = 1, CancellationToken ct = default)
        {
            var inv = CultureInfo.InvariantCulture;
            string Q(string v) => Uri.EscapeDataString("'" + v + "'");
            var url = $"{_baseUrl}?format=json&COMMAND={Q(command)}&OBJ_DATA={Q("NO")}&MAKE_EPHEM={Q("YES")}&EPHEM_TYPE={Q("OBSERVER")}&CENTER={Q("coord@399")}"
                    + $"&COORD_TYPE={Q("GEODETIC")}&SITE_COORD={Uri.EscapeDataString($"'{lonDeg.ToString("0.#####", inv)},{latDeg.ToString("0.#####", inv)},{altKm.ToString("0.###", inv)}'")}"
                    + $"&START_TIME={Q(startUtc.ToString("yyyy-MM-dd HH:mm", inv))}&STOP_TIME={Q(stopUtc.ToString("yyyy-MM-dd HH:mm", inv))}&STEP_SIZE={Q(stepMinutes + " min")}"
                    + $"&QUANTITIES={Q("4")}&CSV_FORMAT={Q("YES")}&ANG_FORMAT={Q("DEG")}&TIME_DIGITS={Q("MINUTES")}&REF_SYSTEM={Q("ICRF")}&APPARENT={Q("REFRACTED")}";
            var json = await Http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var res)) throw new InvalidOperationException("Horizons: no result");
            return Parse(res.GetString() ?? "");
        }

        /// <summary>Reads the table between $$SOE and $$EOE: date, optional flag columns, azimuth, elevation.</summary>
        public static List<Point> Parse(string text)
        {
            var o = new List<Point>(); var inside = false;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("$$SOE")) { inside = true; continue; }
                if (line.StartsWith("$$EOE")) break;
                if (!inside || line.Length == 0) continue;
                var parts = line.Split(',').Select(p => p.Trim()).ToArray(); if (parts.Length < 3) continue;
                if (!DateTime.TryParseExact(parts[0], "yyyy-MMM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)) continue;
                var nums = new List<double>(); foreach (var p in parts.Skip(1)) if (double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) nums.Add(v);
                if (nums.Count < 2) continue; o.Add(new Point(t, nums[^2], nums[^1]));
            }
            return o;
        }

        /// <summary>Azimuth / elevation at <paramref name="t"/> from a table (linear in time, azimuth across north handled); null outside the table.</summary>
        public static Point? At(IReadOnlyList<Point> track, DateTime t)
        {
            if (track.Count == 0 || t < track[0].TimeUtc || t > track[^1].TimeUtc) return null;
            for (var i = 0; i + 1 < track.Count; i++)
            {
                var a = track[i]; var b = track[i + 1]; if (t < a.TimeUtc || t > b.TimeUtc) continue;
                var f = (t - a.TimeUtc).TotalSeconds / Math.Max(1, (b.TimeUtc - a.TimeUtc).TotalSeconds); var da = b.AzimuthDeg - a.AzimuthDeg; if (da > 180) da -= 360; if (da < -180) da += 360;
                return new Point(t, (a.AzimuthDeg + da * f + 360) % 360, a.ElevationDeg + (b.ElevationDeg - a.ElevationDeg) * f);
            }
            return track[^1];
        }
    }
}
