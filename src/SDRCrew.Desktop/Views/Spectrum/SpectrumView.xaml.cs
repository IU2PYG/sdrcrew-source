using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Desktop.Views.Radio;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Spectrum
{
    // null/non-null -> Visibility, for the SSTV panel's live-vs-gallery-selection toggle.
    public sealed class NullToVisibilityConverter : IValueConverter
    {
        public bool Invert { get; set; }
        public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
        {
            var isNull = value == null;
            return (isNull != Invert) ? Visibility.Visible : Visibility.Collapsed;
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    // DigitalMode -> the name shown in the mode list ("Q65-30A", "FT8"...).
    public sealed class DigitalModeNameConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
            value is SDRCrew.Web.Models.DigitalMode m ? SDRCrew.Web.Models.DigitalModeInfo.DisplayName(m) : "";
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    // Native replacement for the web UI's "Spettro" tab.
    public partial class SpectrumView : UserControl
    {
        private readonly SpectrumViewModel _vm;

        public SpectrumView(ModuleManager manager)
        {
            Resources.Add("InverseBool", new InverseBoolConverter());
            Resources.Add("DigitalModeName", new DigitalModeNameConverter());
            Resources.Add("NullToVisibility", new NullToVisibilityConverter());
            Resources.Add("NullToVisibilityInverse", new NullToVisibilityConverter { Invert = true });
            InitializeComponent();
            _vm = new SpectrumViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            _vm.MarkersChanged += m => Dispatcher.BeginInvoke(() => Pan.Markers = m);
            _vm.TuneRequested += hz => Dispatcher.BeginInvoke(() => Vfo.TuneTo(hz));
            // dev aid: SDRCREW_AUTOSTART=1 starts the receiver as soon as the tab is shown (screenshots and UI tests)
            if (Environment.GetEnvironmentVariable("SDRCREW_AUTOSTART") == "1") Loaded += async (_, __) => { await System.Threading.Tasks.Task.Delay(4000); _vm.StartCommand.Execute(null); if (Environment.GetEnvironmentVariable("SDRCREW_DIG") == "1") { await System.Threading.Tasks.Task.Delay(3000); _vm.DigitalVoiceOn = true; } };   // SDRCREW_DIG=1: also switch the digital voice mode on   // after the dongle list is there
            // dev aid: SDRCREW_DISPLAY=digitale|mappa|statistiche|sstv|modi opens the decoders' window on that panel as soon as the tab is shown
            if (Enum.TryParse<SdrDisplayMode>(Environment.GetEnvironmentVariable("SDRCREW_DISPLAY"), true, out var startPanel))
                Loaded += (_, __) =>
                {
                    OpenDigital_Click(this, new RoutedEventArgs()); DigitalHub.Shared.DisplayMode = startPanel;
                    // dev aid: SDRCREW_MODE=<mode id> (dsc, navtex...) picks the decoder of the Modi panel
                    if (Environment.GetEnvironmentVariable("SDRCREW_MODE") is { Length: > 0 } modeId && System.Linq.Enumerable.FirstOrDefault(SDRCrew.Web.Services.Modes.ModeCatalog.All, m => m.Id == modeId) is { } mi)
                        DigitalHub.Shared.SelectedModeInfo = mi;
                };

            Vfo.LoadSlots(_vm.Settings.SlotAHz, _vm.Settings.SlotBHz, _vm.Settings.ActiveSlot);
            MemCard.Attach(() => _vm.FrequencyHz, hz => Vfo.TuneTo(hz), () => _vm.Mode, m => _vm.Mode = m,
                getDigital: () => _vm.DigitalVoiceOn, setDigital: on => _vm.DigitalVoiceOn = on);

            _vm.RowReady += Pan.PushRow;
            _vm.Cleared += Pan.Reset;
            _vm.RowReady += PassView.PushRow;
            _vm.Cleared += PassView.Reset;
            PassView.EdgeDragged += _vm.SetPassbandEdge;
            // Panadapter.FrequencyAt() already snaps to its own StepHz (bound to the same VfoSmallStepHz
            // as the step dropdown) before raising TuneRequested - a second snap here used to exist
            // (SpectrumViewModel.Snap(), now removed) but re-snapped with the exact same step, so it was
            // a no-op that only made "where a click lands" look like it involved two different steps.
            Pan.TuneRequested += Vfo.TuneTo;

            _vm.PropertyChanged += OnViewModelChanged;
            // the receiver list is read again whenever the tab is shown, and twice after start-up if no RTL dongle was in it
            IsVisibleChanged += (_, e) => { if (e.NewValue is true) _vm.RefreshDevices(); };
            var retry = 0;
            var retryTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            retryTimer.Tick += (_, __) =>
            {
                if (++retry > 2 || !_vm.NoRtlListed) { retryTimer.Stop(); return; }
                _vm.RefreshDevices();
            };
            Loaded += (_, __) => retryTimer.Start();
            UpdateStatusDot();

            // dev aid: SDRCREW_TRANSCRIBE=1 turns the transcription on from the start
            if (Environment.GetEnvironmentVariable("SDRCREW_TRANSCRIBE") == "1") { if (Environment.GetEnvironmentVariable("SDRCREW_TRANSCRIBE_LANG") is { Length: > 0 } lg) _vm.Transcript.Language = lg; _vm.Transcript.Enabled = true; }

            // UI-test hook: SDRCREW_IQFILE=<recording.wav> plays that IQ recording as soon as the tab is shown.
            var iq = Environment.GetEnvironmentVariable("SDRCREW_IQFILE");
            if (!string.IsNullOrEmpty(iq)) Loaded += (_, __) => _vm.PlayIqFile(iq);
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SpectrumViewModel.IsRunning)) UpdateStatusDot();
            if (e.PropertyName == nameof(SpectrumViewModel.SquelchOpen)) UpdateSquelchLed();
        }

        private void UpdateSquelchLed()
        {
            var on = _vm.IsRunning && _vm.SquelchPercent > 0 && _vm.SquelchOpen;
            SquelchLed.Fill = on ? (Brush)FindResource("GreenBrush") : (Brush)FindResource("MutedBrush");
        }

        private void UpdateStatusDot()
        {
            Header.StatusBrush = (Brush)FindResource(_vm.IsRunning ? "GreenBrush" : "MutedBrush");
        }

        /// <summary>Tune to a frequency asked for by another tab (the signal database): the mode first, then the VFO, which retunes the receiver if it runs.</summary>
        public void TuneFromElsewhere(long hz, SDRCrew.Web.Models.DemodMode? mode)
        {
            if (mode is { } m) _vm.Mode = m;
            Vfo.TuneTo(hz);
        }

        private void ShiftSlider_Wheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            // one notch = 10 Hz (100 Hz with Shift): the slider itself moves in steps too big for a narrow signal
            var notches = e.Delta > 0 ? 1 : -1;
            _vm.ShiftWheel(notches, (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0);
            e.Handled = true;
        }

        private void IqSeek_Down(object sender, System.Windows.Input.MouseButtonEventArgs e) => _vm.BeginSeek();
        private void IqSeek_Up(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
            Dispatcher.BeginInvoke(() => _vm.EndSeek(IqSeek.Value), System.Windows.Threading.DispatcherPriority.Input);

        private bool _measuring;

        private async void Identify_Click(object sender, RoutedEventArgs e)
        {
            if (_measuring) return;
            _measuring = true;
            var btn = sender as System.Windows.Controls.Button;
            var old = btn?.Content;
            try
            {
                if (btn != null && _vm.IsRunning) btn.Content = SDRCrew.Web.Loc.T("Misuro…", "Measuring…");
                var meas = _vm.IsRunning ? await _vm.MeasureSignalAsync() : null;
                (Application.Current.MainWindow as MainWindow)?.ShowSignalId(_vm.FrequencyHz / 1e6, _vm.BandwidthHz, meas);
            }
            finally { if (btn != null) btn.Content = old; _measuring = false; }
        }

        private bool _saving;

        private async void SaveSample_Click(object sender, RoutedEventArgs e)
        {
            if (_saving || !_vm.IsRunning) return;
            var label = AskLabel();
            if (string.IsNullOrWhiteSpace(label)) return;
            _saving = true;
            var btn = sender as System.Windows.Controls.Button;
            var old = btn?.Content;
            try
            {
                if (btn != null) btn.Content = SDRCrew.Web.Loc.T("Registro 5 s…", "Recording 5 s…");
                var name = await _vm.SaveSampleAsync(label.Trim());
                MessageBox.Show(Window.GetWindow(this), name == null ? SDRCrew.Web.Loc.T("Registrazione non riuscita (ricevitore fermo?).", "Recording failed (receiver stopped?).")
                    : SDRCrew.Web.Loc.T($"Salvato: {name}{Environment.NewLine}Cartella: {SDRCrew.Web.Services.SigId.SignalSampleStore.Folder}", $"Saved: {name}{Environment.NewLine}Folder: {SDRCrew.Web.Services.SigId.SignalSampleStore.Folder}"), "SDRCrew");
            }
            finally { if (btn != null) btn.Content = old; _saving = false; }
        }

        /// <summary>A small window asking what the signal is. Nothing leaves the computer.</summary>
        private string? AskLabel()
        {
            var box = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 8, 0, 12), MinWidth = 320 };
            var ok = new System.Windows.Controls.Button { Content = "OK", IsDefault = true, Padding = new Thickness(18, 4, 18, 4), Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new System.Windows.Controls.Button { Content = SDRCrew.Web.Loc.T("Annulla", "Cancel"), IsCancel = true, Padding = new Thickness(18, 4, 18, 4) };
            var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new System.Windows.Controls.TextBlock { Text = SDRCrew.Web.Loc.T("Che segnale è? (verranno salvati 5 secondi di segnale grezzo sul tuo PC, senza inviare nulla)", "What signal is it? (5 seconds of raw signal will be saved on your PC, nothing is sent)"), TextWrapping = TextWrapping.Wrap, MaxWidth = 380 });
            panel.Children.Add(box);
            var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            row.Children.Add(ok); row.Children.Add(cancel); panel.Children.Add(row);
            var win = new Window { Title = SDRCrew.Web.Loc.T("Salva come esempio", "Save as example"), Content = panel, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner };
            ok.Click += (_, __) => win.DialogResult = true;
            box.Loaded += (_, __) => box.Focus();
            return win.ShowDialog() == true ? box.Text : null;
        }

        private void OpenDigital_Click(object sender, RoutedEventArgs e)
        {
            try { DigitalWindow.Open(_vm, Window.GetWindow(this)); }
            catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.ToString(), "SDRCrew"); }
        }

        private void Vfo_UserChanged(object? sender, EventArgs e) => _vm.OnVfoChanged(Vfo.SlotAHz, Vfo.SlotBHz, Vfo.ActiveSlot);
    }
}
