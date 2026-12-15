using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using SDRCrew.Web.Models;

namespace SDRCrew.Desktop.Views.Kiwi
{
    public partial class KiwiView : UserControl
    {
        private readonly KiwiViewModel _vm;

        public KiwiView()
        {
            Resources.Add("DigitalModeName", new SDRCrew.Desktop.Views.Spectrum.DigitalModeNameConverter());
            InitializeComponent();
            _vm = new KiwiViewModel(Dispatcher);
            DataContext = _vm;

            _vm.RowReady += row => Pan.PushRow(row);
            _vm.ZoomChanged += () => Pan.Reset();
            Pan.TuneRequested += hz => _vm.TuneToHz(hz);
            MemCard.Attach(() => _vm.FrequencyHz, hz => _vm.TuneToHz(hz), () => DemodModeFor(_vm.Mode.Id), m => _vm.Mode = KiwiModeFor(m));
            _vm.PropertyChanged += OnViewModelChanged;
            _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(KiwiViewModel.Password)) SyncPasswordBox(); };
            Loaded += (_, __) => SyncPasswordBox();
            UpdateStatusDot();
            // dev aid: SDRCREW_KIWI_SUB=decoder|sstv opens the digital-modes window on that panel without connecting (UI screenshots)
            var sub = Environment.GetEnvironmentVariable("SDRCREW_KIWI_SUB");
            if (!string.IsNullOrEmpty(sub)) Loaded += (_, __) =>
            {
                OpenDigital_Click(this, new System.Windows.RoutedEventArgs());
                SDRCrew.Desktop.Views.Spectrum.DigitalHub.Shared.DisplayMode = sub == "sstv" ? SDRCrew.Desktop.Views.Spectrum.SdrDisplayMode.Sstv : SDRCrew.Desktop.Views.Spectrum.SdrDisplayMode.Digitale;
            };
            // dev aid: SDRCREW_KIWI=host:port connects as soon as the tab is shown
            var dev = Environment.GetEnvironmentVariable("SDRCREW_KIWI");
            if (!string.IsNullOrEmpty(dev)) Loaded += (_, __) =>
            {
                _vm.Address = dev; _vm.ConnectCommand.Execute(null);
                if (Environment.GetEnvironmentVariable("SDRCREW_KIWI_DECODE") == "1")
                {
                    var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                    t.Tick += (_, ___) => { t.Stop(); OpenDigital_Click(this, new System.Windows.RoutedEventArgs()); };
                    t.Start();
                }
            };
        }

        // The shared Memorie card stores DemodMode (same as Scanner/SDR); KiwiSDR's own modes are a short
        // string id instead, so a saved memory's mode is translated across this one narrow seam. Kiwi has
        // no wideband-FM or sync-AM mode, so Wfm/AmSync fold onto the closest equivalent.
        private static DemodMode DemodModeFor(string kiwiModeId) => kiwiModeId switch
        {
            "usb" => DemodMode.Usb,
            "lsb" => DemodMode.Lsb,
            "cw" => DemodMode.Cw,
            "nbfm" => DemodMode.Nfm,
            _ => DemodMode.Am, // "am", "amn"
        };

        private static KiwiMode KiwiModeFor(DemodMode mode)
        {
            var id = mode switch
            {
                DemodMode.Usb => "usb",
                DemodMode.Lsb => "lsb",
                DemodMode.Cw => "cw",
                DemodMode.Nfm or DemodMode.Wfm => "nbfm",
                _ => "am", // Am, AmSync
            };
            return KiwiViewModel.Modes.FirstOrDefault(m => m.Id == id) ?? KiwiViewModel.Modes[0];
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(KiwiViewModel.IsConnected))
            {
                if (!_vm.IsConnected) Pan.Reset();
                UpdateStatusDot();
            }
        }

        private void UpdateStatusDot()
        {
            Header.StatusBrush = (Brush)FindResource(_vm.IsConnected ? "GreenBrush" : "MutedBrush");
        }

        private void Stations_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if ((sender as ListBox)?.SelectedItem is KiwiStationRow row && _vm.ConnectStationCommand.CanExecute(row))
                _vm.ConnectStationCommand.Execute(row);
        }

        private void AddressBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && _vm.ConnectCommand.CanExecute(null)) _vm.ConnectCommand.Execute(null);
        }

        private void FrequencyBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            Keyboard.ClearFocus();   // LostFocus commits the typed frequency
            Pan.Focus();
        }

        private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e) => _vm.Password = ((PasswordBox)sender).Password;

        // the saved password of a receiver is put back in the box (a PasswordBox cannot be bound)
        private void SyncPasswordBox()
        {
            if (PasswordBox.Password != _vm.Password) PasswordBox.Password = _vm.Password;
        }

        private void OpenDigital_Click(object sender, System.Windows.RoutedEventArgs e) =>
            SDRCrew.Desktop.Views.Spectrum.DigitalWindow.Open((SDRCrew.Desktop.Views.Spectrum.IDecodeSource)DataContext, System.Windows.Window.GetWindow(this));
    }
}
