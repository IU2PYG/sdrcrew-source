using System.Windows;
using System.Windows.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;

namespace SDRCrew.Desktop.Controls
{
    // A card with a map of the aircraft one receiver (ACARS, VDL2, HFDL) placed from the positions it carries.
    public partial class AirPlotPanel : UserControl
    {
        private AirPlot? _plot;

        public AirPlotPanel()
        {
            InitializeComponent();
            FitButton.ToolTip = Loc.T("Inquadra tutti gli aerei", "Fit all aircraft");
            Map.ItemPicked += (_, item) => _plot?.Pick(item);
            DataContextChanged += (_, e) =>
            {
                if (_plot != null) _plot.CenterRequested -= OnCenter;
                _plot = e.NewValue as AirPlot;
                if (_plot != null) _plot.CenterRequested += OnCenter;
            };
        }

        private void OnCenter(double lat, double lon) => Map.CenterOn(lat, lon, 7);

        private void ZoomIn_Click(object sender, RoutedEventArgs e) => Map.ZoomBy(1);
        private void ZoomOut_Click(object sender, RoutedEventArgs e) => Map.ZoomBy(-1);
        private void Fit_Click(object sender, RoutedEventArgs e) => Map.Fit();
    }
}
