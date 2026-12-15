using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Aprs
{
    // APRS tab: amateur-radio position reports on VHF (144.800 MHz in Europe) as a station list and a map.
    public partial class AprsView : UserControl
    {
        private readonly AprsViewModel _vm;

        public AprsView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new AprsViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            Map.ItemPicked += (_, item) => _vm.SelectedStation = item as AprsStation;
            _vm.CenterRequested += s => Map.CenterOn(s.Latitude!.Value, s.Longitude!.Value, 9);
            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();

            // dev aid: SDRCREW_AUTOSTART=1 starts the receiver as soon as the tab is shown
            if (Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1") Loaded += (_, __) => _vm.StartCommand.Execute(null);
        }

        public void LoadDemo() => _vm.LoadDemo();

        private void Fit_Click(object sender, RoutedEventArgs e) => Map.Fit();

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AprsViewModel.IsLive)) UpdateStatusDot();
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
    }
}
