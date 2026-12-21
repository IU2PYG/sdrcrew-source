using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Dv
{
    // Native replacement for the web UI's "Voce digitale" tab.
    public partial class DvView : UserControl
    {
        private readonly DvViewModel _vm;

        public DvView(ModuleManager manager)
        {
            InitializeComponent();
            var services = App.Services;
            _vm = new DvViewModel(manager, services.GetRequiredService<DmrUserDirectory>(), services.GetRequiredService<FusionRepeaterDirectory>(),
                services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();
            // dev aid: SDRCREW_DVTAB=<n> opens that inner tab (0 = Trasmissioni, 2 = Elenchi DMR)
            if (int.TryParse(System.Environment.GetEnvironmentVariable("SDRCREW_DVTAB"), out var dvTab)) DvTabs.SelectedIndex = dvTab;
            // dev aid: SDRCREW_AUTOSTART=1 starts the receiver as soon as the tab is shown
            if (System.Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1") Loaded += (_, __) => _vm.StartCommand.Execute(null);
            // memories saved here are tagged DIG; the mode is irrelevant (dsd-neo detects it), NFM is just the stored placeholder
            MemCard.Attach(() => _vm.FrequencyHz, hz => _vm.SetFrequencyFromMemory(hz), () => SDRCrew.Web.Models.DemodMode.Nfm, _ => { },
                "DIG", () => _vm.CurrentRepeaterCallsign);
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DvViewModel.StatusLabel)) UpdateStatusDot();
        }

        private void UpdateStatusDot()
        {
            var active = _vm.IsRunning || _vm.ScanRunning || _vm.SweepRunning;
            if (active)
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

        private void Vfo_UserChanged(object? sender, System.EventArgs e) => _vm.OnVfoChanged();

        // double click on a scan/sweep row = listen there
        private void Row_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is DataGridRow { Item: { } item } && _vm.TuneCommand.CanExecute(item))
            {
                if (item is ScanRow { Heard: false }) return;
                _vm.TuneCommand.Execute(item);
            }
        }
    }
}
