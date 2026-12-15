using System;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Tetra
{
    public partial class TetraView : UserControl
    {
        private readonly TetraViewModel _vm;

        public TetraView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new TetraViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            _vm.PropertyChanged += OnViewModelChanged;
            // a radio clicked on the map becomes the selected one (and its row in the list)
            Map.ItemPicked += (_, item) => _vm.SelectedTrack = item as TetraMapItem;
            UpdateStatusDot();
            // dev aid: SDRCREW_AUTOSTART=1 starts the receiver as soon as the device list is loaded
            if (Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1") Loaded += async (_, __) =>
            {
                for (var i = 0; i < 50 && _vm.SelectedDevice == null; i++) await System.Threading.Tasks.Task.Delay(100);
                _vm.StartCommand.Execute(null);
            };
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TetraViewModel.IsRunning)) UpdateStatusDot();
            // a radio chosen in the list: the map goes to it
            if (e.PropertyName == nameof(TetraViewModel.SelectedTrack) && _vm.SelectedTrack is { MapLat: not null } t) Map.CenterOn(t.MapLat!.Value, t.MapLon!.Value, 11);
        }

        public void LoadDemo() => _vm.LoadDemo();

        private void Fit_Click(object sender, System.Windows.RoutedEventArgs e) => Map.Fit();

        private void CandidateList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (CandidateList.SelectedItem is TetraCandidateRow row && _vm.TuneToCandidateCommand.CanExecute(row))
                _vm.TuneToCandidateCommand.Execute(row);
        }

        // Double click on a neighbour cell: found from the row under the mouse, not from the selection (which a refresh or a click on the header could have changed).
        private void NeighbourGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            for (var d = e.OriginalSource as System.Windows.DependencyObject; d != null; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
            {
                if (d is System.Windows.Controls.DataGridRow row)
                {
                    if (row.Item is TetraCellRow cell && _vm.TuneToNeighbourCommand.CanExecute(cell)) { _vm.TuneToNeighbourCommand.Execute(cell); e.Handled = true; }
                    return;
                }
                if (d is System.Windows.Controls.Primitives.DataGridColumnHeader) return;
            }
        }

        private void UpdateStatusDot()
        {
            Header.StatusBrush = (Brush)FindResource(_vm.IsRunning ? "GreenBrush" : "MutedBrush");
        }
    }
}
