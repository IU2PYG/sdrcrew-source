using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Adsb
{
    // Native replacement for the web UI's "ADS-B" tab: OpenStreetMap with the traffic, aircraft table and detail card.
    public partial class AdsbView : UserControl
    {
        private readonly AdsbViewModel _vm;

        public AdsbView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new AdsbViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            // dev aid (SDRCREW_MODEACDEMO=1): a few made-up Mode A/C codes, for screenshots
            if (System.Environment.GetEnvironmentVariable("SDRCREW_MODEACDEMO") == "1")
            {
                AcExpander.IsExpanded = true;
                foreach (var (sq, alt, n) in new (int, int?, int)[] { (7700, null, 9), (4321, null, 14), (7000, null, 21), (5124, 35000, 12), (1200, null, 6) })
                    for (var k = 0; k < n; k++) manager.Adsb.InjectModeAc(new SDRCrew.Web.Services.ModeAcReply { Squawk = sq, AltitudeFt = alt, Level = 50, TimeUtc = System.DateTime.UtcNow });
            }
            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AdsbViewModel.IsLive)) UpdateStatusDot();
            else if (e.PropertyName == nameof(AdsbViewModel.Selected) && _vm.Selected != null)
                Grid.ScrollIntoView(_vm.Selected);
        }

        private void UpdateStatusDot()
        {
            if (_vm.IsLive)
            {
                StatusDot.Fill = (Brush)FindResource("GreenBrush");
                StatusDot.Effect = new DropShadowEffect { Color = Color.FromRgb(0x2e, 0xcc, 0x71), BlurRadius = 8, ShadowDepth = 0, Opacity = 0.9 };
            }
            else
            {
                StatusDot.Fill = (Brush)FindResource("MutedBrush");
                StatusDot.Effect = null;
            }
        }

        private void Map_AircraftPicked(object? sender, AircraftItem? item) => _vm.Selected = item;
        private void ZoomIn_Click(object sender, RoutedEventArgs e) => Map.ZoomBy(1);
        private void ZoomOut_Click(object sender, RoutedEventArgs e) => Map.ZoomBy(-1);
        private void Fit_Click(object sender, RoutedEventArgs e) => Map.Fit();
        private void Home_Click(object sender, RoutedEventArgs e) => Map.CenterOnReceiver();
    }
}
