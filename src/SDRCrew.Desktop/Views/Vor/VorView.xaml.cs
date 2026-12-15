using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Vor
{
    public partial class VorView : UserControl
    {
        private readonly VorViewModel _vm;

        public VorView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new VorViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            ColKind.Header = _vm.ColKindText; ColIdent.Header = _vm.ColIdentText; ColReading.Header = _vm.ColReadingText; ColLevel.Header = _vm.ColLevelText;
            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();
            var demo = System.Environment.GetEnvironmentVariable("SDRCREW_VORDEMO");
            if (!string.IsNullOrEmpty(demo)) Loaded += (_, __) => _vm.Demo(demo);
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(VorViewModel.IsLive)) UpdateStatusDot();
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
