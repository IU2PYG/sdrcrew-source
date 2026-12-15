using System;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Scanner
{
    public class HzToMhzConverter : IValueConverter
    {
        public static readonly HzToMhzConverter Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is long hz ? (hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture) + " MHz" : "";
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    // Native "Scanner" tab: range / list / memory scanning with squelch, CTCSS and DCS detection.
    public partial class ScannerView : UserControl
    {
        private readonly ScannerViewModel _vm;

        public ScannerView(ModuleManager manager)
        {
            Resources.Add("InverseBool", new Radio.InverseBoolConverter());
            InitializeComponent();
            _vm = new ScannerViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            _vm.MemoryRevealRequested += m => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => MemoriesGrid.ScrollIntoView(m)));
        }
    }
}
