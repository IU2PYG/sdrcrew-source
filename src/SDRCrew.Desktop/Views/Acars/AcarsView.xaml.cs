using System;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Acars
{
    // ACARS tab: aircraft data-link messages (flight reports, weather requests, gate and maintenance messages) from the
    // VHF channels, decoded live.
    public partial class AcarsView : UserControl
    {
        private readonly AcarsViewModel _vm;

        public AcarsView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new AcarsViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();

            // dev aid: SDRCREW_AUTOSTART=1 starts the receiver as soon as the tab is shown
            if (Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1") Loaded += (_, __) => _vm.StartCommand.Execute(null);
        }

        public void LoadDemo() => _vm.LoadDemo();

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AcarsViewModel.IsLive)) UpdateStatusDot();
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
