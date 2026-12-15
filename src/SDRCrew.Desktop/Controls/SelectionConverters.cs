using System;
using System.Globalization;
using System.Windows.Data;

namespace SDRCrew.Desktop.Controls
{
    // 2.0.0 restyle: highlighting "which of these buttons/rows is the active one" (mode buttons, band
    // presets, the connected receiver in the public list) keeps coming up once buttons are driven by a
    // bound list instead of being hand-written one by one. Two small reusable multi-converters instead
    // of a bespoke one-off per page.

    // [0]==[1] (reference/record/Equals equality) -> bool. Used e.g. for "is this the active KiwiMode".
    public sealed class EqualsMultiConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values.Length == 2 && Equals(values[0], values[1]);
        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    // |[0]-[1]| < 0.001 for two doubles -> bool. Used for "is this preset's frequency the tuned one".
    public sealed class ApproxEqualsMultiConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values.Length == 2 && values[0] is double a && values[1] is double b && Math.Abs(a - b) < 0.001;
        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
