using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>A marker on the sky plot / map: where a satellite is and what to call it.</summary>
    public sealed record SatMarker(string Name, double A, double B, bool Above);

    internal static class PlotBrushes
    {
        public static readonly Brush Grid = Freeze(new SolidColorBrush(Color.FromRgb(0x2c, 0x38, 0x4e)));
        public static readonly Brush Text = Freeze(new SolidColorBrush(Color.FromRgb(0x84, 0x94, 0xac)));
        public static readonly Brush Track = Freeze(new SolidColorBrush(Color.FromRgb(0x4d, 0xa3, 0xff)));
        public static readonly Brush Now = Freeze(new SolidColorBrush(Color.FromRgb(0x2e, 0xcc, 0x71)));
        public static readonly Brush Below = Freeze(new SolidColorBrush(Color.FromRgb(0xef, 0x44, 0x44)));
        public static readonly Brush Home = Freeze(new SolidColorBrush(Color.FromRgb(0xf5, 0xa6, 0x23)));
        public static readonly Brush Bg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x16, 0x22)));
        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
        public static FormattedText Label(string s, double size, Brush b) =>
            new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, b, 1.0);
    }

    /// <summary>Polar sky plot: the centre is the zenith, the outer ring the horizon, north is up.</summary>
    public class SatSkyPlot : FrameworkElement
    {
        public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(nameof(Track), typeof(IReadOnlyList<(double Az, double El)>), typeof(SatSkyPlot), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty MarkersProperty = DependencyProperty.Register(nameof(Markers), typeof(IReadOnlyList<SatMarker>), typeof(SatSkyPlot), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public IReadOnlyList<(double Az, double El)>? Track { get => (IReadOnlyList<(double, double)>?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
        /// <summary>A = azimuth, B = elevation.</summary>
        public IReadOnlyList<SatMarker>? Markers { get => (IReadOnlyList<SatMarker>?)GetValue(MarkersProperty); set => SetValue(MarkersProperty, value); }

        public SatSkyPlot() { MinHeight = 120; MinWidth = 120; SnapsToDevicePixels = true; }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            var r = Math.Min(w, h) / 2 - 18;
            if (r < 30) return;
            var c = new Point(w / 2, h / 2);
            var pen = new Pen(PlotBrushes.Grid, 1);
            dc.DrawEllipse(PlotBrushes.Bg, pen, c, r, r);
            for (var el = 30; el < 90; el += 30) dc.DrawEllipse(null, pen, c, r * (90 - el) / 90.0, r * (90 - el) / 90.0);
            dc.DrawLine(pen, new Point(c.X - r, c.Y), new Point(c.X + r, c.Y));
            dc.DrawLine(pen, new Point(c.X, c.Y - r), new Point(c.X, c.Y + r));
            void Lab(string s, double x, double y)
            {
                var ft = PlotBrushes.Label(s, 11, PlotBrushes.Text);
                dc.DrawText(ft, new Point(x - ft.Width / 2, y - ft.Height / 2));
            }
            Lab("N", c.X, c.Y - r - 9); Lab("S", c.X, c.Y + r + 9); Lab("E", c.X + r + 9, c.Y); Lab(Loc("W", "O"), c.X - r - 9, c.Y);

            Point P(double az, double el)
            {
                var rr = r * (90 - Math.Clamp(el, 0, 90)) / 90.0;
                var a = az * Math.PI / 180;
                return new Point(c.X + rr * Math.Sin(a), c.Y - rr * Math.Cos(a));
            }

            if (Track is { Count: > 1 } tr)
            {
                var g = new StreamGeometry();
                using (var ctx = g.Open())
                {
                    ctx.BeginFigure(P(tr[0].Az, tr[0].El), false, false);
                    for (var i = 1; i < tr.Count; i++) ctx.LineTo(P(tr[i].Az, tr[i].El), true, true);
                }
                g.Freeze();
                dc.DrawGeometry(null, new Pen(PlotBrushes.Track, 2) { LineJoin = PenLineJoin.Round }, g);
                dc.DrawEllipse(PlotBrushes.Track, null, P(tr[0].Az, tr[0].El), 3.5, 3.5);       // AOS
            }
            if (Markers != null)
                foreach (var m in Markers)
                {
                    if (!m.Above) continue;
                    var p = P(m.A, m.B);
                    dc.DrawEllipse(PlotBrushes.Now, new Pen(Brushes.White, 1), p, 6, 6);
                    var ft = PlotBrushes.Label(m.Name, 11, Brushes.White);
                    dc.DrawText(ft, new Point(p.X + 9, p.Y - ft.Height / 2));
                }
        }

        private static string Loc(string en, string it) => SDRCrew.Web.Loc.T(it, en);
    }

    /// <summary>Equirectangular world map with the satellites' ground tracks and the receiver.</summary>
    public class SatGroundMap : FrameworkElement
    {
        public static readonly DependencyProperty MapPathProperty = DependencyProperty.Register(nameof(MapPath), typeof(string), typeof(SatGroundMap), new FrameworkPropertyMetadata(null, OnMapChanged));
        public static readonly DependencyProperty TracksProperty = DependencyProperty.Register(nameof(Tracks), typeof(IReadOnlyList<IReadOnlyList<(double Lat, double Lon)>>), typeof(SatGroundMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty MarkersProperty = DependencyProperty.Register(nameof(Markers), typeof(IReadOnlyList<SatMarker>), typeof(SatGroundMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty HomeLatProperty = DependencyProperty.Register(nameof(HomeLat), typeof(double), typeof(SatGroundMap), new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty HomeLonProperty = DependencyProperty.Register(nameof(HomeLon), typeof(double), typeof(SatGroundMap), new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
        /// <summary>The names of the satellites the <see cref="Tracks"/> belong to, one per track in the same order (so that a click can say which track was meant).</summary>
        public static readonly DependencyProperty TrackNamesProperty = DependencyProperty.Register(nameof(TrackNames), typeof(IReadOnlyList<string>), typeof(SatGroundMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        /// <summary>The satellite whose track is lit (null = none). Set by a click on its marker or track, or from outside (a row of the list); a second click on it clears it.</summary>
        public static readonly DependencyProperty HighlightedNameProperty = DependencyProperty.Register(nameof(HighlightedName), typeof(string), typeof(SatGroundMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
        public IReadOnlyList<string>? TrackNames { get => (IReadOnlyList<string>?)GetValue(TrackNamesProperty); set => SetValue(TrackNamesProperty, value); }
        public string? HighlightedName { get => (string?)GetValue(HighlightedNameProperty); set => SetValue(HighlightedNameProperty, value); }
        public string? MapPath { get => (string?)GetValue(MapPathProperty); set => SetValue(MapPathProperty, value); }
        public IReadOnlyList<IReadOnlyList<(double Lat, double Lon)>>? Tracks { get => (IReadOnlyList<IReadOnlyList<(double, double)>>?)GetValue(TracksProperty); set => SetValue(TracksProperty, value); }
        /// <summary>A = latitude, B = longitude.</summary>
        public IReadOnlyList<SatMarker>? Markers { get => (IReadOnlyList<SatMarker>?)GetValue(MarkersProperty); set => SetValue(MarkersProperty, value); }
        public double HomeLat { get => (double)GetValue(HomeLatProperty); set => SetValue(HomeLatProperty, value); }
        public double HomeLon { get => (double)GetValue(HomeLonProperty); set => SetValue(HomeLonProperty, value); }

        private BitmapImage? _bmp;

        // where things were drawn last time, for the clicks: the map rectangle and the marker positions
        private Rect _rect; private readonly List<(Point P, string Name)> _markerHits = new();
        private static readonly Brush LitTrack = Freeze(new SolidColorBrush(Color.FromRgb(0xff, 0xd1, 0x4d)));
        private static readonly Brush LitGlow = Freeze(new SolidColorBrush(Color.FromArgb(0x55, 0xff, 0xd1, 0x4d)));
        private static readonly Brush DimTrack = Freeze(new SolidColorBrush(Color.FromArgb(0x70, 0x4d, 0xa3, 0xff)));
        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
        private const double HitMarker = 14, HitTrack = 9;   // generous: a click near a marker or a track counts, not only on the exact pixel

        public SatGroundMap() { SDRCrew.Desktop.Controls.MapFullscreen.Attach(this);  MinHeight = 120; SnapsToDevicePixels = true; ClipToBounds = true; Cursor = System.Windows.Input.Cursors.Arrow; }

        private Point Pt(double lat, double lon) => new(_rect.X + (NormLon(lon) + 180) / 360.0 * _rect.Width, _rect.Y + (90 - Math.Clamp(lat, -90, 90)) / 180.0 * _rect.Height);

        /// <summary>The satellite under the mouse: its marker if one is close, else the nearest track; null if there is none.</summary>
        private string? NameAt(Point m)
        {
            string? best = null; var bestD = HitMarker;
            foreach (var (p, name) in _markerHits) { var d = (p - m).Length; if (d <= bestD) { bestD = d; best = name; } }
            if (best != null) return best;
            var tracks = Tracks; var names = TrackNames; if (tracks == null || names == null) return null;
            bestD = HitTrack;
            for (var t = 0; t < tracks.Count && t < names.Count; t++)
            {
                var tr = tracks[t];
                for (var i = 1; i < tr.Count; i++)
                {
                    if (Math.Abs(NormLon(tr[i].Lon) - NormLon(tr[i - 1].Lon)) >= 180) continue;   // the wrap-around jump is not a line on the map
                    var d = DistanceToSegment(m, Pt(tr[i - 1].Lat, tr[i - 1].Lon), Pt(tr[i].Lat, tr[i].Lon));
                    if (d <= bestD) { bestD = d; best = names[t]; }
                }
            }
            return best;
        }

        private static double DistanceToSegment(Point p, Point a, Point b)
        {
            var ab = b - a; var len2 = ab.LengthSquared; if (len2 < 1e-9) return (p - a).Length;
            var t = Math.Clamp(((p - a) * ab) / len2, 0, 1); return (p - (a + ab * t)).Length;
        }

        protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Cursor = NameAt(e.GetPosition(this)) != null ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        }

        protected override void OnMouseLeftButtonDown(System.Windows.Input.MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            var name = NameAt(e.GetPosition(this));
            // a click on the lit satellite, or on nothing, puts the lights out; a click on another one moves them
            HighlightedName = name == null || string.Equals(name, HighlightedName, StringComparison.Ordinal) ? null : name;
            e.Handled = true;
        }

        private static void OnMapChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var m = (SatGroundMap)d;
            m._bmp = null;
            try
            {
                if (e.NewValue is string p && System.IO.File.Exists(p))
                {
                    var b = new BitmapImage();
                    b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.DecodePixelWidth = 1600; b.UriSource = new Uri(p); b.EndInit(); b.Freeze();
                    m._bmp = b;
                }
            }
            catch { }
            m.InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double W = ActualWidth, H = ActualHeight;
            if (W < 40 || H < 40) return;
            // The map keeps its 2:1 shape. In a card wider than that it is as wide as the card and the poles that do not fit are cut off
            // (centred on where the tracks are), instead of a small map in the middle with empty sides.
            double w, h, x0, y0;
            if (H >= W / 2) { w = Math.Min(W, H * 2); h = w / 2; x0 = (W - w) / 2; y0 = (H - h) / 2; }
            else
            {
                w = W; h = W / 2; x0 = 0;
                double lo = 90, hi = -90;
                void See(double lat) { lo = Math.Min(lo, lat); hi = Math.Max(hi, lat); }
                if (Tracks != null) foreach (var tr in Tracks) foreach (var p in tr) See(p.Lat);
                if (!double.IsNaN(HomeLat)) See(HomeLat);
                if (Markers != null) foreach (var m in Markers) See(m.A);
                var centre = hi >= lo && hi - lo <= H / h * 180 ? (lo + hi) / 2 : 15;
                var yc = (90 - centre) / 180.0 * h;
                y0 = Math.Clamp(H / 2 - yc, H - h, 0);
            }
            var rect = new Rect(x0, y0, w, h); _rect = rect; _markerHits.Clear();
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, W, H)));
            dc.DrawRectangle(PlotBrushes.Bg, null, rect);
            if (_bmp != null) { dc.PushOpacity(0.8); dc.DrawImage(_bmp, rect); dc.Pop(); }
            var pen = new Pen(PlotBrushes.Grid, 1);
            for (var lon = -150; lon <= 150; lon += 30) { var x = x0 + (lon + 180) / 360.0 * w; dc.DrawLine(pen, new Point(x, y0), new Point(x, y0 + h)); }
            for (var lat = -60; lat <= 60; lat += 30) { var y = y0 + (90 - lat) / 180.0 * h; dc.DrawLine(pen, new Point(x0, y), new Point(x0 + w, y)); }
            dc.DrawRectangle(null, new Pen(PlotBrushes.Grid, 1.5), rect);

            Point P(double lat, double lon) => new(x0 + (NormLon(lon) + 180) / 360.0 * w, y0 + (90 - Math.Clamp(lat, -90, 90)) / 180.0 * h);

            if (Tracks != null)
            {
                var lit = HighlightedName; var names = TrackNames;
                StreamGeometry Build(IReadOnlyList<(double Lat, double Lon)> tr)
                {
                    var g = new StreamGeometry();
                    using (var ctx = g.Open())
                    {
                        var prev = tr[0]; ctx.BeginFigure(P(prev.Lat, prev.Lon), false, false);
                        for (var i = 1; i < tr.Count; i++)
                        {
                            var cur = tr[i];
                            // a jump of more than half the map is the track wrapping around the antimeridian: lift the pen
                            ctx.LineTo(P(cur.Lat, cur.Lon), Math.Abs(NormLon(cur.Lon) - NormLon(prev.Lon)) < 180, true);
                            prev = cur;
                        }
                    }
                    g.Freeze(); return g;
                }
                var litTracks = new List<StreamGeometry>();
                for (var t = 0; t < Tracks.Count; t++)
                {
                    var tr = Tracks[t]; if (tr.Count < 2) continue;
                    var isLit = lit != null && names != null && t < names.Count && string.Equals(names[t], lit, StringComparison.Ordinal);
                    if (isLit) { litTracks.Add(Build(tr)); continue; }
                    // while one is lit the others stay visible but quieter
                    dc.DrawGeometry(null, lit != null ? new Pen(DimTrack, 1.2) : new Pen(PlotBrushes.Track, 1.5), Build(tr));
                }
                // the lit one last, on top: a wide soft glow under a thick bright line
                foreach (var g in litTracks)
                {
                    dc.DrawGeometry(null, new Pen(LitGlow, 8) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
                    dc.DrawGeometry(null, new Pen(LitTrack, 3) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
                }
            }
            if (!double.IsNaN(HomeLat) && !double.IsNaN(HomeLon))
            {
                var p = P(HomeLat, HomeLon);
                dc.DrawEllipse(PlotBrushes.Home, new Pen(Brushes.White, 1), p, 4, 4);
            }
            if (Markers != null)
                foreach (var m in Markers)
                {
                    var p = P(m.A, m.B); _markerHits.Add((p, m.Name));
                    var isLit = HighlightedName != null && string.Equals(m.Name, HighlightedName, StringComparison.Ordinal);
                    if (isLit) dc.DrawEllipse(null, new Pen(LitTrack, 2.5), p, 9, 9);
                    dc.DrawEllipse(m.Above ? PlotBrushes.Now : PlotBrushes.Below, new Pen(Brushes.White, 1), p, 5, 5);
                    var ft = PlotBrushes.Label(m.Name, 10.5, Brushes.White);
                    dc.DrawText(ft, new Point(Math.Min(p.X + 8, x0 + w - ft.Width - 2), p.Y - ft.Height / 2));
                }
            dc.Pop();
            SDRCrew.Desktop.Controls.MapFullscreen.Draw(this, dc);
        }

        private static double NormLon(double lon) { while (lon > 180) lon -= 360; while (lon < -180) lon += 360; return lon; }
    }
}

namespace SDRCrew.Desktop.Controls
{
    /// <summary>Elevation of a pass against time, coloured by how good the pass is (>= 60 excellent, >= 40 good, >= 20 fair, else low).</summary>
    public class SatElevationPlot : FrameworkElement
    {
        public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points), typeof(IReadOnlyList<(DateTime Utc, double El)>), typeof(SatElevationPlot), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public IReadOnlyList<(DateTime Utc, double El)>? Points { get => (IReadOnlyList<(DateTime, double)>?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }

        private readonly System.Windows.Threading.DispatcherTimer _timer;

        public SatElevationPlot()
        {
            MinHeight = 70; SnapsToDevicePixels = true;
            _timer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), System.Windows.Threading.DispatcherPriority.Background, (_, __) => InvalidateVisual(), Dispatcher);
            Loaded += (_, __) => _timer.Start();
            Unloaded += (_, __) => _timer.Stop();
        }

        private static Color Quality(double max) =>
            max >= 60 ? Color.FromRgb(0x2e, 0xcc, 0x71) : max >= 40 ? Color.FromRgb(0x8b, 0xd4, 0x5a) : max >= 20 ? Color.FromRgb(0xf5, 0xa6, 0x23) : Color.FromRgb(0xef, 0x44, 0x44);

        protected override void OnRender(DrawingContext dc)
        {
            double W = ActualWidth, H = ActualHeight;
            var pts = Points;
            if (W < 60 || H < 40) return;
            const double padL = 26, padR = 6, padT = 6, padB = 16;
            var w = W - padL - padR; var h = H - padT - padB;
            dc.DrawRectangle(PlotBrushes.Bg, null, new Rect(padL, padT, w, h));
            var grid = new Pen(PlotBrushes.Grid, 1);
            foreach (var el in new[] { 0, 30, 60, 90 })
            {
                var y = padT + h - el / 90.0 * h;
                dc.DrawLine(grid, new Point(padL, y), new Point(padL + w, y));
                var ft = PlotBrushes.Label(el + "°", 9, PlotBrushes.Text);
                dc.DrawText(ft, new Point(padL - ft.Width - 3, y - ft.Height / 2));
            }
            if (pts == null || pts.Count < 2) return;

            var t0 = pts[0].Utc; var span = (pts[^1].Utc - t0).TotalSeconds;
            if (span <= 0) return;
            double X(DateTime t) => padL + (t - t0).TotalSeconds / span * w;
            double Y(double el) => padT + h - Math.Clamp(el, 0, 90) / 90.0 * h;
            var max = 0.0; foreach (var p in pts) max = Math.Max(max, p.El);
            var col = Quality(max);

            var line = new StreamGeometry();
            using (var ctx = line.Open())
            {
                ctx.BeginFigure(new Point(X(pts[0].Utc), Y(0)), true, true);
                foreach (var p in pts) ctx.LineTo(new Point(X(p.Utc), Y(p.El)), true, false);
                ctx.LineTo(new Point(X(pts[^1].Utc), Y(0)), true, false);
            }
            line.Freeze();
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(70, col.R, col.G, col.B)), new Pen(new SolidColorBrush(col), 2), line);

            // start / end times (local) and the maximum
            var f1 = PlotBrushes.Label(pts[0].Utc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), 9, PlotBrushes.Text);
            dc.DrawText(f1, new Point(padL, H - f1.Height));
            var f2 = PlotBrushes.Label(pts[^1].Utc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), 9, PlotBrushes.Text);
            dc.DrawText(f2, new Point(padL + w - f2.Width, H - f2.Height));
            var fm = PlotBrushes.Label($"{max:0}°", 10, new SolidColorBrush(col));
            dc.DrawText(fm, new Point(padL + w / 2 - fm.Width / 2, padT + 1));

            var now = DateTime.UtcNow;
            if (now >= t0 && now <= pts[^1].Utc)
            {
                var x = X(now);
                dc.DrawLine(new Pen(Brushes.White, 1) { DashStyle = DashStyles.Dash }, new Point(x, padT), new Point(x, padT + h));
            }
        }
    }
}

namespace SDRCrew.Desktop.Controls
{
    /// <summary>One bar of the timeline: a pass of a satellite.</summary>
    public sealed record TimelinePass(string Name, DateTime StartUtc, DateTime EndUtc, double MaxElevationDeg);

    /// <summary>Passes of several satellites side by side on a time axis: one row per satellite, bars coloured by pass quality, a line for now.</summary>
    public class SatPassTimeline : FrameworkElement
    {
        public static readonly DependencyProperty PassesProperty = DependencyProperty.Register(nameof(Passes), typeof(IReadOnlyList<TimelinePass>), typeof(SatPassTimeline), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public IReadOnlyList<TimelinePass>? Passes { get => (IReadOnlyList<TimelinePass>?)GetValue(PassesProperty); set => SetValue(PassesProperty, value); }

        private const double LabelW = 130, RowH = 22, AxisH = 18, HoursShown = 16;
        private readonly System.Windows.Threading.DispatcherTimer _timer;
        private readonly List<(Rect R, TimelinePass P)> _hits = new();

        public SatPassTimeline()
        {
            MinHeight = 90; SnapsToDevicePixels = true; ClipToBounds = true;
            _timer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(5), System.Windows.Threading.DispatcherPriority.Background, (_, __) => InvalidateVisual(), Dispatcher);
            Loaded += (_, __) => _timer.Start();
            Unloaded += (_, __) => _timer.Stop();
            System.Windows.Controls.ToolTipService.SetInitialShowDelay(this, 100);
        }

        private static Color Quality(double max) =>
            max >= 60 ? Color.FromRgb(0x2e, 0xcc, 0x71) : max >= 40 ? Color.FromRgb(0x8b, 0xd4, 0x5a) : max >= 20 ? Color.FromRgb(0xf5, 0xa6, 0x23) : Color.FromRgb(0xef, 0x44, 0x44);

        protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
        {
            var pos = e.GetPosition(this);
            string? tip = null;
            foreach (var (r, p) in _hits)
                if (r.Contains(pos)) { tip = $"{p.Name}\n{p.StartUtc.ToLocalTime():ddd dd/MM HH:mm} – {p.EndUtc.ToLocalTime():HH:mm}\n{p.MaxElevationDeg:0}°"; break; }
            ToolTip = tip;
        }

        protected override void OnRender(DrawingContext dc)
        {
            _hits.Clear();
            double W = ActualWidth, H = ActualHeight;
            if (W < LabelW + 80 || H < 40) return;
            var passes = Passes;
            var from = DateTime.UtcNow.AddMinutes(-20); var to = from.AddHours(HoursShown);
            var plotW = W - LabelW - 6;
            double X(DateTime t) => LabelW + (t - from).TotalSeconds / (to - from).TotalSeconds * plotW;
            dc.DrawRectangle(PlotBrushes.Bg, null, new Rect(LabelW, 0, plotW, H - AxisH));
            var grid = new Pen(PlotBrushes.Grid, 1);

            // hour lines (local time)
            var first = new DateTime(from.ToLocalTime().Year, from.ToLocalTime().Month, from.ToLocalTime().Day, from.ToLocalTime().Hour, 0, 0, DateTimeKind.Local).AddHours(1);
            for (var t = first; t.ToUniversalTime() < to; t = t.AddHours(1))
            {
                var x = X(t.ToUniversalTime());
                dc.DrawLine(grid, new Point(x, 0), new Point(x, H - AxisH));
                var ft = PlotBrushes.Label(t.ToString("HH", CultureInfo.InvariantCulture), 10, PlotBrushes.Text);
                dc.DrawText(ft, new Point(x - ft.Width / 2, H - AxisH + 2));
            }
            if (passes == null || passes.Count == 0) return;

            var names = passes.Select(p => p.Name).Distinct().ToList();
            for (var i = 0; i < names.Count; i++)
            {
                var y = i * RowH;
                if (y + RowH > H - AxisH) break;
                if (i % 2 == 1) dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)), null, new Rect(0, y, W, RowH));
                var lab = PlotBrushes.Label(names[i], 11, Brushes.White);
                lab.MaxTextWidth = LabelW - 8; lab.MaxLineCount = 1; lab.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(lab, new Point(4, y + (RowH - lab.Height) / 2));
            }
            foreach (var p in passes)
            {
                if (p.EndUtc < from || p.StartUtc > to) continue;
                var row = names.IndexOf(p.Name);
                var y = row * RowH;
                if (y + RowH > H - AxisH) continue;
                var x1 = Math.Max(LabelW, X(p.StartUtc)); var x2 = Math.Min(LabelW + plotW, X(p.EndUtc));
                if (x2 - x1 < 2) x2 = x1 + 2;
                var rect = new Rect(x1, y + 3, x2 - x1, RowH - 6);
                var col = Quality(p.MaxElevationDeg);
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(200, col.R, col.G, col.B)), null, rect, 3, 3);
                if (rect.Width > 26)
                {
                    var ft = PlotBrushes.Label($"{p.MaxElevationDeg:0}°", 10, Brushes.Black);
                    dc.DrawText(ft, new Point(rect.X + 3, rect.Y + (rect.Height - ft.Height) / 2));
                }
                _hits.Add((rect, p));
            }
            var now = X(DateTime.UtcNow);
            if (now >= LabelW && now <= LabelW + plotW) dc.DrawLine(new Pen(Brushes.White, 1) { DashStyle = DashStyles.Dash }, new Point(now, 0), new Point(now, H - AxisH));
        }
    }
}
