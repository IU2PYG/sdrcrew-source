using System;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    /// <summary>The user's own Maidenhead locator: ONE value for the whole program (Settings, ADS-B, Satellites,
    /// Sondes, Milsat, AIS, Map, Digital). Saved in station_locator.txt; the two older stores (ADS-B settings and
    /// digital_locator.txt) are read once, on the first start, to carry the value over.</summary>
    public static class StationLocator
    {
        private static readonly object Lock = new();
        private static string? _value;
        private static string FilePath => Path.Combine(Rtl433SettingsStore.AppDataDir, "station_locator.txt");

        /// <summary>Raised (on the thread that called Set) when the locator changes.</summary>
        public static event Action<string>? Changed;

        public static string Value
        {
            get { lock (Lock) { return _value ??= Load(); } }
        }

        public static bool IsValid => MaidenheadLocator.TryParse(Value, out _, out _);

        public static void Set(string? locator)
        {
            var v = (locator ?? "").Trim().ToUpperInvariant();
            lock (Lock)
            {
                if ((_value ??= Load()) == v) return;
                _value = v;
                try { File.WriteAllText(FilePath, v); } catch { /* best effort */ }
            }
            Changed?.Invoke(v);
        }

        private static string Load()
        {
            try { if (File.Exists(FilePath)) return File.ReadAllText(FilePath).Trim().ToUpperInvariant(); } catch { }
            // first start with this mechanism: take the value from the old places (a valid one wins; the most recently saved first)
            string a = "", d = "";
            DateTime ta = DateTime.MinValue, td = DateTime.MinValue;
            try
            {
                var p = Path.Combine(Rtl433SettingsStore.AppDataDir, "adsb_settings.json");
                if (File.Exists(p))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(p));
                    if (doc.RootElement.TryGetProperty("ReceiverLocator", out var e) && e.ValueKind == JsonValueKind.String) a = e.GetString() ?? "";
                    ta = File.GetLastWriteTimeUtc(p);
                }
            }
            catch { }
            try
            {
                var p = Path.Combine(Rtl433SettingsStore.AppDataDir, "digital_locator.txt");
                if (File.Exists(p)) { d = File.ReadAllText(p); td = File.GetLastWriteTimeUtc(p); }
                else d = new SpectrumSettingsStore().Load().MyLocator ?? "";
            }
            catch { }
            a = a.Trim().ToUpperInvariant(); d = d.Trim().ToUpperInvariant();
            bool va = MaidenheadLocator.TryParse(a, out _, out _), vd = MaidenheadLocator.TryParse(d, out _, out _);
            var v = va && vd ? (ta >= td ? a : d) : va ? a : vd ? d : "";
            try { if (v.Length > 0) File.WriteAllText(FilePath, v); } catch { }
            return v;
        }
    }
}
