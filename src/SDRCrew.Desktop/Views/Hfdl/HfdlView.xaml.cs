using System;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Hfdl
{
    // HFDL tab: airliner HF data link, decoded natively.
    public partial class HfdlView : UserControl
    {
        private readonly HfdlViewModel _vm;

        public HfdlView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new HfdlViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();

            // dev aid: SDRCREW_AUTOSTART=1 starts the receiver as soon as the tab is shown
            if (Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1") Loaded += (_, __) => _vm.StartCommand.Execute(null);
        }

        public void LoadDemo() => _vm.LoadDemo();

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(HfdlViewModel.IsLive)) UpdateStatusDot();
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
