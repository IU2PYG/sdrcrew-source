using System;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    public class AdsbSettings
    {
        public int DeviceIndex { get; set; }
        public int SbsPort { get; set; } = 30003;

        /// <summary>Optional receiver position as a Maidenhead grid locator (e.g. JN55JE). When set, the UI
        /// shows distance from the receiver and draws range rings; otherwise the plot just fits the aircraft.</summary>
        public string? ReceiverLocator { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public double? ReceiverLat => MaidenheadLocator.TryParse(ReceiverLocator, out var lat, out _) ? lat : null;

        [System.Text.Json.Serialization.JsonIgnore]
        public double? ReceiverLon => MaidenheadLocator.TryParse(ReceiverLocator, out _, out var lon) ? lon : null;
    }

    /// <summary>Persists <see cref="AdsbSettings"/> under %AppData%\SDRCrew.</summary>
    public class AdsbSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "adsb_settings.json");
        private readonly object _lock = new();
        private AdsbSettings? _cached;

        public AdsbSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try
                {
                    if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<AdsbSettings>(File.ReadAllText(_path));
                }
                catch { /* corrupt file - defaults */ }
                _cached ??= new AdsbSettings();
                _cached.ReceiverLocator = StationLocator.Value.Length == 0 ? null : StationLocator.Value;   // one locator for the whole program
                return _cached;
            }
        }

        public void Save(AdsbSettings settings)
        {
            lock (_lock)
            {
                _cached = settings;
                StationLocator.Set(settings.ReceiverLocator);   // whoever saves the ADS-B settings updates the single locator
                File.WriteAllText(_path, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
    }

    // Maidenhead grid locator (the amateur-radio "QTH locator", e.g. JN55JE) <-> coordinates.
    // 2 chars = field (20x10 deg), +2 digits = square (2x1 deg), +2 letters = subsquare (5'x2.5'),
    // +2 digits = extended square. The position returned is the centre of the given square.
    public static class MaidenheadLocator
    {
        public static bool TryParse(string? locator, out double lat, out double lon)
        {
            lat = lon = 0;
            // a position in decimal degrees works too, e.g. "45.51, 9.21" (latitude, longitude; a comma or a semicolon between them)
            if (!string.IsNullOrWhiteSpace(locator) && locator.AsSpan().IndexOfAny(',', ';') >= 0)
            {
                var parts = locator.Split(new[] { ',', ';' }, StringSplitOptions.TrimEntries);
                if (parts.Length == 2
                    && double.TryParse(parts[0].Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var la)
                    && double.TryParse(parts[1].Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lo)
                    && la is >= -90 and <= 90 && lo is >= -180 and <= 180)
                { lat = la; lon = lo; return true; }
                return false;
            }
            var s = locator?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(s) || s.Length % 2 != 0 || s.Length < 4 || s.Length > 8) return false;

            double lonSize = 360, latSize = 180;
            double lonOrigin = -180, latOrigin = -90;
            for (var i = 0; i < s.Length; i += 2)
            {
                int a, b;
                switch (i)
                {
                    case 0: // field, letters A-R
                        if (!InRange(s[0], 'A', 'R') || !InRange(s[1], 'A', 'R')) return false;
                        a = s[0] - 'A'; b = s[1] - 'A';
                        lonSize /= 18; latSize /= 18;
                        break;
                    case 2: // square, digits 0-9
                        if (!char.IsAsciiDigit(s[2]) || !char.IsAsciiDigit(s[3])) return false;
                        a = s[2] - '0'; b = s[3] - '0';
                        lonSize /= 10; latSize /= 10;
                        break;
                    case 4: // subsquare, letters A-X
                        if (!InRange(s[4], 'A', 'X') || !InRange(s[5], 'A', 'X')) return false;
                        a = s[4] - 'A'; b = s[5] - 'A';
                        lonSize /= 24; latSize /= 24;
                        break;
                    default: // extended square, digits 0-9
                        if (!char.IsAsciiDigit(s[6]) || !char.IsAsciiDigit(s[7])) return false;
                        a = s[6] - '0'; b = s[7] - '0';
                        lonSize /= 10; latSize /= 10;
                        break;
                }
                lonOrigin += a * lonSize;
                latOrigin += b * latSize;
            }

            lon = lonOrigin + lonSize / 2;
            lat = latOrigin + latSize / 2;
            return true;
        }

        private static bool InRange(char c, char from, char to) => c >= from && c <= to;
    }

    // Great-circle distance between two points, e.g. two Maidenhead-derived positions - used by the
    // Digitale decode table's "Distanza" column (see CallsignCountry.cs / SpectrumViewModel.cs).
    public static class GeoDistance
    {
        public static double Km(double lat1, double lon1, double lat2, double lon2)
        {
            const double earthRadiusKm = 6371.0;
            double Rad(double d) => d * Math.PI / 180;
            var dLat = Rad(lat2 - lat1);
            var dLon = Rad(lon2 - lon1);
            var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                    Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            return 2 * earthRadiusKm * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        }
    }

    // Country of registration from the ICAO 24-bit address block (ICAO Annex 10 Vol III allocations).
    // Only the blocks for the countries most likely to be seen over Europe/the world's main traffic are
    // listed; anything else is shown without a country.
    public static class IcaoCountry
    {
        private static readonly (int From, int To, string Name)[] Blocks =
        {
            (0x300000, 0x33FFFF, "Italia"),
            (0x340000, 0x37FFFF, "Spagna"),
            (0x380000, 0x3BFFFF, "Francia"),
            (0x3C0000, 0x3FFFFF, "Germania"),
            (0x400000, 0x43FFFF, "Regno Unito"),
            (0x440000, 0x447FFF, "Austria"),
            (0x448000, 0x44FFFF, "Belgio"),
            (0x458000, 0x45FFFF, "Danimarca"),
            (0x468000, 0x46FFFF, "Grecia"),
            (0x478000, 0x47FFFF, "Norvegia"),
            (0x480000, 0x487FFF, "Paesi Bassi"),
            (0x488000, 0x48FFFF, "Polonia"),
            (0x490000, 0x497FFF, "Portogallo"),
            (0x4A0000, 0x4A7FFF, "Svezia"),
            (0x4B0000, 0x4B7FFF, "Svizzera"),
            (0x4B8000, 0x4BFFFF, "Turchia"),
            (0x100000, 0x1FFFFF, "Russia"),
            (0x780000, 0x7BFFFF, "Cina"),
            (0x7C0000, 0x7FFFFF, "Australia"),
            (0x800000, 0x83FFFF, "India"),
            (0x840000, 0x87FFFF, "Giappone"),
            (0xA00000, 0xAFFFFF, "USA"),
            (0xC00000, 0xC3FFFF, "Canada"),
            (0xE00000, 0xE3FFFF, "Brasile"),
        };

        public static string Lookup(string icaoHex)
        {
            if (!int.TryParse(icaoHex, System.Globalization.NumberStyles.HexNumber, null, out var v)) return "";
            foreach (var (from, to, name) in Blocks)
                if (v >= from && v <= to) return name;
            return "";
        }
    }
}
