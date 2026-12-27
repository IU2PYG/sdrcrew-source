using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Online;

namespace SDRCrew.Desktop.Views.Online
{
    // The little flag of a spotted station: from its call sign, or from the country name the cluster gives.
    public sealed class SpotFlags : IValueConverter
    {
        private static readonly CountryFlagConverter Flags = new();

        public static ImageSource? Of(DxSpot s) =>
            (Flags.Convert(CallsignCountry.LookupEnglish(s.DxCall), typeof(ImageSource), null!, CultureInfo.InvariantCulture)
             ?? Flags.Convert(s.Country, typeof(ImageSource), null!, CultureInfo.InvariantCulture)) as ImageSource;

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is DxSpot s ? Of(s) : null;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
