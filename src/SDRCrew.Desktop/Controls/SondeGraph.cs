using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using SDRCrew.Web.Services.Sonde;

namespace SDRCrew.Desktop.Controls
{
    public enum SondeGraphMode { AltitudeTime, Temperature, Humidity, Wind, Climb, SkewT }

    /// <summary>
    /// The telemetry of the selected sonde as a chart: height against time, or a profile (the quantity against height: temperature, humidity,
    /// wind, climb rate) or a Skew-T (temperature and dew point against the logarithm of the pressure, the isotherms slanted to the right).
    /// Without a pressure sensor the pressure is taken from the height of the standard atmosphere, which is only approximate.
    /// </summary>
    public class SondeGraph : FrameworkElement
    {
        public static readonly DependencyProperty FramesProperty = DependencyProperty.Register(nameof(Frames), typeof(IReadOnlyList<SondeFrame>), typeof(SondeGraph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(nameof(Mode), typeof(SondeGraphMode), typeof(SondeGraph), new FrameworkPropertyMetadata(SondeGraphMode.AltitudeTime, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty VersionProperty = DependencyProperty.Register(nameof(Version), typeof(int), typeof(SondeGraph), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));
        public IReadOnlyList<SondeFrame>? Frames { get => (IReadOnlyList<SondeFrame>?)GetValue(FramesProperty); set => SetValue(FramesProperty, value); }
        public SondeGraphMode Mode { get => (SondeGraphMode)GetValue(ModeProperty); set => SetValue(ModeProperty, value); }
        public int Version { get => (int)GetValue(VersionProperty); set => SetValue(VersionProperty, value); }

        private static readonly Brush Bg = Freeze(new SolidColorBrush(Color.FromRgb(0x0b, 0x12, 0x20)));
        private static readonly Pen Grid = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x25, 0x31, 0x47)), 1));
        private static readonly Brush TextB = Freeze(new SolidColorBrush(Color.FromRgb(0x9c, 0xa8, 0xbb)));
        private static readonly Pen Line1 = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xf5, 0xa6, 0x23)), 2) { LineJoin = PenLineJoin.Round });
        private static readonly Pen Line2 = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x22, 0xd3, 0xee)), 2) { LineJoin = PenLineJoin.Round });
        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public SondeGraph() { MinHeight = 120; SnapsToDevicePixels = true; ClipToBounds = true; }

        private FormattedText Label(string s, double size = 10) =>
            new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, TextB, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        // standard atmosphere (ISA): pressure in hPa at a height in metres
        public static double IsaPressure(double h)
        {
            h = Math.Max(h, 0);
            if (h < 11000) return 1013.25 * Math.Pow(1 - 2.25577e-5 * h, 5.25588);
            return 226.32 * Math.Exp(-(h - 11000) / 6341.6);
        }

        /// <summary>Dew point (deg C) from temperature and relative humidity (Magnus formula).</summary>
        public static double DewPoint(double tC, double rh)
        {
            const double a = 17.62, b = 243.12;
            var g = Math.Log(Math.Max(rh, 1) / 100.0) + a * tC / (b + tC);
            return b * g / (a - g);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double W = ActualWidth, H = ActualHeight;
            if (W < 80 || H < 60) return;
            var fr = Frames?.Where(f => f.AltitudeM.HasValue).ToList() ?? new List<SondeFrame>();
            dc.DrawRectangle(Bg, null, new Rect(0, 0, W, H));
            if (fr.Count < 2) { var t = Label(Loc("Servono almeno due pacchetti della sonda selezionata", "At least two packets of the selected sonde are needed"), 11); dc.DrawText(t, new Point(Math.Max(6, (W - t.Width) / 2), H / 2 - t.Height / 2)); return; }
            if (Mode == SondeGraphMode.SkewT) DrawSkewT(dc, fr, W, H); else DrawXY(dc, fr, W, H);
        }

        private static string Loc(string it, string en) => SDRCrew.Web.Loc.T(it, en);

        private void DrawXY(DrawingContext dc, List<SondeFrame> fr, double W, double H)
        {
            const double padL = 44, padR = 10, padT = 8, padB = 22;
            var w = W - padL - padR; var h = H - padT - padB;
            var t0 = fr[0].TimeUtc;
            // each point: x quantity, y quantity
            List<(double X, double Y)> pts;
            string xl, yl; double? xFixedMin = null;
            switch (Mode)
            {
                case SondeGraphMode.AltitudeTime:
                    pts = fr.Select(f => ((f.TimeUtc - t0).TotalMinutes, f.AltitudeM!.Value / 1000)).ToList(); xl = Loc("minuti", "minutes"); yl = "km"; xFixedMin = 0; break;
                case SondeGraphMode.Temperature:
                    pts = fr.Where(f => f.TempC.HasValue).Select(f => (f.TempC!.Value, f.AltitudeM!.Value / 1000)).ToList(); xl = "°C"; yl = "km"; break;
                case SondeGraphMode.Humidity:
                    pts = fr.Where(f => f.Humidity.HasValue).Select(f => (f.Humidity!.Value, f.AltitudeM!.Value / 1000)).ToList(); xl = "%"; yl = "km"; xFixedMin = 0; break;
                case SondeGraphMode.Wind:
                    pts = fr.Where(f => f.VelH.HasValue).Select(f => (f.VelH!.Value * 3.6, f.AltitudeM!.Value / 1000)).ToList(); xl = "km/h"; yl = "km"; xFixedMin = 0; break;
                default:
                    pts = fr.Where(f => f.VelV.HasValue).Select(f => (f.VelV!.Value, f.AltitudeM!.Value / 1000)).ToList(); xl = "m/s"; yl = "km"; break;
            }
            if (pts.Count < 2) { var t = Label(Loc("Questa sonda non trasmette questo dato (o il decodificatore non lo riporta)", "This sonde does not send this value (or the decoder does not report it)"), 11); dc.DrawText(t, new Point(Math.Max(6, (W - t.Width) / 2), H / 2 - t.Height / 2)); return; }
            double xmin = xFixedMin ?? pts.Min(p => p.X), xmax = pts.Max(p => p.X);
            if (xmax - xmin < 1e-6) { xmax = xmin + 1; }
            var ymin = Mode == SondeGraphMode.AltitudeTime ? 0 : Math.Min(0, pts.Min(p => p.Y)); var ymax = Math.Max(1, pts.Max(p => p.Y));
            Nice(ref xmin, ref xmax, xFixedMin.HasValue); Nice(ref ymax, 0);
            double X(double v) => padL + (v - xmin) / (xmax - xmin) * w;
            double Y(double v) => padT + h - (v - ymin) / (ymax - ymin) * h;
            // for the time chart the quantity on the y axis is the height; for profiles too (height up)
            for (var i = 0; i <= 4; i++)
            {
                var yv = ymin + (ymax - ymin) * i / 4; var y = Y(yv);
                dc.DrawLine(Grid, new Point(padL, y), new Point(padL + w, y));
                var lt = Label(yv.ToString("0.#", CultureInfo.InvariantCulture)); dc.DrawText(lt, new Point(padL - lt.Width - 4, y - lt.Height / 2));
                var xv = xmin + (xmax - xmin) * i / 4; var x = X(xv);
                dc.DrawLine(Grid, new Point(x, padT), new Point(x, padT + h));
                var xt = Label(xv.ToString("0.#", CultureInfo.InvariantCulture)); dc.DrawText(xt, new Point(x - xt.Width / 2, padT + h + 3));
            }
            var ul = Label(yl); dc.DrawText(ul, new Point(4, 0));
            var ux = Label(xl); dc.DrawText(ux, new Point(padL + w - ux.Width, 0));
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(X(pts[0].X), Y(pts[0].Y)), false, false);
                foreach (var p in pts.Skip(1)) c.LineTo(new Point(X(p.X), Y(p.Y)), true, true);
            }
            g.Freeze();
            dc.DrawGeometry(null, Line1, g);
            var last = pts[^1]; dc.DrawEllipse(Brushes.White, null, new Point(X(last.X), Y(last.Y)), 3.5, 3.5);
        }

        private static void Nice(ref double max, double min) { var span = Math.Max(max - min, 1e-6); var step = Math.Pow(10, Math.Floor(Math.Log10(span / 4))); foreach (var m in new[] { 1.0, 2, 2.5, 5, 10 }) if (span / 4 <= m * step) { max = min + 4 * m * step; return; } }
        private static void Nice(ref double min, ref double max, bool fixedMin)
        {
            var span = Math.Max(max - min, 1e-6); var step = Math.Pow(10, Math.Floor(Math.Log10(span / 4)));
            foreach (var m in new[] { 1.0, 2, 2.5, 5, 10 })
                if (span / 4 <= m * step) { step *= m; break; }
            if (!fixedMin) min = Math.Floor(min / step) * step;
            max = min + Math.Ceiling((max - min) / step) * step; if (max <= min) max = min + 4 * step;
        }

        private void DrawSkewT(DrawingContext dc, List<SondeFrame> fr, double W, double H)
        {
            const double padL = 40, padR = 10, padT = 8, padB = 22, pTop = 100, pBot = 1050;
            var w = W - padL - padR; var h = H - padT - padB;
            double Yp(double p) => padT + (Math.Log(p) - Math.Log(pTop)) / (Math.Log(pBot) - Math.Log(pTop)) * h;   // low pressure at the top
            var skew = w * 0.45;                                                                                     // how far the isotherms lean to the right over the full height
            const double tMin = -50, tMax = 40;
            double Xt(double t, double y) => padL + (t - tMin) / (tMax - tMin) * (w - skew) + skew * (y - padT) / h;
            // isobars
            foreach (var p in new[] { 1000, 850, 700, 500, 400, 300, 200, 100 })
            {
                var y = Yp(p); dc.DrawLine(Grid, new Point(padL, y), new Point(padL + w, y));
                var lt = Label(p.ToString(CultureInfo.InvariantCulture)); dc.DrawText(lt, new Point(padL - lt.Width - 4, y - lt.Height / 2));
            }
            // isotherms, slanted
            for (var t = -100; t <= 40; t += 10)
            {
                var a = new Point(Xt(t, padT), padT); var b = new Point(Xt(t, padT + h), padT + h);
                if (b.X < padL || a.X > padL + w) continue;
                dc.PushClip(new RectangleGeometry(new Rect(padL, padT, w, h)));
                dc.DrawLine(Grid, a, b); dc.Pop();
                if (b.X >= padL && b.X <= padL + w) { var lt = Label(t.ToString(CultureInfo.InvariantCulture)); dc.DrawText(lt, new Point(b.X - lt.Width / 2, padT + h + 3)); }
            }
            dc.PushClip(new RectangleGeometry(new Rect(padL, padT, w, h)));
            bool haveP = fr.Any(f => f.PressureHpa.HasValue);
            var temp = new List<Point>(); var dew = new List<Point>();
            foreach (var f in fr)
            {
                if (!f.TempC.HasValue) continue;
                var p = f.PressureHpa ?? IsaPressure(f.AltitudeM!.Value);
                if (p < pTop || p > pBot) continue;
                var y = Yp(p);
                temp.Add(new Point(Xt(f.TempC.Value, y), y));
                if (f.Humidity.HasValue) dew.Add(new Point(Xt(DewPoint(f.TempC.Value, f.Humidity.Value), y), y));
            }
            void Poly(List<Point> pts, Pen pen)
            {
                if (pts.Count < 2) return;
                var g = new StreamGeometry();
                using (var c = g.Open()) { c.BeginFigure(pts[0], false, false); foreach (var q in pts.Skip(1)) c.LineTo(q, true, true); }
                g.Freeze(); dc.DrawGeometry(null, pen, g);
            }
            Poly(temp, Line1); Poly(dew, Line2);
            dc.Pop();
            if (temp.Count < 2) { var t = Label(Loc("Servono temperatura e quota", "Temperature and height are needed"), 11); dc.DrawText(t, new Point(padL + 8, padT + 8)); }
            var note = Label((haveP ? "" : Loc("pressione da quota (atmosfera standard), approssimata · ", "pressure from height (standard atmosphere), approximate · ")) + Loc("arancio temperatura, azzurro punto di rugiada", "orange temperature, cyan dew point"), 9.5);
            dc.DrawText(note, new Point(padL + 4, padT + 2));
        }
    }
}
