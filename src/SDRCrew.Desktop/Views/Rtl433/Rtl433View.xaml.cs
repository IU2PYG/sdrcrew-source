using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Rtl433
{
    public class InverseBoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is true ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    // Native replacement for the web UI's "433 MHz" tab, laid out like the earlier standalone
    // 433/868 MHz Signal Decoder (sensor list on the left, detail cards + chart on the right).
    public partial class Rtl433View : UserControl
    {
        private readonly Rtl433ViewModel _vm;

        public Rtl433View(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new Rtl433ViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;

            _vm.PropertyChanged += OnViewModelChanged;
            _vm.LogLines.CollectionChanged += OnLogChanged;
            UpdateStatusDot();
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Rtl433ViewModel.IsLive)) UpdateStatusDot();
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

        private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action != NotifyCollectionChangedAction.Add || !_vm.LogOpen || LogList.Items.Count == 0) return;
            LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
        }

        private void LogHeader_Click(object sender, MouseButtonEventArgs e) => _vm.LogOpen = !_vm.LogOpen;
    }
}
