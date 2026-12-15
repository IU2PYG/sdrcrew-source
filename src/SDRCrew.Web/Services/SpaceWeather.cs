using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    /// <summary>One reading of the space weather as published by NOAA SWPC (public domain data, services.swpc.noaa.gov). Every value is null when that feed could not be read.</summary>
    public sealed record SpaceWeatherData(
        double? Kp, DateTime? KpTime, int? WindSpeedKms, double? Bt, double? BzGsm, double? SolarFlux10cm, double? XrayFlux, int? RScale, int? SScale, int? GScale, DateTime FetchedUtc)
    {
        /// <summary>The GOES X-ray class of the long channel (A, B, C, M, X with the decimal, e.g. "C1.4"), or "" when unknown.</summary>
        public string XrayClass => SpaceWeather.XrayClassOf(XrayFlux);
    }

    public static class SpaceWeather
    {
        private const string Base = "https://services.swpc.noaa.gov/";

        /// <summary>GOES long-channel flux (W/m2) to the flare class: A below 1e-7, B, C, M, X from 1e-4, with one decimal of the multiple.</summary>
        public static string XrayClassOf(double? flux)
        {
            if (flux is not { } f || f <= 0 || double.IsNaN(f)) return "";
            var (letter, unit) = f >= 1e-4 ? ('X', 1e-4) : f >= 1e-5 ? ('M', 1e-5) : f >= 1e-6 ? ('C', 1e-6) : f >= 1e-7 ? ('B', 1e-7) : ('A', 1e-8);
            return letter + (f / unit).ToString("0.0", CultureInfo.InvariantCulture);
        }

        /// <summary>NOAA geomagnetic storm scale from the planetary K index: G1 at Kp 5, G2 6, G3 7, G4 8 and 9-, G5 at 9.</summary>
        public static int GScaleOfKp(double kp) => kp >= 8.67 ? 5 : kp >= 7.67 ? 4 : kp >= 6.67 ? 3 : kp >= 5.67 ? 2 : kp >= 4.67 ? 1 : 0;

        /// <summary>The last Kp of the NOAA planetary K index file (an array of objects with time_tag and Kp).</summary>
        public static (double Kp, DateTime Time)? ParseKp(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            for (var i = doc.RootElement.GetArrayLength() - 1; i >= 0; i--)
            {
                var e = doc.RootElement[i];
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("Kp", out var k) && k.TryGetDouble(out var kp) && e.TryGetProperty("time_tag", out var t)
                    && DateTime.TryParse(t.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when)) return (kp, when);
            }
            return null;
        }

        /// <summary>The first number found under <paramref name="names"/> in the first element of a SWPC "summary" array.</summary>
        public static double? ParseSummary(string json, params string[] names)
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) return null;
            var e = doc.RootElement[0];
            foreach (var n in names) if (e.TryGetProperty(n, out var v)) { if (v.ValueKind == JsonValueKind.Number) return v.GetDouble(); if (double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d; }
            return null;
        }

        /// <summary>The latest long channel (0.1-0.8 nm) flux of the GOES 6-hour X-ray file.</summary>
        public static double? ParseXray(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            for (var i = doc.RootElement.GetArrayLength() - 1; i >= 0; i--)
            {
                var e = doc.RootElement[i];
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("energy", out var en) && en.GetString() == "0.1-0.8nm" && e.TryGetProperty("flux", out var f) && f.ValueKind == JsonValueKind.Number) return f.GetDouble();
            }
            return null;
        }

        /// <summary>Current R, S and G scales of noaa-scales.json (entry "0" is the observed state).</summary>
        public static (int? R, int? S, int? G) ParseScales(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("0", out var now)) return (null, null, null);
            int? Pick(string key) => now.TryGetProperty(key, out var o) && o.TryGetProperty("Scale", out var s) && int.TryParse(s.GetString(), out var v) ? v : null;
            return (Pick("R"), Pick("S"), Pick("G"));
        }

        private static async Task<string?> GetAsync(HttpClient http, string path, CancellationToken ct)
        {
            try { return await http.GetStringAsync(Base + path, ct); } catch (Exception) { return null; }
        }

        public static async Task<SpaceWeatherData> FetchAsync(CancellationToken ct = default)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew-space-weather");
            var kp = GetAsync(http, "products/noaa-planetary-k-index.json", ct); var wind = GetAsync(http, "products/summary/solar-wind-speed.json", ct);
            var mag = GetAsync(http, "products/summary/solar-wind-mag-field.json", ct); var flux = GetAsync(http, "products/summary/10cm-flux.json", ct);
            var xr = GetAsync(http, "json/goes/primary/xrays-6-hour.json", ct); var sc = GetAsync(http, "products/noaa-scales.json", ct);
            await Task.WhenAll(kp, wind, mag, flux, xr, sc);
            T? Safe<T>(string? s, Func<string, T?> f) { if (s == null) return default; try { return f(s); } catch (JsonException) { return default; } }
            var k = Safe(kp.Result, ParseKp); var scales = Safe(sc.Result, s => (ParseScales(s))) ;
            var w = Safe(wind.Result, s => ParseSummary(s, "proton_speed")); var bt = Safe(mag.Result, s => ParseSummary(s, "bt")); var bz = Safe(mag.Result, s => ParseSummary(s, "bz_gsm"));
            return new SpaceWeatherData(k?.Kp, k?.Time, w is { } ws ? (int)Math.Round(ws) : null, bt, bz, Safe(flux.Result, s => ParseSummary(s, "flux")), Safe(xr.Result, ParseXray),
                scales.R, scales.S, scales.G ?? (k is { } kk ? GScaleOfKp(kk.Kp) : null), DateTime.UtcNow);
        }

        /// <summary>
        /// Plain words on what the readings mean for HF propagation and for the satellite signals (rules of thumb, not a forecast): a strong flare (R) blacks out the sunlit
        /// HF bands for minutes to hours, a geomagnetic storm (G) makes the polar paths flutter and raises the noise, high solar flux opens the upper HF bands.
        /// </summary>
        public static IReadOnlyList<string> Meaning(SpaceWeatherData d, bool italian)
        {
            string T(string it, string en) => italian ? it : en;
            var l = new List<string>();
            if (d.RScale is >= 1) l.Add(T($"Brillamento solare R{d.RScale}: possibile blackout delle onde corte sul lato illuminato della Terra, da minuti a qualche ora.", $"Solar flare R{d.RScale}: possible shortwave blackout on the sunlit side of the Earth, from minutes to a few hours."));
            if (d.GScale is >= 1) l.Add(T($"Tempesta geomagnetica G{d.GScale}: percorsi polari instabili sulle onde corte, più rumore; aurora visibile a latitudini più basse; possibili disturbi ai segnali satellitari in banda L.", $"Geomagnetic storm G{d.GScale}: unstable polar paths on shortwave, more noise; aurora visible at lower latitudes; possible disturbance on L-band satellite signals."));
            else if (d.Kp is >= 3.67) l.Add(T("Campo geomagnetico agitato: le onde corte vicino ai poli possono essere irregolari.", "Unsettled geomagnetic field: shortwave near the poles can be erratic."));
            if (d.SolarFlux10cm is { } f) l.Add(f >= 150 ? T("Flusso solare alto: le bande alte (15, 12, 10 m) sono probabilmente aperte di giorno.", "High solar flux: the upper bands (15, 12, 10 m) are probably open by day.")
                : f >= 100 ? T("Flusso solare medio: 20 e 17 m affidabili di giorno, 10 m a tratti.", "Medium solar flux: 20 and 17 m reliable by day, 10 m at times.")
                : T("Flusso solare basso: le bande alte restano spesso chiuse, meglio 40 e 20 m.", "Low solar flux: the upper bands are often closed, prefer 40 and 20 m."));
            if (d.BzGsm is < -8) l.Add(T("Campo magnetico interplanetario fortemente verso sud (Bz negativo): aumenta il rischio di tempesta geomagnetica nelle prossime ore.", "Interplanetary field strongly southward (negative Bz): higher risk of a geomagnetic storm in the next hours."));
            if (l.Count == 0 || (d.RScale is not >= 1 && d.GScale is not >= 1)) l.Add(T("Nessun disturbo importante in corso.", "No major disturbance in progress."));
            return l;
        }
    }
}
