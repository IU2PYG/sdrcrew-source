using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Ais
{
    // AIS tab: vessel list and an OpenStreetMap with the ships, buoys and base stations heard on 161.975 / 162.025 MHz.
    public partial class AisView : UserControl
    {
        private readonly AisViewModel _vm;

        public AisView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new AisViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            Map.ItemPicked += (_, item) => _vm.Selected = item as AisVesselItem;
            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();

            // dev aid: SDRCREW_AUTOSTART=1 starts the receiver as soon as the tab is shown
            if (Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1") Loaded += (_, __) => _vm.StartCommand.Execute(null);
            // dev aid: SDRCREW_AISTEST=1 runs the simulated-signal test as soon as the tab is shown
            if (Environment.GetEnvironmentVariable("SDRCREW_AISTEST") == "1") Loaded += (_, __) => _vm.SelfTestCommand.Execute(null);
        }

        // dev aid (SDRCREW_TAB=ais SDRCREW_DEMO=1): a few made-up vessels
        public void LoadDemo() => AisDemo.Load(_vm);

        private void Fit_Click(object sender, RoutedEventArgs e) => Map.Fit();

        private void SendLog_Click(object sender, RoutedEventArgs e) =>
            _ = SDRCrew.Desktop.Infrastructure.ProblemReport.SendAsync("AIS", _vm.StatusLabel);

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AisViewModel.IsLive)) UpdateStatusDot();
            if (e.PropertyName == nameof(AisViewModel.Selected) && _vm.Selected is { MapLat: not null } s) Map.CenterOn(s.MapLat!.Value, s.MapLon!.Value, 9);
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
