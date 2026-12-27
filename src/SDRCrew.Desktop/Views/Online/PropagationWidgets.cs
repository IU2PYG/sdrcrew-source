using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using SDRCrew.Web.Services.Online;

namespace SDRCrew.Desktop.Views.Online
{
    // The dial of the solar flux and the chart of the planetary K index, drawn for the world clock page.
    public sealed class SolarGauge : FrameworkElement
    {
        private readonly double _value;
        private readonly string _text, _label;

        public SolarGauge(string label, string value)
        {
            _label = label;
            _text = value.Length > 0 ? value : "–";
            _value = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
            Width = 150; Height = 128;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var c = new Point(Width / 2, 68);
            const double radius = 56, from = 135, sweep = 270, low = 60, top = 250;
            Point At(double degrees, double r) => new(c.X + r * Math.Cos(degrees * Math.PI / 180), c.Y + r * Math.Sin(degrees * Math.PI / 180));
            void Arc(double a, double b, Color color, double thickness)
            {
                var g = new StreamGeometry();
                using (var x = g.Open()) { x.BeginFigure(At(a, radius), false, false); x.ArcTo(At(b, radius), new Size(radius, radius), 0, b - a > 180, SweepDirection.Clockwise, true, false); }
                dc.DrawGeometry(null, new Pen(new SolidColorBrush(color), thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
            }
            // higher flux, better high bands
            var colors = new[] { Color.FromRgb(244, 63, 94), Color.FromRgb(251, 146, 60), Color.FromRgb(251, 191, 36), Color.FromRgb(132, 204, 22), Color.FromRgb(34, 211, 238) };
            for (var i = 0; i < colors.Length; i++) Arc(from + sweep / colors.Length * i + 1, from + sweep / colors.Length * (i + 1) - 1, colors[i], 8);
            if (!double.IsNaN(_value))
            {
                var angle = from + sweep * Math.Clamp((_value - low) / (top - low), 0, 1);
                dc.DrawLine(new Pen(Brushes.White, 2.5) { EndLineCap = PenLineCap.Triangle }, c, At(angle, radius - 10));
                dc.DrawEllipse(Brushes.White, null, c, 4, 4);
            }
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            void Centre(string s, double y, double size, Color color, FontWeight weight)
            {
                var t = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal), size, new SolidColorBrush(color), dpi);
                dc.DrawText(t, new Point(c.X - t.Width / 2, y));
            }
            Centre(_text, c.Y + 13, 24, Color.FromRgb(103, 232, 249), FontWeights.Bold);
            Centre(_label, c.Y + 46, 10, Color.FromRgb(148, 163, 214), FontWeights.Normal);
        }
    }

    public sealed class KpChart : FrameworkElement
    {
        private readonly IReadOnlyList<KpPoint> _points;

        public KpChart(IReadOnlyList<KpPoint> points)
        {
            var since = DateTime.UtcNow.Date.AddDays(-2);
            _points = points.Where(p => p.Utc >= since).ToList();
            Height = 92;
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_points.Count == 0) return;
            double w = ActualWidth, h = ActualHeight - 16, step = w / _points.Count;
            var grid = new Pen(new SolidColorBrush(Color.FromArgb(50, 148, 163, 214)), 1);
            foreach (var k in new[] { 0, 5, 9 }) dc.DrawLine(grid, new Point(0, h - h * k / 9.0), new Point(w, h - h * k / 9.0));
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var now = DateTime.UtcNow;
            for (var i = 0; i < _points.Count; i++)
            {
                var p = _points[i];
                var color = p.Kp >= 5 ? Color.FromRgb(244, 63, 94) : p.Kp >= 4 ? Color.FromRgb(251, 191, 36) : Color.FromRgb(52, 211, 153);
                var bar = new Rect(i * step + 0.5, h - Math.Max(2, h * Math.Min(9, p.Kp) / 9), Math.Max(1, step - 1.5), Math.Max(2, h * Math.Min(9, p.Kp) / 9));
                // measured: full; forecast: only the outline
                if (p.Predicted) dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(55, color.R, color.G, color.B)), new Pen(new SolidColorBrush(color), 1), bar);
                else dc.DrawRectangle(new SolidColorBrush(color), null, bar);
                if (p.Utc <= now && now < p.Utc.AddHours(3)) dc.DrawLine(new Pen(Brushes.White, 1) { DashStyle = DashStyles.Dash }, new Point(i * step + step / 2, 0), new Point(i * step + step / 2, h));
                if (p.Utc.Hour == 0)
                {
                    var t = new FormattedText(p.Utc.Day.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, new SolidColorBrush(Color.FromRgb(148, 163, 214)), dpi);
                    dc.DrawText(t, new Point(i * step, h + 2));
                }
            }
        }
    }
}
