using System.Windows;
using System.Windows.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;

namespace SDRCrew.Desktop.Controls
{
    // GMDSS DSC: the calls heard (translated) and a map of the stations that sent their position.
    public partial class DscPanel : UserControl
    {
        private DscHub? _hub;

        public DscPanel()
        {
            InitializeComponent();
            FitButton.ToolTip = Loc.T("Inquadra tutte le posizioni", "Fit all positions");
            MapHint.Text = Loc.T(
                "Nessuna posizione ricevuta. Compaiono qui i soccorsi (che contengono sempre le coordinate, se la nave ha il GPS collegato) e gli aggiornamenti di posizione.",
                "No position received yet. Distress alerts (which always carry the coordinates when the ship's GPS is connected) and position updates show up here.");
            Map.ItemPicked += (_, item) => _hub?.Pick(item);
            DataContextChanged += (_, e) =>
            {
                if (_hub != null) _hub.CenterRequested -= OnCenter;
                _hub = e.NewValue as DscHub;
                if (_hub != null) _hub.CenterRequested += OnCenter;
            };
        }

        private void SaveKey_Click(object sender, RoutedEventArgs e)
        {
            _hub?.SetNetKey(KeyBox.Password);
            KeyBox.Clear();
        }

        private void OnCenter(double lat, double lon) => Map.CenterOn(lat, lon, 7);
        private void ZoomIn_Click(object sender, RoutedEventArgs e) => Map.ZoomBy(1);
        private void ZoomOut_Click(object sender, RoutedEventArgs e) => Map.ZoomBy(-1);
        private void Fit_Click(object sender, RoutedEventArgs e) => Map.Fit();
    }
}
