using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Radio
{
    public class InverseBoolConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    }

    // Native replacement for the web UI's "Radio" tab.
    public partial class RadioView : UserControl
    {
        private readonly RadioViewModel _vm;

        public RadioView(ModuleManager manager)
        {
            Resources.Add("InverseBool", new InverseBoolConverter());
            InitializeComponent();
            _vm = new RadioViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            // dev aid: SDRCREW_AUTOSTART=1 starts the receiver as soon as the tab is shown (screenshots and UI tests)
            if (Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1") Loaded += async (_, __) => { await System.Threading.Tasks.Task.Delay(4000); _vm.StartCommand.Execute(null); };   // after the dongle list is there

            // restore the VFO memory (A/B) before the first user action
            static long Fm(long hz) => Math.Clamp(hz, RadioViewModel.MinFrequencyHz, RadioViewModel.MaxFrequencyHz);
            Vfo.LoadSlots(Fm(_vm.Settings.SlotAHz), Fm(_vm.Settings.SlotBHz), _vm.Settings.ActiveSlot);

            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(RadioViewModel.IsRunning)) UpdateStatusDot();
        }

        private void UpdateStatusDot()
        {
            if (_vm.IsRunning)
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

        private void Vfo_UserChanged(object? sender, EventArgs e) => _vm.OnVfoChanged(Vfo.SlotAHz, Vfo.SlotBHz, Vfo.ActiveSlot);
    }
}
