using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>
    /// Re-uses <see cref="FormattedText"/> objects. Shaping a piece of text (DirectWrite) is the most expensive thing a custom control does in
    /// <c>OnRender</c>, and the panadapter and the S-meters drew the same few dozen labels again at every frame (and at every mouse move);
    /// with the cache a label is shaped once. UI thread only.
    /// </summary>
    public static class TextCache
    {
        private readonly record struct Key(string Text, string Family, double Size, int Weight, string Brush, double Dpi, string Culture);

        private static readonly Dictionary<Key, FormattedText> Cache = new();
        private const int MaxEntries = 1500;

        public static FormattedText Get(string text, CultureInfo culture, string family, double size, Brush brush, double dpi, bool bold = false)
        {
            var weight = bold ? FontWeights.SemiBold : FontWeights.Normal;
            var brushKey = brush is SolidColorBrush sb ? sb.Color.ToString(CultureInfo.InvariantCulture) + "/" + sb.Opacity.ToString("0.##", CultureInfo.InvariantCulture) : brush.GetHashCode().ToString(CultureInfo.InvariantCulture);
            var key = new Key(text, family, size, weight.ToOpenTypeWeight(), brushKey, dpi, culture.Name);
            if (Cache.TryGetValue(key, out var hit)) return hit;
            if (Cache.Count >= MaxEntries) Cache.Clear();           // labels that change every frame (a readout) must not fill the memory
            var ft = new FormattedText(text, culture, FlowDirection.LeftToRight, new Typeface(new FontFamily(family), FontStyles.Normal, weight, FontStretches.Normal), size, brush, dpi);
            Cache[key] = ft;
            return ft;
        }
    }
}
