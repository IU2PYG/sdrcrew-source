using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Dab
{
    // Native replacement for the web UI's "DAB" tab.
    public partial class DabView : UserControl
    {
        private readonly DabViewModel _vm;

        public DabView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new DabViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();
            MultiplexTitle.Text = "MULTIPLEX";
            CopyMultiplexButton.Content = SDRCrew.Web.Loc.T("Copia composizione", "Copy layout");
            GraphsTitle.Text = SDRCrew.Web.Loc.T("GRAFICI", "GRAPHS");
            FibTitle.Text = SDRCrew.Web.Loc.T("Qualità del segnale (FIB), ultimi 2 minuti", "Signal quality (FIB), last 2 minutes");
            ConstellationTitle.Text = SDRCrew.Web.Loc.T("Costellazione (quattro nuvole nette = segnale buono)", "Constellation (four tight clouds = good signal)");
            ImpulseTitle.Text = SDRCrew.Web.Loc.T("Risposta all'impulso (ogni picco è un'eco o un altro trasmettitore)", "Impulse response (each peak is an echo or another transmitter)");
        }

        private void OnCopyMultiplex(object sender, System.Windows.RoutedEventArgs e)
        {
            if (DataContext is DabViewModel vm && vm.MultiplexText.Length > 0)
                try { System.Windows.Clipboard.SetText(vm.MultiplexText); } catch { } // the clipboard can be held by another program
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(DabViewModel.StatusLabel) or nameof(DabViewModel.Locked)) UpdateStatusDot();
        }

        private void UpdateStatusDot()
        {
            var active = _vm.ShowActive;
            var locked = _vm.IsRunning && _vm.Locked;
            Header.StatusBrush = active
                ? new SolidColorBrush(locked ? Color.FromRgb(0x2e, 0xcc, 0x71) : Color.FromRgb(0xf5, 0xa6, 0x23))
                : (Brush)FindResource("MutedBrush");
        }

        // double click: listen to a station (tuning to its multiplex first when needed)
        private void Row_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is not DataGridRow { Item: StationRow { CanListen: true } row }) return;
            if (_vm.ListenCommand.CanExecute(row)) _vm.ListenCommand.Execute(row);
        }

        // explicit handler instead of a TwoWay binding on IsChecked: the binding never committed
        // back to the source property inside this DataGridTemplateColumn, for reasons that resisted
        // several rounds of investigation (template-column "live" binding, grid IsReadOnly, etc.) -
        // so the toggle is driven directly from code instead of relying on that commit happening.
        private void FavoriteStar_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: StationRow row }) row.IsFavorite = !row.IsFavorite;
        }
    }
}
