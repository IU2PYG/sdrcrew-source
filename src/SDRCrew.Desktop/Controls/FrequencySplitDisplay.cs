using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace SDRCrew.Desktop.Controls
{
    // 2.0.0 restyle: "the hertz digits smaller" - every frequency readout (Kiwi/TETRA/VfoControl's
    // editable TextBox, Scanner's read-only TextBlock) formats as "<int>.<decimals>" with no thousands
    // separator (FormatMHz-style helpers across the ViewModels). Splitting after the first 3 decimals
    // keeps kHz resolution at full size and shrinks only the sub-kHz (Hz-level) tail, matching the
    // mockup's "7074" + ",00" look regardless of whether a view uses 4 or 6 decimal digits.
    public static class FrequencySplitDisplay
    {
        public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
            "Text", typeof(string), typeof(FrequencySplitDisplay), new PropertyMetadata(null, OnTextChanged));

        public static void SetText(TextBlock target, string? value) => target.SetValue(TextProperty, value);
        public static string? GetText(TextBlock target) => (string?)target.GetValue(TextProperty);

        private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not TextBlock tb) return;
            tb.Inlines.Clear();
            var s = e.NewValue as string ?? "";
            var dot = s.IndexOf('.');
            if (dot < 0) { tb.Inlines.Add(new Run(s)); return; }

            var cut = Math.Min(s.Length, dot + 4); // "." plus up to 3 decimals = kHz resolution, kept at full size
            tb.Inlines.Add(new Run(s.Substring(0, cut)));
            var tail = s.Substring(cut);
            if (tail.Length > 0)
                tb.Inlines.Add(new Run(tail) { FontSize = tb.FontSize * 0.55, BaselineAlignment = BaselineAlignment.Baseline });
        }
    }
}
