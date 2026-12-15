using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Controls
{
    // Compact "frequency + S-meter" readout for a tab's top bar, so every receiving tab shows where the dongle is tuned and
    // how strong the signal is. It needs nothing from the tab's view model: it finds the dongle the tab's module holds
    // (ModuleManager's claims, or an explicit DeviceIndex for the tabs that don't claim through it) and reads the level the
    // hub measures on that dongle's IQ stream (RtlTcpHub.GetReading) - so it also works when the tab hands the IQ to an
    // external decoder. The level is an estimate (the RTL-SDR isn't calibrated), same convention as the SDR tab's S-meter.
    // What the hub measures on a tab's dongle, turned into dBm / S-units: shared by the compact readout and the analogue S-meter card.
    public readonly record struct ReceiverReading(bool Active, double FrequencyHz, double Dbm, double S9Dbm, bool Approximate, bool AtLimit);

    public static class ReceiverLevel
    {
        private static ModuleManager? _manager;

        public static int ResolveDevice(ModuleKind? module, int deviceIndex)
        {
            if (deviceIndex >= 0) return deviceIndex;
            if (module is not { } kind) return -1;
            _manager ??= App.Services?.GetService<ModuleManager>();
            return _manager == null ? -1 : _manager.ActiveDevice(kind);
        }

        public static ReceiverReading Measure(ModuleKind? module, int deviceIndex, bool wholePassband, double frequencyOffsetHz)
        {
            var device = ResolveDevice(module, deviceIndex);
            var r = device >= 0 ? RtlTcpHub.Instance.GetReading(device) : null;
            if (r == null) return new ReceiverReading(false, 0, -150, -93, false, false);

            // The channel is not at the dongle's centre when the tab tunes away from it (TETRA +500 kHz, APRS +100 kHz, dsd-neo a quarter of
            // its capture rate): measure where the channel really is, or the meter reads the empty centre and shows S2 on a strong signal.
            var offset = frequencyOffsetHz;
            if (module == ModuleKind.DigitalVoice && _manager?.DigitalVoice is { IsRunning: true } dv && dv.FrequencyHz > 0)
                offset = dv.FrequencyHz - r.CenterHz;
            var dbfs = wholePassband ? r.TotalDbfs : r.ChannelDbfsAt(offset);
            var gain = SDRCrew.Desktop.Infrastructure.SignalGain.Effective(device, r.DirectSampling, r.GainAuto, r.GainTenthsDb / 10.0);
            var dbm = SDRCrew.Desktop.Infrastructure.SignalGain.Dbm(device, dbfs, wholePassband ? r.SampleRate : 25_000, r.SampleRate, gain, out var atLimit);
            var s9 = r.CenterHz >= 30_000_000 ? -93 : -73;
            var approx = r.GainAuto && r.DirectSampling == 0 && !SDRCrew.Web.Services.Sdrplay.SdrplayStages.IsSdrplayIndex(device);
            return new ReceiverReading(true, r.CenterHz + offset, dbm, s9, approx, atLimit);
        }
    }

    // The analogue S-meter card for the tabs whose view model has no signal level of its own: it reads the same hub measurement as ReceiverReadout.
    public class ReceiverSMeterCard : SMeterCard
    {
        public static readonly DependencyProperty ModuleProperty = DependencyProperty.Register(nameof(Module), typeof(ModuleKind?), typeof(ReceiverSMeterCard), new PropertyMetadata(null));
        public static readonly DependencyProperty DeviceIndexProperty = DependencyProperty.Register(nameof(DeviceIndex), typeof(int), typeof(ReceiverSMeterCard), new PropertyMetadata(-1));
        public static readonly DependencyProperty WholePassbandProperty = DependencyProperty.Register(nameof(WholePassband), typeof(bool), typeof(ReceiverSMeterCard), new PropertyMetadata(false));
        public static readonly DependencyProperty FrequencyOffsetHzProperty = DependencyProperty.Register(nameof(FrequencyOffsetHz), typeof(double), typeof(ReceiverSMeterCard), new PropertyMetadata(0.0));
        public ModuleKind? Module { get => (ModuleKind?)GetValue(ModuleProperty); set => SetValue(ModuleProperty, value); }
        public int DeviceIndex { get => (int)GetValue(DeviceIndexProperty); set => SetValue(DeviceIndexProperty, value); }
        public bool WholePassband { get => (bool)GetValue(WholePassbandProperty); set => SetValue(WholePassbandProperty, value); }
        public double FrequencyOffsetHz { get => (double)GetValue(FrequencyOffsetHzProperty); set => SetValue(FrequencyOffsetHzProperty, value); }

        private readonly DispatcherTimer _timer;

        public ReceiverSMeterCard()
        {
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, __) => Tick(), Dispatcher);
            Loaded += (_, __) => { _timer.Start(); Tick(); };
            Unloaded += (_, __) => _timer.Stop();
        }

        private void Tick()
        {
            var m = ReceiverLevel.Measure(Module, DeviceIndex, WholePassband, FrequencyOffsetHz);
            Active = m.Active; Dbm = m.Dbm; S9Dbm = m.S9Dbm; Approximate = m.Approximate;
        }
    }

    public class ReceiverReadout : UserControl
    {
        private const double FullScaleDbmAtZeroGain = -45, AssumedAgcGainDb = 30;

        public static readonly DependencyProperty ModuleProperty = DependencyProperty.Register(
            nameof(Module), typeof(ModuleKind?), typeof(ReceiverReadout), new PropertyMetadata(null));
        public static readonly DependencyProperty DeviceIndexProperty = DependencyProperty.Register(
            nameof(DeviceIndex), typeof(int), typeof(ReceiverReadout), new PropertyMetadata(-1));
        public static readonly DependencyProperty WholePassbandProperty = DependencyProperty.Register(
            nameof(WholePassband), typeof(bool), typeof(ReceiverReadout), new PropertyMetadata(false));
        public static readonly DependencyProperty ShowFrequencyProperty = DependencyProperty.Register(
            nameof(ShowFrequency), typeof(bool), typeof(ReceiverReadout), new PropertyMetadata(true, (d, _) => ((ReceiverReadout)d).ApplyVisibility()));

        public static readonly DependencyProperty FrequencyOffsetHzProperty = DependencyProperty.Register(
            nameof(FrequencyOffsetHz), typeof(double), typeof(ReceiverReadout), new PropertyMetadata(0.0));
        /// <summary>Tabs that tune the dongle away from the channel (to keep the DC spike off it) and shift the channel back in software:
        /// the distance between the dongle's centre and the channel, added to the frequency shown (APRS: +100 kHz).</summary>
        public double FrequencyOffsetHz { get => (double)GetValue(FrequencyOffsetHzProperty); set => SetValue(FrequencyOffsetHzProperty, value); }

        public ModuleKind? Module { get => (ModuleKind?)GetValue(ModuleProperty); set => SetValue(ModuleProperty, value); }
        /// <summary>Dongle to read when the tab does not claim it through ModuleManager (-1 = use Module).</summary>
        public int DeviceIndex { get => (int)GetValue(DeviceIndexProperty); set => SetValue(DeviceIndexProperty, value); }
        /// <summary>Wideband tabs (ADS-B, DAB, several channels at once): read the whole passband, not the tuned channel.</summary>
        public bool WholePassband { get => (bool)GetValue(WholePassbandProperty); set => SetValue(WholePassbandProperty, value); }
        public bool ShowFrequency { get => (bool)GetValue(ShowFrequencyProperty); set => SetValue(ShowFrequencyProperty, value); }

        private readonly Border _freqBox = new();
        private readonly TextBlock _freq = new();
        private readonly MiniBar _bar = new();
        private readonly TextBlock _reading = new();
        private readonly DispatcherTimer _timer;
        public ReceiverReadout()
        {
            _freq.FontFamily = new FontFamily("Segoe UI");
            _freq.FontSize = 20;
            _freq.FontWeight = FontWeights.Bold;
            _freq.VerticalAlignment = VerticalAlignment.Center;
            var unit = new TextBlock { Text = "MHz", FontSize = 11, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(6, 0, 0, 3) };
            unit.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            var freqRow = new StackPanel { Orientation = Orientation.Horizontal };
            freqRow.Children.Add(_freq);
            freqRow.Children.Add(unit);
            _freqBox.Child = freqRow;
            _freqBox.Background = Brushes.Black;
            _freqBox.BorderThickness = new Thickness(1);
            _freqBox.CornerRadius = new CornerRadius(8);
            _freqBox.Padding = new Thickness(10, 1, 10, 1);
            _freqBox.Margin = new Thickness(0, 0, 10, 0);
            _freqBox.SetResourceReference(Border.BorderBrushProperty, "BorderBrush2");

            _reading.FontFamily = new FontFamily("Consolas");
            _reading.FontWeight = FontWeights.Bold;
            _reading.FontSize = 14;
            _reading.Margin = new Thickness(8, 0, 0, 0);
            _reading.VerticalAlignment = VerticalAlignment.Center;
            _reading.MinWidth = 52;

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(_freqBox);
            row.Children.Add(_bar);
            row.Children.Add(_reading);
            Content = row;
            VerticalAlignment = VerticalAlignment.Center;
            Margin = new Thickness(0, 0, 10, 0);
            SetActive(false, "", -150, -93, false);

            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, __) => Tick(), Dispatcher);
            Loaded += (_, __) => { ApplyVisibility(); _timer.Start(); Tick(); };
            Unloaded += (_, __) => _timer.Stop();
        }

        private void ApplyVisibility() => _freqBox.Visibility = ShowFrequency ? Visibility.Visible : Visibility.Collapsed;

        private void Tick()
        {
            var m = ReceiverLevel.Measure(Module, DeviceIndex, WholePassband, FrequencyOffsetHz);
            if (!m.Active) { SetActive(false, "", -150, -93, false); return; }
            SetActive(true, (m.FrequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture), m.Dbm, m.S9Dbm, m.Approximate, m.AtLimit);
        }

        private void SetActive(bool active, string freqText, double dbm, double s9, bool approx, bool atLimit = false)
        {
            _freq.Text = active ? freqText : "–";
            _freq.SetResourceReference(TextBlock.ForegroundProperty, active ? "OrangeBrush" : "MutedBrush");
            _bar.Set(active, dbm, s9);
            _reading.Text = active ? (atLimit ? "<" : approx ? "≈" : "") + SMeter.SText(dbm, s9) : "–";
            _reading.SetResourceReference(TextBlock.ForegroundProperty, active ? "OrangeBrush" : "MutedBrush");
            ToolTip = active
                ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Readout_Tooltip, dbm.ToString("0", CultureInfo.InvariantCulture).Replace('-', '−'), s9.ToString("0", CultureInfo.InvariantCulture).Replace('-', '−'))
                : Res.Strings.Readout_TooltipOff;
        }

        // 14 small tiles, green up to S9 and red above, using the same dBm -> position mapping as the big S-meters.
        private sealed class MiniBar : FrameworkElement
        {
            private const int Segments = 14;
            private static readonly Brush Unlit = Make(0x24, 0x2e, 0x40), Green = Make(0x2e, 0xcc, 0x71), Red = Make(0xef, 0x44, 0x44);
            private bool _active; private double _dbm = -150, _s9 = -93, _pos;
            private readonly DispatcherTimer _anim;

            public MiniBar()
            {
                Width = 112; Height = 14; SnapsToDevicePixels = true; VerticalAlignment = VerticalAlignment.Center;
                _anim = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Render, (_, __) => Step(), Dispatcher);
                Loaded += (_, __) => _anim.Start();
                Unloaded += (_, __) => _anim.Stop();
            }

            private static Brush Make(byte r, byte g, byte b) { var br = new SolidColorBrush(Color.FromRgb(r, g, b)); br.Freeze(); return br; }

            public void Set(bool active, double dbm, double s9) { _active = active; _dbm = dbm; _s9 = s9; }

            private void Step()
            {
                var target = _active ? SMeter.Position(_dbm, _s9) : 0;
                var next = _pos + (target - _pos) * (target > _pos ? 0.35 : 0.12); // fast attack, slow fall-back
                if (Math.Abs(next - _pos) < 0.0005) return;
                _pos = next;
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext dc)
            {
                const double gap = 2;
                var segW = (ActualWidth - gap * (Segments - 1)) / Segments;
                var s9Pos = SMeter.PositionOfOver(0);
                for (var i = 0; i < Segments; i++)
                {
                    var t0 = i / (double)Segments;
                    var lit = _pos > 0.001 && t0 < _pos;
                    dc.DrawRoundedRectangle(!lit ? (TryFindResource("BorderBrush2") as Brush ?? Unlit) : t0 < s9Pos ? Green : Red, null, new Rect(i * (segW + gap), 1, segW, ActualHeight - 2), 2, 2);
                }
            }
        }
    }
}
