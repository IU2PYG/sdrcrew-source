using System.Windows;
using System.Windows.Controls;
using SDRCrew.Desktop.Infrastructure;

namespace SDRCrew.Desktop.Controls
{
    // Three-band parametric equalizer (the Yaesu one: low / mid / high, each with centre frequency, level and bandwidth),
    // placed in the AUDIO card of every tab that plays sound. All the panels edit the same shared setting.
    public partial class ParametricEqPanel : UserControl
    {
        public ParametricEqPanel()
        {
            InitializeComponent();
            DataContext = ParametricEq.Shared;
        }

        private void Header_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            var open = Body.Visibility != Visibility.Visible;
            Body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            Arrow.Text = open ? "▾" : "▸";
        }

        private void Reset_Click(object sender, RoutedEventArgs e) => ParametricEq.Shared.Reset();
    }
}
