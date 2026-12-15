using System;
using System.Windows.Controls;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Map
{
    // Map tab: aircraft, vessels and APRS stations on one OpenStreetMap, from whichever receivers are running.
    public partial class MapView : UserControl
    {
        private readonly MapViewModel _vm;

        public MapView(MapViewModel vm)
        {
            InitializeComponent();
            _vm = vm;
            DataContext = vm;
            Map.ItemPicked += (_, item) => vm.Selected = item;
            vm.PickModeChanged += on => Map.PickMode = on;
            Map.PositionPicked += (_, pos) => vm.PlacePicked(pos.Lat, pos.Lon);
            vm.FitRequested += () => Map.Fit();
            vm.CenterRequested += (lat, lon) => Map.CenterOn(lat, lon, 9);
            // the ports shown are the ones in view: tell the view model when the user moves or zooms the map
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            timer.Tick += (_, __) => { var v = Map.GetView(); if (Map.ActualWidth > 50) vm.SetView(v.South, v.West, v.North, v.East, v.Zoom); };
            Loaded += (_, __) => timer.Start();
            Unloaded += (_, __) => timer.Stop();
        }

        public void LoadDemo() => _vm.LoadDemo();

        /// <summary>Full screen (F11): the map alone, without its own filter bar.</summary>
        public void SetFullscreen(bool on) => MapHeader.Visibility = on ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

        private void DownloadPlaces_Click(object sender, System.Windows.RoutedEventArgs e) => _vm.DownloadPlaces();

        private void PlaceSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape) { _vm.SearchText = ""; _vm.SearchOpen = false; e.Handled = true; }
            else if (e.Key == System.Windows.Input.Key.Enter && _vm.SearchResults.Count > 0) { _vm.SelectedResult = _vm.SearchResults[0]; e.Handled = true; }
        }
    }
}
