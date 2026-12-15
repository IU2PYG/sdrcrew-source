using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>
    /// The reading of a navigation aid: for a VOR a compass with the radial (the direction from the station to the receiver), for an ILS
    /// localizer a bar that shows on which side of the course line the receiver is.
    /// </summary>
    public sealed class NavDial : FrameworkElement
    {
        public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(nameof(Mode), typeof(string), typeof(NavDial),
            new FrameworkPropertyMetadata("none", FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty RadialProperty = DependencyProperty.Register(nameof(Radial), typeof(double), typeof(NavDial),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty DdmProperty = DependencyProperty.Register(nameof(Ddm), typeof(double), typeof(NavDial),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>"vor", "ils" or "none".</summary>
        public string Mode { get => (string)GetValue(ModeProperty); set => SetValue(ModeProperty, value); }
        public double Radial { get => (double)GetValue(RadialProperty); set => SetValue(RadialProperty, value); }
        /// <summary>Difference in depth of modulation, percent (90 Hz minus 150 Hz).</summary>
        public double Ddm { get => (double)GetValue(DdmProperty); set => SetValue(DdmProperty, value); }

        private Brush B(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

        private FormattedText Text(string s, double size, Brush brush, FontWeight? weight = null) =>
            new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
                size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth; var h = ActualHeight;
            if (w < 40 || h < 40) return;
            var muted = B("MutedBrush", Brushes.Gray);
            var text = B("TextBrush", Brushes.White);
            var accent = B("AccentBrush", Brushes.DeepSkyBlue);
            var line = new Pen(B("BorderBrush2", Brushes.Gray), 1);
            if (Mode == "vor") DrawVor(dc, w, h, muted, text, accent, line);
            else if (Mode == "ils") DrawIls(dc, w, h, muted, text, accent, line);
            else
            {
                var t = Text("—", 40, muted);
                dc.DrawText(t, new Point((w - t.Width) / 2, (h - t.Height) / 2));
            }
        }

        private void DrawVor(DrawingContext dc, double w, double h, Brush muted, Brush text, Brush accent, Pen line)
        {
            var c = new Point(w / 2, h / 2);
            var r = Math.Min(w, h) / 2 - 22;
            dc.DrawEllipse(null, line, c, r, r);
            for (var deg = 0; deg < 360; deg += 10)
            {
                var a = deg * Math.PI / 180;
                var len = deg % 30 == 0 ? 10 : 5;
                dc.DrawLine(line, new Point(c.X + Math.Sin(a) * r, c.Y - Math.Cos(a) * r), new Point(c.X + Math.Sin(a) * (r - len), c.Y - Math.Cos(a) * (r - len)));
            }
            var names = new[] { ("N", 0), ("E", 90), ("S", 180), (SDRCrew.Web.Loc.T("O", "W"), 270) };
            foreach (var (n, deg) in names)
            {
                var a = deg * Math.PI / 180;
                var t = Text(n, 13, muted, FontWeights.SemiBold);
                dc.DrawText(t, new Point(c.X + Math.Sin(a) * (r + 12) - t.Width / 2, c.Y - Math.Cos(a) * (r + 12) - t.Height / 2));
            }
            // the station is the centre, the receiver sits on the ring at the radial
            var ra = Radial * Math.PI / 180;
            var dot = new Point(c.X + Math.Sin(ra) * r, c.Y - Math.Cos(ra) * r);
            dc.DrawLine(new Pen(accent, 2.5), c, dot);
            dc.DrawEllipse(accent, null, dot, 7, 7);
            dc.DrawEllipse(text, null, c, 4, 4);
            var big = Text(Radial.ToString("000", CultureInfo.InvariantCulture) + "°", 34, text, FontWeights.SemiBold);
            dc.DrawText(big, new Point(c.X - big.Width / 2, c.Y + r * 0.25));
        }

        private void DrawIls(DrawingContext dc, double w, double h, Brush muted, Brush text, Brush accent, Pen line)
        {
            var barW = w - 60; var x0 = 30.0; var y = h / 2;
            var mid = x0 + barW / 2;
            dc.DrawLine(line, new Point(x0, y), new Point(x0 + barW, y));
            for (var i = -3; i <= 3; i++)
            {
                var x = mid + i * barW / 6.5;
                dc.DrawLine(line, new Point(x, y - (i == 0 ? 22 : 10)), new Point(x, y + (i == 0 ? 22 : 10)));
            }
            // full scale is about 15.5 % DDM; more 90 Hz = the receiver is left of the course line (seen from the approach)
            var pos = Math.Clamp(Ddm / 15.5, -1.2, 1.2);
            var marker = new Point(mid - pos * barW / 2.2, y);
            dc.DrawEllipse(accent, null, marker, 10, 10);
            var l = Text(SDRCrew.Web.Loc.T("sinistra", "left"), 12, muted);
            var rr = Text(SDRCrew.Web.Loc.T("destra", "right"), 12, muted);
            dc.DrawText(l, new Point(x0, y + 30));
            dc.DrawText(rr, new Point(x0 + barW - rr.Width, y + 30));
            var big = Text(Ddm.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " %", 30, text, FontWeights.SemiBold);
            dc.DrawText(big, new Point((w - big.Width) / 2, y - 80));
        }
    }
}
