using System;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Desktop.Views.Radio;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Milsat
{
    // Milsat UHF tab: listening to the FM transponders of the old US UHF military satellites (receive only).
    public partial class MilsatView : UserControl
    {
        private readonly MilsatViewModel _vm;

        public MilsatView(ModuleManager manager)
        {
            Resources.Add("InverseBool", new InverseBoolConverter());
            InitializeComponent();
            _vm = new MilsatViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            _vm.PropertyChanged += OnViewModelChanged;
            Panorama.Band = _vm.Band;
            Panorama.Describe = _vm.DescribeFrequency;
            Panorama.TuneRequested += hz => _vm.UserTune(hz);
            UpdateStatusDot();
            // dev aid: SDRCREW_MILSATSWEEP=<seconds> starts the receiver and the band sweep, and stops the sweep after that long
            if (int.TryParse(Environment.GetEnvironmentVariable("SDRCREW_MILSATSWEEP"), out var sweepSeconds) && sweepSeconds > 0)
                Loaded += async (_, __) =>
                {
                    await System.Threading.Tasks.Task.Delay(5000);
                    _vm.ToggleScanCommand.Execute(null);
                    await System.Threading.Tasks.Task.Delay(sweepSeconds * 1000);
                    if (_vm.Scanning) _vm.ToggleScanCommand.Execute(null);
                };
            // dev aid: SDRCREW_MILSATPAUSE=<seconds> presses Pause that long after the page is shown (the sweep starts after 5 s with SDRCREW_MILSATSWEEP)
            if (int.TryParse(Environment.GetEnvironmentVariable("SDRCREW_MILSATPAUSE"), out var pauseAfter) && pauseAfter > 0)
                Loaded += async (_, __) => { await System.Threading.Tasks.Task.Delay(pauseAfter * 1000); if (_vm.PauseCommand.CanExecute(null)) _vm.PauseCommand.Execute(null); };

            // dev aid: SDRCREW_MILSATSCROLL=<pixels> scrolls the page down that far a few seconds after it is shown (for screenshots)
            if (double.TryParse(Environment.GetEnvironmentVariable("SDRCREW_MILSATSCROLL"), out var scrollPx) && scrollPx > 0)
                Loaded += async (_, __) => { await System.Threading.Tasks.Task.Delay(15000); MainScroll.ScrollToVerticalOffset(scrollPx); };

            // dev aid: SDRCREW_MILSATREC=<seconds> listens that long with automatic recording on, then stops
            if (int.TryParse(Environment.GetEnvironmentVariable("SDRCREW_MILSATREC"), out var recSeconds) && recSeconds > 0)
                Loaded += async (_, __) =>
                {
                    await System.Threading.Tasks.Task.Delay(3000);
                    if (Environment.GetEnvironmentVariable("SDRCREW_MILSATNOAUTO") != "1") { _vm.AutoRecord = true; _vm.SquelchPercent = 1; }
                    _vm.StartCommand.Execute(null);
                    await System.Threading.Tasks.Task.Delay(recSeconds * 1000);
                    _vm.StopCommand.Execute(null);
                };
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MilsatViewModel.IsRunning)) UpdateStatusDot();
        }

        private void UpdateStatusDot()
        {
            if (_vm.IsRunning)
            {
                StatusDot.Fill = (Brush)FindResource("GreenBrush");
                StatusDot.Effect = new DropShadowEffect { Color = Color.FromRgb(0x2e, 0xcc, 0x71), BlurRadius = 8, ShadowDepth = 0, Opacity = 0.9 };
                SquelchLed.Fill = (Brush)FindResource("GreenBrush");
            }
            else
            {
                StatusDot.Fill = (Brush)FindResource("MutedBrush");
                StatusDot.Effect = null;
                SquelchLed.Fill = (Brush)FindResource("MutedBrush");
            }
        }

        private void Vfo_UserChanged(object? sender, EventArgs e) => _vm.OnVfoChanged(Vfo.SlotAHz, Vfo.SlotBHz, Vfo.ActiveSlot);
    }
}
