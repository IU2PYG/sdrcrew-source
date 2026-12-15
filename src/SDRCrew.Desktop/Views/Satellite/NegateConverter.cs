using System;
using System.Globalization;
using System.Windows.Data;

namespace SDRCrew.Desktop.Views.Satellite
{
    public sealed class NegateConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is double d ? -d : 0.0;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is double d ? -d : 0.0;
    }
}
