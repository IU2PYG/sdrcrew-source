using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SDRCrew.Desktop.Views.Satellite.Iss
{
    /// <summary>
    /// Doppler shift over a pass: time on the horizontal axis (acquisition to loss of signal), shift in kHz on the vertical axis with the zero line, the curve, and a marker for the present moment.
    /// Drawn directly (no chart library), redrawn only when the data change.
    /// </summary>
    public sealed class IssDopplerPlot : FrameworkElement
    {
        public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points), typeof(IReadOnlyList<(DateTime Utc, double Hz)>), typeof(IssDopplerPlot), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty NowTicksProperty = DependencyProperty.Register(nameof(NowTicks), typeof(long), typeof(IssDopplerPlot), new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));
        public IReadOnlyList<(DateTime Utc, double Hz)>? Points { get => (IReadOnlyList<(DateTime Utc, double Hz)>?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
        public long NowTicks { get => (long)GetValue(NowTicksProperty); set => SetValue(NowTicksProperty, value); }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth; var h = ActualHeight; if (w < 60 || h < 40) return;
            var muted = TryFindResource("MutedBrush") as Brush ?? Brushes.Gray; var text = TryFindResource("TextBrush") as Brush ?? Brushes.White;
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(40, 80, 120, 160)), null, new Rect(0, 0, w, h));
            var pts = Points; if (pts == null || pts.Count < 2) { Label(dc, "—", new Point(w / 2 - 4, h / 2 - 8), muted, 12); return; }
            const double L = 52, R = 8, T = 8, B = 22; double pw = w - L - R, ph = h - T - B;
            var t0 = pts[0].Utc.Ticks; var t1 = pts[^1].Utc.Ticks; double max = 0; foreach (var p in pts) max = Math.Max(max, Math.Abs(p.Hz)); max = Math.Max(1000, Math.Ceiling(max / 1000) * 1000);
            double X(long t) => L + (t - t0) * pw / Math.Max(1, t1 - t0); double Y(double hz) => T + ph / 2 - hz / max * ph / 2;
            var grid = new Pen(new SolidColorBrush(Color.FromArgb(70, 160, 170, 190)), 1); var zero = new Pen(new SolidColorBrush(Color.FromArgb(150, 160, 170, 190)), 1) { DashStyle = DashStyles.Dash };
            for (var k = -1; k <= 1; k++) { var y = Y(k * max); dc.DrawLine(k == 0 ? zero : grid, new Point(L, y), new Point(w - R, y)); Label(dc, (k * max / 1000).ToString("+0;-0;0", CultureInfo.InvariantCulture) + " kHz", new Point(2, y - 7), muted, 10); }
            Label(dc, pts[0].Utc.ToLocalTime().ToString("HH:mm:ss"), new Point(L, h - 16), muted, 10); Label(dc, pts[^1].Utc.ToLocalTime().ToString("HH:mm:ss"), new Point(w - R - 52, h - 16), muted, 10);
            var geo = new StreamGeometry(); using (var c = geo.Open()) { c.BeginFigure(new Point(X(pts[0].Utc.Ticks), Y(pts[0].Hz)), false, false); for (var i = 1; i < pts.Count; i++) c.LineTo(new Point(X(pts[i].Utc.Ticks), Y(pts[i].Hz)), true, false); }
            geo.Freeze(); dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)), 2), geo);
            var now = NowTicks; if (now >= t0 && now <= t1)
            {
                var x = X(now); dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0xB7, 0x4D)), 1.5), new Point(x, T), new Point(x, T + ph));
                double hz = pts[0].Hz; for (var i = 1; i < pts.Count; i++) if (pts[i].Utc.Ticks >= now) { var a = pts[i - 1]; var b = pts[i]; var f = (now - a.Utc.Ticks) / (double)Math.Max(1, b.Utc.Ticks - a.Utc.Ticks); hz = a.Hz + (b.Hz - a.Hz) * f; break; }
                dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xFF, 0xB7, 0x4D)), null, new Point(x, Y(hz)), 4, 4);
            }
        }

        private static void Label(DrawingContext dc, string s, Point p, Brush b, double size) =>
            dc.DrawText(new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, b, 1.0), p);
    }
}
