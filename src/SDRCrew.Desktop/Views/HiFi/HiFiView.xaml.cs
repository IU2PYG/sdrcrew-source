using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace SDRCrew.Desktop.Views.HiFi
{
    public sealed class InverseBoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is true ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    public sealed class InverseBoolConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    }

    // "Mp3" -> "MP3" for the recording-format picker, without a bespoke enum-to-string map.
    public sealed class UpperCaseConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value?.ToString()?.ToUpperInvariant() ?? "";
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    // Native replacement for the web UI's "Hi-Fi" tab: a receiver-style front panel that mirrors the source
    // currently playing (DAB station, radio, digital voice).
    public partial class HiFiView : UserControl
    {
        private static readonly Brush LedGreen = Frozen(Color.FromRgb(0x4d, 0xdb, 0x7a));
        private static readonly Brush LedAmber = Frozen(Color.FromRgb(0xff, 0xb2, 0x3f));
        private static readonly Brush LedRed = Frozen(Color.FromRgb(0xff, 0x4d, 0x3f));
        private static readonly Brush LedOff = Frozen(Color.FromRgb(0x3a, 0x14, 0x14));
        private static readonly Brush BarOn = Frozen(Color.FromRgb(0x4d, 0xdb, 0x7a));
        private static readonly Brush BarOff = Frozen(Color.FromRgb(0x24, 0x5c, 0x33));

        private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        private readonly HiFiViewModel _vm;
        private readonly DispatcherTimer _leds;

        public HiFiView()
        {
            Resources["InverseB2V"] = new InverseBoolToVisibilityConverter();
            Resources["InverseBool"] = new InverseBoolConverter();
            Resources["UpperCase"] = new UpperCaseConverter();
            InitializeComponent();
            _vm = new HiFiViewModel(Dispatcher);
            DataContext = _vm;
            _vm.PropertyChanged += OnViewModelChanged;
            RecDeck.Clicked += (_, __) => _vm.RecordCommand.Execute(null);

            _leds = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, __) => UpdateLeds(), Dispatcher);
            Loaded += (_, __) => { _leds.Start(); UpdateLeds(); UpdateSignalBars(); };
            Unloaded += (_, __) => _leds.Stop();
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(HiFiViewModel.SignalBars)) UpdateSignalBars();
        }

        private void UpdateSignalBars()
        {
            var lit = _vm.SignalBars ?? 0;
            for (var i = 0; i < SignalBars.Children.Count; i++)
            {
                if (SignalBars.Children[i] is not Rectangle bar) continue;
                var on = i < lit;
                bar.Fill = on ? BarOn : BarOff;
                bar.Effect = on ? new DropShadowEffect { Color = Color.FromRgb(0x4d, 0xdb, 0x7a), BlurRadius = 4, ShadowDepth = 0, Opacity = 1 } : null;
            }
        }

        private void UpdateLeds()
        {
            SetLed(LedStereo, _vm.Stereo, LedGreen);
            SetLed(LedLock, _vm.HasSource && _vm.Locked, LedAmber);
            SetLed(LedClip, VuLeft.Clipping || VuRight.Clipping, LedRed);
        }

        private static void SetLed(Ellipse led, bool on, Brush color)
        {
            led.Fill = on ? color : LedOff;
            led.Effect = on ? new DropShadowEffect { Color = ((SolidColorBrush)color).Color, BlurRadius = 8, ShadowDepth = 0, Opacity = 1 } : null;
        }

        // ----- scrolling ticker: text that doesn't fit scrolls right-to-left, short text stays put -----
        private void TickerHost_SizeChanged(object sender, SizeChangedEventArgs e) => RestartTicker();
        private void TickerText_SizeChanged(object sender, SizeChangedEventArgs e) => RestartTicker();

        private void RestartTicker()
        {
            if (TickerHost == null || TickerText == null) return;
            TickerShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
            var host = TickerHost.ActualWidth;
            var text = TickerText.ActualWidth;
            if (host <= 0 || text <= host)
            {
                TickerShift.X = 0;
                return;
            }
            const double pixelsPerSecond = 60;
            var animation = new DoubleAnimation(host, -text, TimeSpan.FromSeconds((host + text) / pixelsPerSecond))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            TickerShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, animation);
        }
    }
}
