using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SDRCrew.Desktop.Infrastructure;

namespace SDRCrew.Desktop.Views.Adsb
{
    // OpenStreetMap slippy map (Web Mercator tiles) with the tracked aircraft drawn on top: altitude-coloured
    // symbols rotated to their track, position trails and labels. Drag to pan, wheel to zoom, click an
    // aircraft to select it. The view fits the traffic once when the first positions arrive (and on Fit());
    // after that it stays where the user put it instead of chasing the aircraft.
    public class AdsbMap : FrameworkElement
    {
        private const int MinZoom = 3;
        private const int MaxZoom = 14;
        private const double TileSize = 256;

        private static readonly Brush PlaceholderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27)));
        private static readonly Brush BadgeBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xd0, 0x0b, 0x12, 0x20)));
        private static readonly Brush TextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xf1, 0xf5, 0xf9)));
        private static readonly Brush MutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x9c, 0xa8, 0xbb)));
        private static readonly Brush AccentBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3b, 0x9e, 0xff)));
        private static readonly Pen CasingPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xb0, 0x0b, 0x12, 0x20)), 3.6) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        private static readonly Pen OutlinePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x0b, 0x12, 0x20)), 1.2));

        // Aircraft outline pointing up (north), roughly 20 units tall.
        private static readonly Geometry PlaneShape = Freeze(Geometry.Parse(
            "M0,-10 L2,-3 L10,2 L10,4 L2,2.5 L1.5,8 L4,9.5 L4,10.5 L0,9.5 L-4,10.5 L-4,9.5 L-1.5,8 L-2,2.5 L-10,4 L-10,2 L-2,-3 Z"));

        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
            nameof(Items), typeof(IEnumerable), typeof(AdsbMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty SelectedProperty = DependencyProperty.Register(
            nameof(Selected), typeof(AircraftItem), typeof(AdsbMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ReceiverLatProperty = DependencyProperty.Register(
            nameof(ReceiverLat), typeof(double?), typeof(AdsbMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ReceiverLonProperty = DependencyProperty.Register(
            nameof(ReceiverLon), typeof(double?), typeof(AdsbMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ShowTrailsProperty = DependencyProperty.Register(
            nameof(ShowTrails), typeof(bool), typeof(AdsbMap), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty VersionProperty = DependencyProperty.Register(
            nameof(Version), typeof(int), typeof(AdsbMap), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

        public IEnumerable? Items { get => (IEnumerable?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
        public AircraftItem? Selected { get => (AircraftItem?)GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }
        public double? ReceiverLat { get => (double?)GetValue(ReceiverLatProperty); set => SetValue(ReceiverLatProperty, value); }
        public double? ReceiverLon { get => (double?)GetValue(ReceiverLonProperty); set => SetValue(ReceiverLonProperty, value); }
        public bool ShowTrails { get => (bool)GetValue(ShowTrailsProperty); set => SetValue(ShowTrailsProperty, value); }
        public int Version { get => (int)GetValue(VersionProperty); set => SetValue(VersionProperty, value); }

        public event EventHandler<AircraftItem?>? AircraftPicked;

        private double _centerLat = 45.0;
        private double _centerLon = 10.0;
        private int _zoom = 6;
        private bool _needsFit = true;

        private Point _pressPoint;
        private double _pressCx, _pressCy;
        private bool _pressed, _dragged;
        private readonly List<(AircraftItem Item, Point Pt)> _hits = new();

        public AdsbMap()
        {
            SDRCrew.Desktop.Controls.MapFullscreen.Attach(this);
            ClipToBounds = true;
            Loaded += (_, __) => OsmTileCache.Instance.TilesArrived += OnTilesArrived;
            Unloaded += (_, __) => OsmTileCache.Instance.TilesArrived -= OnTilesArrived;
        }

        private void OnTilesArrived() => InvalidateVisual();

        // ---- public view controls ----
        public void ZoomBy(int delta) => SetZoomKeepingCenter(_zoom + delta);

        // Fit the receiver and every positioned aircraft in view.
        public void Fit()
        {
            _needsFit = true;
            InvalidateVisual();
        }

        public void CenterOnReceiver()
        {
            if (ReceiverLat is not double la || ReceiverLon is not double lo) return;
            _needsFit = false;
            _centerLat = la; _centerLon = lo;
            _zoom = Math.Max(_zoom, 8);
            InvalidateVisual();
        }

        // ---- Web Mercator ----
        private static double WorldSize(int z) => TileSize * (1 << z);
        private static double LonToX(double lon, int z) => (lon + 180) / 360 * WorldSize(z);

        private static double LatToY(double lat, int z)
        {
            var s = Math.Clamp(Math.Sin(lat * Math.PI / 180), -0.9999, 0.9999);
            return (0.5 - Math.Log((1 + s) / (1 - s)) / (4 * Math.PI)) * WorldSize(z);
        }

        private static double XToLon(double x, int z) => x / WorldSize(z) * 360 - 180;

        private static double YToLat(double y, int z)
        {
            var n = Math.PI - 2 * Math.PI * y / WorldSize(z);
            return 180 / Math.PI * Math.Atan(0.5 * (Math.Exp(n) - Math.Exp(-n)));
        }

        private void SetZoomKeepingCenter(int zoom)
        {
            zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
            if (zoom == _zoom) return;
            _needsFit = false;
            _zoom = zoom;
            InvalidateVisual();
        }

        private List<AircraftItem> Positioned() =>
            (Items?.Cast<AircraftItem>() ?? Enumerable.Empty<AircraftItem>()).Where(a => a.Lat != null && a.Lon != null).ToList();

        private void FitTo(List<AircraftItem> positioned, double w, double h)
        {
            var lats = positioned.Select(a => a.Lat!.Value).ToList();
            var lons = positioned.Select(a => a.Lon!.Value).ToList();
            if (ReceiverLat is double rla && ReceiverLon is double rlo) { lats.Add(rla); lons.Add(rlo); }
            if (lats.Count == 0) return;

            double minLat = lats.Min(), maxLat = lats.Max(), minLon = lons.Min(), maxLon = lons.Max();
            var zoom = MinZoom;
            for (var z = 10; z >= MinZoom; z--)
            {
                var pw = LonToX(maxLon, z) - LonToX(minLon, z);
                var ph = LatToY(minLat, z) - LatToY(maxLat, z);
                if (pw <= w * 0.78 && ph <= h * 0.78) { zoom = z; break; }
            }
            _zoom = zoom;
            _centerLat = (minLat + maxLat) / 2;
            _centerLon = (minLon + maxLon) / 2;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth;
            var h = ActualHeight;
            _hits.Clear();
            dc.DrawRectangle(PlaceholderBrush, null, new Rect(0, 0, w, h));
            if (w < 50 || h < 50) return;

            var positioned = Positioned();
            if (_needsFit && (positioned.Count > 0 || ReceiverLat != null))
            {
                FitTo(positioned, w, h);
                // With only the receiver known, refit once the first aircraft show up.
                _needsFit = positioned.Count == 0;
            }

            var z = _zoom;
            var cx = LonToX(_centerLon, z);
            var cy = LatToY(_centerLat, z);
            Point Project(double lat, double lon) => new(w / 2 + LonToX(lon, z) - cx, h / 2 + LatToY(lat, z) - cy);

            // ---- tiles ----
            var tilesPerSide = 1 << z;
            var x0 = (int)Math.Floor((cx - w / 2) / TileSize);
            var x1 = (int)Math.Floor((cx + w / 2) / TileSize);
            var y0 = Math.Max(0, (int)Math.Floor((cy - h / 2) / TileSize));
            var y1 = Math.Min(tilesPerSide - 1, (int)Math.Floor((cy + h / 2) / TileSize));
            for (var ty = y0; ty <= y1; ty++)
            {
                for (var tx = x0; tx <= x1; tx++)
                {
                    var wrapped = ((tx % tilesPerSide) + tilesPerSide) % tilesPerSide;
                    // integer pixel origin: fractional positions leave hairline seams between tiles
                    var rect = new Rect(Math.Round(w / 2 + tx * TileSize - cx), Math.Round(h / 2 + ty * TileSize - cy), TileSize, TileSize);
                    var tile = OsmTileCache.Instance.TryGet(z, wrapped, ty);
                    if (tile != null) dc.DrawImage(tile, rect);
                }
            }

            // ---- trails (under the symbols) ----
            if (ShowTrails)
            {
                foreach (var a in positioned)
                {
                    if (a.Trail.Count < 2) continue;
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        ctx.BeginFigure(Project(a.Trail[0].Lat, a.Trail[0].Lon), false, false);
                        for (var i = 1; i < a.Trail.Count; i++) ctx.LineTo(Project(a.Trail[i].Lat, a.Trail[i].Lon), true, true);
                    }
                    geo.Freeze();
                    dc.DrawGeometry(null, CasingPen, geo);
                    var c = AdsbColors.ForAltitude(a.AltitudeFt);
                    dc.DrawGeometry(null, new Pen(new SolidColorBrush(c), 1.9) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, geo);
                }
            }

            // ---- receiver ----
            if (ReceiverLat is double rl && ReceiverLon is double ro)
            {
                var p = Project(rl, ro);
                dc.DrawEllipse(BadgeBrush, new Pen(AccentBrush, 2), p, 7, 7);
                dc.DrawEllipse(AccentBrush, null, p, 2.5, 2.5);
            }

            // ---- aircraft ----
            var labelAll = positioned.Count <= 60;
            foreach (var a in positioned)
            {
                var pt = Project(a.Lat!.Value, a.Lon!.Value);
                if (pt.X < -40 || pt.Y < -40 || pt.X > w + 40 || pt.Y > h + 40) continue;

                var fill = new SolidColorBrush(AdsbColors.ForAltitude(a.AltitudeFt)) { Opacity = a.IsStale ? 0.5 : 1 };
                var g = PlaneShape.Clone();
                var tg = new TransformGroup();
                tg.Children.Add(new ScaleTransform(1.05, 1.05));
                tg.Children.Add(new RotateTransform(a.TrackDeg ?? 0));
                tg.Children.Add(new TranslateTransform(pt.X, pt.Y));
                g.Transform = tg;
                dc.DrawGeometry(fill, OutlinePen, g);
                _hits.Add((a, pt));

                var selected = ReferenceEquals(a, Selected);
                if (selected) dc.DrawEllipse(null, new Pen(AccentBrush, 2.2), pt, 17, 17);

                if (labelAll || selected)
                {
                    var label = a.Title + (a.AltitudeFt != null ? $"  {a.FlightLevel}" : "");
                    Badge(dc, label, pt.X + 15, pt.Y - 20, selected ? TextBrush : MutedBrush);
                }
            }

            DrawLegend(dc, h);
            DrawAttribution(dc, w, h);
            SDRCrew.Desktop.Controls.MapFullscreen.Draw(this, dc);
        }

        private void DrawLegend(DrawingContext dc, double h)
        {
            const double x = 14, barW = 120, barH = 8;
            var y = h - 34;
            dc.DrawRoundedRectangle(BadgeBrush, null, new Rect(x - 8, y - 8, barW + 16, 40), 6, 6);
            var stops = new GradientStopCollection();
            foreach (var ft in new[] { 0, 10000, 20000, 30000, 40000 })
                stops.Add(new GradientStop(AdsbColors.ForAltitude(ft), ft / 40000d));
            dc.DrawRoundedRectangle(new LinearGradientBrush(stops, 0), null, new Rect(x, y, barW, barH), 3, 3);
            Text(dc, "0", x, y + 11, 10, MutedBrush);
            Text(dc, "20k", x + barW / 2 - 8, y + 11, 10, MutedBrush);
            Text(dc, "40k ft", x + barW - 24, y + 11, 10, MutedBrush);
        }

        // Required by the OpenStreetMap tile usage policy / ODbL.
        private void DrawAttribution(DrawingContext dc, double w, double h)
        {
            var ft = Formatted(SDRCrew.Desktop.Infrastructure.MapStyle.Attribution, 10.5, TextBrush);
            var rect = new Rect(w - ft.Width - 16, h - ft.Height - 8, ft.Width + 12, ft.Height + 4);
            dc.DrawRoundedRectangle(BadgeBrush, null, rect, 4, 4);
            dc.DrawText(ft, new Point(rect.X + 6, rect.Y + 2));
        }

        private void Badge(DrawingContext dc, string text, double x, double y, Brush brush)
        {
            var ft = Formatted(text, 11, brush);
            dc.DrawRoundedRectangle(BadgeBrush, null, new Rect(x - 4, y - 1, ft.Width + 8, ft.Height + 2), 4, 4);
            dc.DrawText(ft, new Point(x, y));
        }

        // ---- interaction ----
        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Focus();
            CaptureMouse();
            _pressed = true;
            _dragged = false;
            _pressPoint = e.GetPosition(this);
            _pressCx = LonToX(_centerLon, _zoom);
            _pressCy = LatToY(_centerLat, _zoom);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_pressed) return;
            var d = e.GetPosition(this) - _pressPoint;
            if (!_dragged && d.Length < 4) return;
            _dragged = true;
            _needsFit = false;
            var nx = _pressCx - d.X;
            var ny = Math.Clamp(_pressCy - d.Y, 0, WorldSize(_zoom));
            _centerLon = XToLon(nx, _zoom);
            _centerLat = YToLat(ny, _zoom);
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            ReleaseMouseCapture();
            var wasDrag = _dragged;
            _pressed = false;
            _dragged = false;
            if (wasDrag) return;

            var p = e.GetPosition(this);
            var best = _hits.Select(hit => (hit.Item, D: (hit.Pt - p).Length)).OrderBy(x => x.D).FirstOrDefault();
            AircraftPicked?.Invoke(this, best.Item != null && best.D <= 18 ? best.Item : null);
        }

        // Right click: coordinates of the nearest aircraft (within the pick radius) or of the clicked point -> copy / open in Google Maps.
        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseRightButtonUp(e);
            var p = e.GetPosition(this);
            var best = _hits.Select(hit => (hit.Item, D: (hit.Pt - p).Length)).OrderBy(x => x.D).FirstOrDefault();
            if (best.Item is { Lat: { } la, Lon: { } lo } && best.D <= 18)
            {
                Infrastructure.MapCoordMenu.Show(this, la, lo, best.Item.Callsign.Length > 0 ? best.Item.Callsign : best.Item.Icao);
                return;
            }
            var cx = LonToX(_centerLon, _zoom); var cy = LatToY(_centerLat, _zoom);
            Infrastructure.MapCoordMenu.Show(this, YToLat(cy + p.Y - ActualHeight / 2, _zoom), XToLon(cx + p.X - ActualWidth / 2, _zoom), null);
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            var newZoom = Math.Clamp(_zoom + (e.Delta > 0 ? 1 : -1), MinZoom, MaxZoom);
            if (newZoom == _zoom) return;

            // keep the geographic point under the cursor fixed while zooming
            var p = e.GetPosition(this);
            var w = ActualWidth;
            var h = ActualHeight;
            var cx = LonToX(_centerLon, _zoom);
            var cy = LatToY(_centerLat, _zoom);
            var lon = XToLon(cx + (p.X - w / 2), _zoom);
            var lat = YToLat(cy + (p.Y - h / 2), _zoom);

            _needsFit = false;
            _zoom = newZoom;
            var nx = LonToX(lon, newZoom) - (p.X - w / 2);
            var ny = Math.Clamp(LatToY(lat, newZoom) - (p.Y - h / 2), 0, WorldSize(newZoom));
            _centerLon = XToLon(nx, newZoom);
            _centerLat = YToLat(ny, newZoom);
            InvalidateVisual();
            e.Handled = true;
        }

        // ---- text ----
        private FormattedText Formatted(string s, double size, Brush brush) =>
            new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

        private void Text(DrawingContext dc, string s, double x, double y, double size, Brush brush) =>
            dc.DrawText(Formatted(s, size, brush), new Point(x, y));
    }
}
