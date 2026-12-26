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
            // dev aid: SDRCREW_AUTOSTART=1 starts the receiver as soon as the tab is shown; SDRCREW_SELECT=<seconds> then
            // selects the best received aircraft (position and callsign), so its card shows up in screenshots
            if (System.Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1" || System.Environment.GetEnvironmentVariable("SDRCREW_SELECT") != null)
                Loaded += async (_, __) =>
                {
                    await System.Threading.Tasks.Task.Delay(4000);
                    // SDRCREW_DEVICE=<index> forces the receiver
                    if (int.TryParse(System.Environment.GetEnvironmentVariable("SDRCREW_DEVICE"), out var device))
                        _vm.SelectedDevice = System.Linq.Enumerable.FirstOrDefault(_vm.Devices, d => d.Index == device) ?? _vm.SelectedDevice;
                    if (System.Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1") _vm.StartCommand.Execute(null);
                    if (!int.TryParse(System.Environment.GetEnvironmentVariable("SDRCREW_SELECT"), out var wait)) return;
                    await System.Threading.Tasks.Task.Delay(wait * 1000);
                    _vm.Selected = System.Linq.Enumerable.FirstOrDefault(System.Linq.Enumerable.OrderByDescending(
                        System.Linq.Enumerable.Where(_vm.Aircraft, a => a.Lat != null && a.Callsign.Length > 0), a => a.MessageCount));
                    // SDRCREW_PICK=<icao address> selects that one instead
                    var pick = System.Environment.GetEnvironmentVariable("SDRCREW_PICK");
                    if (!string.IsNullOrEmpty(pick))
                        _vm.Selected = System.Linq.Enumerable.FirstOrDefault(_vm.Aircraft, a => a.Icao == pick) ?? _vm.Selected;
                };
            // dev aid: SDRCREW_SHOTSCALE=<0.5..1> shrinks the view and the table, so that the whole aircraft card fits in a screenshot
            if (double.TryParse(System.Environment.GetEnvironmentVariable("SDRCREW_SHOTSCALE"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var scale))
            {
                LayoutTransform = new ScaleTransform(scale, scale);
                Loaded += (_, __) =>
                {
                    // the table keeps a few rows, the card gets the rest of the column
                    if (Grid.Parent is FrameworkElement { Parent: FrameworkElement { Parent: System.Windows.Controls.Grid column } } && column.RowDefinitions.Count == 3)
                    {
                        column.RowDefinitions[1].Height = new GridLength(190);
                        column.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
                        if (column.Children[column.Children.Count - 1] is Border { Child: ScrollViewer scroll }) scroll.MaxHeight = double.PositiveInfinity;
                    }
                };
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
