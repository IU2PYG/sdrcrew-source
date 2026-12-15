using System;
using System.Collections.Specialized;
using Microsoft.Extensions.DependencyInjection;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Lora
{
    // Experimental LoRa panel: preset picker, frame table, raw payload and the diagnostic log.
    public partial class LoraView : UserControl
    {
        private readonly LoraViewModel _vm;

        public LoraView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new LoraViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;

            _vm.PropertyChanged += OnViewModelChanged;
            _vm.LogLines.CollectionChanged += OnLogChanged;
            UpdateStatusDot();
            if (Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1") Loaded += (_, __) => _vm.StartCommand.Execute(null);
        }

        public void LoadDemo() => _vm.LoadDemo();

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LoraViewModel.IsLive)) UpdateStatusDot();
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
