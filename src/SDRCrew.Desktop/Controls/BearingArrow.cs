using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>A small compass with an arrow towards a bearing (degrees from north): where to look or drive to reach the sonde.</summary>
    public class BearingArrow : FrameworkElement
    {
        public static readonly DependencyProperty BearingProperty = DependencyProperty.Register(nameof(Bearing), typeof(double?), typeof(BearingArrow), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public double? Bearing { get => (double?)GetValue(BearingProperty); set => SetValue(BearingProperty, value); }

        private static readonly Pen Ring = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x3b, 0x4a, 0x66)), 1.5));
        private static readonly Brush Fill = Frozen(new SolidColorBrush(Color.FromRgb(0xf5, 0xa6, 0x23)));
        private static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public BearingArrow() { Width = 96; Height = 96; }

        protected override void OnRender(DrawingContext dc)
        {
            var c = new Point(ActualWidth / 2, ActualHeight / 2);
            var r = Math.Min(ActualWidth, ActualHeight) / 2 - 12;
            if (r < 10) return;
            dc.DrawEllipse(null, Ring, c, r, r);
            void Mark(string s, double x, double y)
            {
                var ft = new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, new SolidColorBrush(Color.FromRgb(0x9c, 0xa8, 0xbb)), VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(ft, new Point(x - ft.Width / 2, y - ft.Height / 2));
            }
            Mark("N", c.X, c.Y - r - 7); Mark("S", c.X, c.Y + r + 7); Mark("E", c.X + r + 7, c.Y); Mark(SDRCrew.Web.Loc.T("O", "W"), c.X - r - 7, c.Y);
            if (Bearing is not double b) return;
            dc.PushTransform(new RotateTransform(b, c.X, c.Y));
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(c.X, c.Y - r + 2), true, true);
                ctx.LineTo(new Point(c.X + 8, c.Y + 6), true, false);
                ctx.LineTo(new Point(c.X, c.Y + 1), true, false);
                ctx.LineTo(new Point(c.X - 8, c.Y + 6), true, false);
            }
            g.Freeze();
            dc.DrawGeometry(Fill, null, g);
            dc.Pop();
        }
    }
}
