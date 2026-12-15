using System;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Sonde
{
    // Radiosonde tab: weather balloons (RS41, DFM, M10/M20, iMet-4, LMS6, Meisei, GTH3) on 400-406 MHz.
    public partial class SondeView : UserControl
    {
        private readonly SondeViewModel _vm;

        public SondeView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new SondeViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            Map.ItemPicked += (_, item) => { if (item is SondeItem s) _vm.Selected = s; };
            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();

            // dev aid: SDRCREW_AUTOSTART=1 starts the receiver as soon as the tab is shown
            if (Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1") Loaded += (_, __) => _vm.StartCommand.Execute(null);
        }

        public void LoadDemo() => _vm.LoadDemo();

        private void Fit_Click(object sender, System.Windows.RoutedEventArgs e) => Map.Fit();

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SondeViewModel.IsLive)) UpdateStatusDot();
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
