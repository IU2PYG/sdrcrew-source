using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>DXCC entity name (as CallsignCountry returns it) -> its flag image, for the little flag in front of the country name.</summary>
    public sealed class CountryFlagConverter : IValueConverter
    {
        private static Dictionary<string, string>? _isoByName;
        private static readonly Dictionary<string, BitmapImage?> Cache = new();

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var name = value as string;
            if (string.IsNullOrEmpty(name)) return null;
            if (_isoByName == null) LoadTable();
            if (!_isoByName!.TryGetValue(name, out var iso)) return null;
            if (Cache.TryGetValue(iso, out var hit)) return hit;
            BitmapImage? img = null;
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, "data", "flags", iso + ".png");
                if (File.Exists(path))
                {
                    img = new BitmapImage();
                    img.BeginInit();
                    img.CacheOption = BitmapCacheOption.OnLoad;
                    img.UriSource = new Uri(path);
                    img.EndInit();
                    img.Freeze();
                }
            }
            catch { img = null; }
            Cache[iso] = img;
            return img;
        }

        private static void LoadTable()
        {
            _isoByName = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, "data", "country_flags.csv");
                if (!File.Exists(path)) return;
                foreach (var line in File.ReadLines(path))
                {
                    var c = line.LastIndexOf(',');
                    if (c > 0) _isoByName[line[..c]] = line[(c + 1)..].Trim();
                }
            }
            catch { /* no flags, the name still shows */ }
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
