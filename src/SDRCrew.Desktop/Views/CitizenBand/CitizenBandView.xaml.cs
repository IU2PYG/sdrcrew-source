using System;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Desktop.Views.Radio;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.CitizenBand
{
    public partial class CitizenBandView : UserControl
    {
        private readonly CitizenBandViewModel _vm;

        public CitizenBandView(ModuleManager manager)
        {
            Resources.Add("InverseBool", new InverseBoolConverter());
            InitializeComponent();
            _vm = new CitizenBandViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;

            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(CitizenBandViewModel.IsRunning)) UpdateStatusDot();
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
