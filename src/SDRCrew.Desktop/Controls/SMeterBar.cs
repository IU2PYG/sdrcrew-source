using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace SDRCrew.Desktop.Controls
{
    // Flat "LED-style" S-meter for the 2.0.0 restyle mockup (KiwiSDR's segmented bar, as opposed to
    // SMeter's analogue dial look used elsewhere). Shares SMeter's Position()/SText() mapping and
    // smoothing so the two controls always agree on what a given dBm reads as.
    public class SMeterBar : FrameworkElement
    {
        private const int Segments = 18;

        private static readonly Brush Unlit = Freeze(new SolidColorBrush(Color.FromRgb(0x24, 0x2e, 0x40)));
        private static readonly Brush Green = Freeze(new SolidColorBrush(Color.FromRgb(0x2e, 0xcc, 0x71)));
        private static readonly Brush Red = Freeze(new SolidColorBrush(Color.FromRgb(0xef, 0x44, 0x44)));
        private static readonly Brush Muted = Freeze(new SolidColorBrush(Color.FromRgb(0x84, 0x94, 0xac)));

        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public static readonly DependencyProperty DbmProperty = DependencyProperty.Register(
            nameof(Dbm), typeof(double), typeof(SMeterBar), new FrameworkPropertyMetadata(-150.0));
        public static readonly DependencyProperty S9DbmProperty = DependencyProperty.Register(
            nameof(S9Dbm), typeof(double), typeof(SMeterBar), new FrameworkPropertyMetadata(-93.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ActiveProperty = DependencyProperty.Register(
            nameof(Active), typeof(bool), typeof(SMeterBar), new FrameworkPropertyMetadata(false));

        public double Dbm { get => (double)GetValue(DbmProperty); set => SetValue(DbmProperty, value); }
        public double S9Dbm { get => (double)GetValue(S9DbmProperty); set => SetValue(S9DbmProperty, value); }
        public bool Active { get => (bool)GetValue(ActiveProperty); set => SetValue(ActiveProperty, value); }

        private readonly DispatcherTimer _timer;
        private double _pos; // smoothed 0..1, same scale as SMeter.Position

        public SMeterBar()
        {
            Height = 58;
            MinWidth = 220;
            SnapsToDevicePixels = true;
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, __) => Step(), Dispatcher);
            Loaded += (_, __) => _timer.Start();
            Unloaded += (_, __) => _timer.Stop();
        }

        private void Step()
        {
            var target = Active ? SMeter.Position(Dbm, S9Dbm) : 0;
            _pos += (target - _pos) * (target > _pos ? 0.35 : 0.12); // fast attack, slow fall-back - matches SMeter
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 80 || h < 20) return;

            var s9Pos = SMeter.PositionOfOver(0);
            var barHeight = h - 16; // leave room for the tick labels underneath
            const double gap = 3;
            var segW = (w - gap * (Segments - 1)) / Segments;
            // square tiles, not tall bars: side = whichever of width/height is smaller, centred in the band
            var side = Math.Min(segW, barHeight);
            var yOffset = Math.Max(0, (barHeight - side) / 2);

            for (var i = 0; i < Segments; i++)
            {
                // a tile is lit when the level reaches its middle: judged by its left edge the last tile lit stuck out by up to a whole tile
                // beyond the level (S4 ended under the S5 mark)
                var mid = (i + 0.5) / Segments;
                var lit = _pos > 0.001 && mid <= _pos;
                var brush = !lit ? (TryFindResource("BorderBrush2") as Brush ?? Unlit) : (mid < s9Pos ? Green : Red);   // unlit tiles follow the theme (dark navy on dark, light grey on light)
                dc.DrawRoundedRectangle(brush, null, new Rect(i * (segW + gap), yOffset, side, side), 3, 3);
            }

            foreach (var (pos, label) in new (double Pos, string Label)[]
            {
                (SMeter.PositionOfS(1), "S1"), (SMeter.PositionOfS(3), "S3"), (SMeter.PositionOfS(5), "S5"),
                (SMeter.PositionOfS(7), "S7"), (s9Pos, "S9"),
                (SMeter.PositionOfOver(20), "+20"), (SMeter.PositionOfOver(40), "+40"), (SMeter.PositionOfOver(60), "+60"),
            })
            {
                var x = Math.Clamp(pos * w, 9, w - 9);
                Text(dc, label, x, barHeight + 3, 9.5, Muted);
            }
        }

        private void Text(DrawingContext dc, string s, double cx, double y, double size, Brush brush)
        {
            var ft = SDRCrew.Desktop.Infrastructure.TextCache.Get(s, CultureInfo.InvariantCulture, "Segoe UI", size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft, new Point(cx - ft.Width / 2, y));
        }
    }
}
