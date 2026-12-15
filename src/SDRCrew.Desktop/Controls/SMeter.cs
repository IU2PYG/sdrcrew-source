using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace SDRCrew.Desktop.Controls
{
    // Analogue S-meter drawn like a classic radio meter: the S1-S9 scale (6 dB per S unit) in black, the "over S9" scale
    // (+10 ... +60 dB) in red, a long needle pivoting below the face and the "S-METER" lettering. The needle follows Dbm
    // with a little inertia. The face, needle, black scale, red scale and lettering colours can each be changed.
    public class SMeter : FrameworkElement
    {
        // the scale spans +-HalfSweep degrees around the vertical
        private const double HalfSweep = 48;
        // where on the arc (0..1) S9 sits; S1 is at S1Pos, one S unit is UnitStep, and +60 dB is the end of the arc
        private const double S9Pos = 0.62, S1Pos = 0.06, UnitStep = (S9Pos - S1Pos) / 8;

        // default colours (the cream face, black ink and red zone of the reference photo)
        public static readonly Color DefaultFace = Color.FromRgb(0xf3, 0xea, 0xd2);
        public static readonly Color DefaultNeedle = Color.FromRgb(0x14, 0x12, 0x0e);
        public static readonly Color DefaultScale = Color.FromRgb(0x14, 0x12, 0x0e);
        public static readonly Color DefaultRedScale = Color.FromRgb(0xe0, 0x10, 0x10);
        public static readonly Color DefaultTitle = Color.FromRgb(0x14, 0x12, 0x0e);

        private static readonly Pen Bezel1 = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x58, 0x59, 0x5d)), 2));
        private static readonly Pen Bezel2 = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x05, 0x05, 0x05)), 2));
        private static readonly Brush Glass = Freeze(new LinearGradientBrush(
            Color.FromArgb(0x38, 0xff, 0xff, 0xff), Color.FromArgb(0x00, 0xff, 0xff, 0xff), 90));

        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public static readonly DependencyProperty DbmProperty = DependencyProperty.Register(
            nameof(Dbm), typeof(double), typeof(SMeter), new FrameworkPropertyMetadata(-150.0));
        public static readonly DependencyProperty S9DbmProperty = DependencyProperty.Register(
            nameof(S9Dbm), typeof(double), typeof(SMeter), new FrameworkPropertyMetadata(-93.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ActiveProperty = DependencyProperty.Register(
            nameof(Active), typeof(bool), typeof(SMeter), new FrameworkPropertyMetadata(false));
        public static readonly DependencyProperty ApproximateProperty = DependencyProperty.Register(
            nameof(Approximate), typeof(bool), typeof(SMeter), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty FaceColorProperty = DependencyProperty.Register(
            nameof(FaceColor), typeof(Color), typeof(SMeter), new FrameworkPropertyMetadata(DefaultFace, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty NeedleColorProperty = DependencyProperty.Register(
            nameof(NeedleColor), typeof(Color), typeof(SMeter), new FrameworkPropertyMetadata(DefaultNeedle, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ScaleColorProperty = DependencyProperty.Register(
            nameof(ScaleColor), typeof(Color), typeof(SMeter), new FrameworkPropertyMetadata(DefaultScale, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty RedScaleColorProperty = DependencyProperty.Register(
            nameof(RedScaleColor), typeof(Color), typeof(SMeter), new FrameworkPropertyMetadata(DefaultRedScale, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty TitleColorProperty = DependencyProperty.Register(
            nameof(TitleColor), typeof(Color), typeof(SMeter), new FrameworkPropertyMetadata(DefaultTitle, FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>Signal level in dBm (estimated).</summary>
        public double Dbm { get => (double)GetValue(DbmProperty); set => SetValue(DbmProperty, value); }
        /// <summary>The dBm that reads S9: -73 below 30 MHz, -93 above (IARU region 1 recommendation).</summary>
        public double S9Dbm { get => (double)GetValue(S9DbmProperty); set => SetValue(S9DbmProperty, value); }
        /// <summary>False while nothing is being received: the needle rests and the read-out shows a dash.</summary>
        public bool Active { get => (bool)GetValue(ActiveProperty); set => SetValue(ActiveProperty, value); }
        /// <summary>The gain behind the reading is a guess (tuner AGC): shown as "≈".</summary>
        public bool Approximate { get => (bool)GetValue(ApproximateProperty); set => SetValue(ApproximateProperty, value); }
        public Color FaceColor { get => (Color)GetValue(FaceColorProperty); set => SetValue(FaceColorProperty, value); }
        public Color NeedleColor { get => (Color)GetValue(NeedleColorProperty); set => SetValue(NeedleColorProperty, value); }
        public Color ScaleColor { get => (Color)GetValue(ScaleColorProperty); set => SetValue(ScaleColorProperty, value); }
        public Color RedScaleColor { get => (Color)GetValue(RedScaleColorProperty); set => SetValue(RedScaleColorProperty, value); }
        public Color TitleColor { get => (Color)GetValue(TitleColorProperty); set => SetValue(TitleColorProperty, value); }

        private readonly DispatcherTimer _timer;
        private double _pos; // smoothed needle position, 0..1 along the arc

        public SMeter()
        {
            Height = 150;
            MinWidth = 220;
            SnapsToDevicePixels = true;
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, __) => Step(), Dispatcher);
            Loaded += (_, __) => _timer.Start();
            Unloaded += (_, __) => _timer.Stop();
        }

        // ----- scale mapping -----
        /// <summary>Position (0..1) along the arc of a level given as S units (0..9).</summary>
        private static double PosOfS(double s) => s <= 1 ? S1Pos * Math.Max(0, s) : S1Pos + (Math.Min(s, 9) - 1) * UnitStep;
        /// <summary>Position of a level given as dB over S9 (0..60).</summary>
        private static double PosOfOver(double db) => S9Pos + Math.Clamp(db, 0, 60) * (1 - S9Pos) / 60;

        public static double Position(double dbm, double s9)
        {
            var over = dbm - s9;
            return over >= 0 ? PosOfOver(over) : PosOfS(9 + over / 6);
        }

        // Exposed so SMeterBar's tick marks line up exactly with this control's own S1..S9/+10..+60 mapping.
        public static double PositionOfS(double s) => PosOfS(s);
        public static double PositionOfOver(double db) => PosOfOver(db);

        /// <summary>"S7", "S9+20", ... for a level.</summary>
        public static string SText(double dbm, double s9)
        {
            var over = dbm - s9;
            if (over >= 5) return $"S9+{Math.Round(over / 5) * 5:0}";
            var s = Math.Clamp(Math.Round(9 + over / 6), 0, 9);
            return $"S{s:0}";
        }

        private void Step()
        {
            var target = Active ? Position(Dbm, S9Dbm) : 0;
            _pos += (target - _pos) * (target > _pos ? 0.35 : 0.12); // fast attack, slow fall-back
            InvalidateVisual();
        }

        // ----- drawing -----
        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 50 || h < 50) return;

            var ink = new SolidColorBrush(ScaleColor); ink.Freeze();
            var red = new SolidColorBrush(RedScaleColor); red.Freeze();
            var titleBrush = new SolidColorBrush(TitleColor); titleBrush.Freeze();
            var needleBrush = new SolidColorBrush(NeedleColor); needleBrush.Freeze();

            const double top = 40, margin = 34;
            var sin = Math.Sin(HalfSweep * Math.PI / 180);
            var r = (w / 2 - margin) / sin;         // arc radius
            var cx = w / 2;
            var cy = top + r;                        // pivot: below the face, only the top of the arcs shows

            Point At(double pos, double radius)
            {
                var a = (-HalfSweep + pos * 2 * HalfSweep) * Math.PI / 180;
                return new Point(cx + radius * Math.Sin(a), cy - radius * Math.Cos(a));
            }
            Geometry Arc(double p0, double p1, double radius)
            {
                var g = new StreamGeometry();
                using (var c = g.Open())
                {
                    c.BeginFigure(At(p0, radius), false, false);
                    c.ArcTo(At(p1, radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
                }
                g.Freeze();
                return g;
            }
            void Tick(double pos, double from, double to, Pen pen) => dc.DrawLine(pen, At(pos, from), At(pos, to));

            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));

            // face: the chosen colour, with the warm lamp glow along the top edge
            var face = new SolidColorBrush(FaceColor); face.Freeze();
            dc.DrawRectangle(face, null, new Rect(0, 0, w, h));
            var glow = new LinearGradientBrush(Color.FromArgb(0x70, 0xff, 0xb0, 0x40), Color.FromArgb(0x00, 0xff, 0xb0, 0x40), 90);
            glow.Freeze();
            dc.DrawRectangle(glow, null, new Rect(0, 0, w, h * 0.45));

            // ---- scale: S1..S9 in black, over-S9 as the thick red band ----
            var arcPen = new Pen(ink, 2.6); arcPen.Freeze();
            var redBand = new Pen(red, 7); redBand.Freeze();
            var big = new Pen(ink, 2.6); big.Freeze();
            var small = new Pen(ink, 1.4); small.Freeze();
            var bigRed = new Pen(red, 2.6); bigRed.Freeze();
            var smallRed = new Pen(red, 1.4); smallRed.Freeze();

            dc.DrawGeometry(null, arcPen, Arc(0, S9Pos, r));
            dc.DrawGeometry(null, redBand, Arc(S9Pos, 1, r));
            // the end of the red band turns up, like the hook on the photo
            dc.DrawLine(bigRed, At(1, r - 5), At(1, r + 12));

            for (var s = 1; s <= 9; s++)
            {
                var p = PosOfS(s);
                var major = s % 2 == 1;
                if (major) Tick(p, r + 12, r - 6, big); else Tick(p, r + 6, r - 6, small);
                if (major) Text(dc, s.ToString(CultureInfo.InvariantCulture), At(p, r + 26), 17, ink, true);
            }
            foreach (var over in new[] { 10, 20, 30, 40, 50, 60 })
            {
                var p = PosOfOver(over);
                var major = over is 10 or 20 or 40 or 60;
                if (major) Tick(p, r + 12, r - 6, bigRed); else Tick(p, r + 6, r - 6, smallRed);
                if (major) Text(dc, "+" + over.ToString(CultureInfo.InvariantCulture), At(p, r + 28), 15, red, true);
            }
            Text(dc, "S1", At(0, r + 26), 17, ink, true);

            // ---- lettering ----
            Text(dc, "S-METER", new Point(cx, h * 0.66), Math.Clamp(w / 13, 14, 26), titleBrush, true);

            // ---- needle: a long thin line from the pivot below the face, cut by the bottom edge ----
            var needlePen = new Pen(needleBrush, 2.0) { StartLineCap = PenLineCap.Flat, EndLineCap = PenLineCap.Round };
            needlePen.Freeze();
            dc.DrawLine(needlePen, At(_pos, 0), At(_pos, r + 8));

            // ---- read-out, small, under the lettering ----
            var s9 = S9Dbm;
            var read = Active
                ? $"{(Approximate ? "≈ " : "")}{SText(Dbm, s9)}   {Dbm.ToString("0", CultureInfo.InvariantCulture).Replace('-', '−')} dBm"
                : "—";
            Text(dc, read, new Point(cx, h - 13), 11, titleBrush, false, "Consolas");

            // glass + window frame
            dc.DrawRectangle(Glass, null, new Rect(0, 0, w, h * 0.4));
            dc.DrawRectangle(null, Bezel1, new Rect(1, 1, w - 2, h - 2));
            dc.DrawRectangle(null, Bezel2, new Rect(3, 3, w - 6, h - 6));
            dc.Pop();
        }

        // Text centred on a point.
        private void Text(DrawingContext dc, string text, Point centre, double size, Brush brush, bool bold, string family = "Bahnschrift, Segoe UI")
        {
            var ft = SDRCrew.Desktop.Infrastructure.TextCache.Get(text, CultureInfo.InvariantCulture, family, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip, bold);
            dc.DrawText(ft, new Point(centre.X - ft.Width / 2, centre.Y - ft.Height / 2));
        }
    }
}
