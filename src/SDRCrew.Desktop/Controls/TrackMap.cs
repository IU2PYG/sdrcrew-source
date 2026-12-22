using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;

namespace SDRCrew.Desktop.Controls
{
    public enum TrackShape { Ship, Dot, Square, Diamond, Plane, Helicopter }

    // Anything the map can draw: a vessel, a base station, a buoy...
    public interface ITrackItem
    {
        double? MapLat { get; }
        double? MapLon { get; }
        /// <summary>Direction the symbol points to, degrees clockwise from north; null for a plain marker.</summary>
        double? MapHeading { get; }
        string MapLabel { get; }
        Color MapColor { get; }
        TrackShape MapShape { get; }
        /// <summary>A picture (emoji) drawn instead of the shape, in the item's colour; null = the shape.</summary>
        string? MapGlyph => null;
        bool MapStale { get; }
        /// <summary>A halo pulses around the item while true (a radio that is transmitting now).</summary>
        bool MapBlink => false;
        IReadOnlyList<(double Lat, double Lon)> MapTrail { get; }
        /// <summary>Planned route (origin and destination airports), drawn as a dashed line while the item is selected.</summary>
        TrackRoute? MapRoute => null;
        /// <summary>What to tell about the item in the card that opens when it is clicked on a map with <see cref="TrackMap.ShowInfoCard"/> (label, value); null = no card for this item.</summary>
        IReadOnlyList<(string Label, string Value)>? MapInfo => null;
    }

    public sealed record TrackRoute(double FromLat, double FromLon, string FromLabel, double ToLat, double ToLon, string ToLabel);

    // OpenStreetMap slippy map with tracked items on top: heading-rotated symbols, trails and labels. Drag to pan, wheel to
    // zoom, click an item to select it. Fits the items once when the first positions arrive (and on Fit()), then stays where
    // the user put it. Same tiles and cache as the ADS-B map (OsmTileCache).
    public class TrackMap : FrameworkElement
    {
        private const int MinZoom = 2;
        private const int MaxZoom = 17;
        private const double TileSize = 256;

        private static readonly Brush PlaceholderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27)));
        private static readonly Brush BadgeBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xd0, 0x0b, 0x12, 0x20)));
        private static readonly Brush TextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xf1, 0xf5, 0xf9)));
        private static readonly Brush MutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x9c, 0xa8, 0xbb)));
        private static readonly Brush AccentBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3b, 0x9e, 0xff)));
        private static readonly Pen CasingPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xb0, 0x0b, 0x12, 0x20)), 3.4) { LineJoin = PenLineJoin.Round });
        private static readonly Pen OutlinePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x0b, 0x12, 0x20)), 1.2));

        // vessel outline pointing up (north), about 20 units long
        private static readonly Geometry ShipShape = Freeze(Geometry.Parse("M0,-10 L5,-3 L5,8 L-5,8 L-5,-3 Z"));

        // aircraft outline pointing up (north), about 22 units long
        private static readonly Geometry PlaneShape = Freeze(Geometry.Parse("M0,-11 L1.6,-5 L10,1 L10,3.4 L1.6,1.4 L1.2,7 L4,9 L4,10.6 L0,9.6 L-4,10.6 L-4,9 L-1.2,7 L-1.6,1.4 L-10,3.4 L-10,1 L-1.6,-5 Z"));

        // helicopter seen from above (nose up): cabin, tail boom with fin and the two crossed rotor blades
        private static readonly Geometry HeliShape = Freeze(Geometry.Parse(
            "M0,-6 C3,-6 4,-2 4,2 L1,3 L1,10 L3,11 L3,12.5 L-3,12.5 L-3,11 L-1,10 L-1,3 L-4,2 C-4,-2 -3,-6 0,-6 Z " +
            "M-10,-7 L-8.8,-8.2 L10,7 L8.8,8.2 Z M10,-7 L8.8,-8.2 L-10,7 L-8.8,8.2 Z"));

        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
            nameof(Items), typeof(IEnumerable), typeof(TrackMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty SelectedProperty = DependencyProperty.Register(
            nameof(Selected), typeof(ITrackItem), typeof(TrackMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ReceiverLatProperty = DependencyProperty.Register(
            nameof(ReceiverLat), typeof(double?), typeof(TrackMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ReceiverLonProperty = DependencyProperty.Register(
            nameof(ReceiverLon), typeof(double?), typeof(TrackMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ShowTrailsProperty = DependencyProperty.Register(
            nameof(ShowTrails), typeof(bool), typeof(TrackMap), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty VersionProperty = DependencyProperty.Register(
            nameof(Version), typeof(int), typeof(TrackMap), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

        public IEnumerable? Items { get => (IEnumerable?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
        public ITrackItem? Selected { get => (ITrackItem?)GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }
        public double? ReceiverLat { get => (double?)GetValue(ReceiverLatProperty); set => SetValue(ReceiverLatProperty, value); }
        public double? ReceiverLon { get => (double?)GetValue(ReceiverLonProperty); set => SetValue(ReceiverLonProperty, value); }
        public bool ShowTrails { get => (bool)GetValue(ShowTrailsProperty); set => SetValue(ShowTrailsProperty, value); }

        public static readonly DependencyProperty TrailsSelectedOnlyProperty = DependencyProperty.Register(
            nameof(TrailsSelectedOnly), typeof(bool), typeof(TrackMap), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
        /// <summary>Draw the trail only for the selected item (keeps busy maps readable).</summary>
        public bool TrailsSelectedOnly { get => (bool)GetValue(TrailsSelectedOnlyProperty); set => SetValue(TrailsSelectedOnlyProperty, value); }
        public int Version { get => (int)GetValue(VersionProperty); set => SetValue(VersionProperty, value); }

        public static readonly DependencyProperty RangeKmProperty = DependencyProperty.Register(
            nameof(RangeKm), typeof(double?), typeof(TrackMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        /// <summary>When set, a dashed circle of this radius (km) is drawn around the receiver: the reach of a VHF call heard here.</summary>
        public double? RangeKm { get => (double?)GetValue(RangeKmProperty); set => SetValue(RangeKmProperty, value); }

        public event EventHandler<ITrackItem?>? ItemPicked;

        /// <summary>A click on an item that has <see cref="ITrackItem.MapInfo"/> opens a card with its details next to it, on the map itself (a click elsewhere, or the cross, closes it).</summary>
        public static readonly DependencyProperty ShowInfoCardProperty = DependencyProperty.Register(
            nameof(ShowInfoCard), typeof(bool), typeof(TrackMap), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, (d, e) => { if (!(bool)e.NewValue) ((TrackMap)d)._infoItem = null; }));
        public bool ShowInfoCard { get => (bool)GetValue(ShowInfoCardProperty); set => SetValue(ShowInfoCardProperty, value); }
        private ITrackItem? _infoItem; private Rect _infoRect, _closeRect;
        /// <summary>How near (pixels) a click must be to an item to pick it: the symbols are small, so this is generous.</summary>
        private const double PickRadius = 20;
        /// <summary>Raised with the clicked position when <see cref="PickMode"/> is on (the click then does not select anything).</summary>
        public event EventHandler<(double Lat, double Lon)>? PositionPicked;
        private bool _pickMode;
        public bool PickMode { get => _pickMode; set { _pickMode = value; Cursor = value ? System.Windows.Input.Cursors.Cross : null; } }

        private double _centerLat = 44.0, _centerLon = 12.0;
        private int _zoom = 6;
        private bool _needsFit = true;
        private Point _pressPoint;
        private double _pressCx, _pressCy;
        private bool _pressed, _dragged;
        private readonly List<(ITrackItem Item, Point Pt)> _hits = new();

        private readonly DispatcherTimer _blinkTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
        private bool _blinkOn, _blinkDrawn;

        public TrackMap()
        {
            ClipToBounds = true;
            MapFullscreen.Attach(this);
            _blinkTimer.Tick += (_, __) => BlinkTick();
            Loaded += (_, __) => { OsmTileCache.Instance.TilesArrived += OnTilesArrived; _blinkTimer.Start(); };
            Unloaded += (_, __) => { OsmTileCache.Instance.TilesArrived -= OnTilesArrived; _blinkTimer.Stop(); };
        }

        // redraws only while something blinks (and once more when it stops, to take the halo away)
        private void BlinkTick()
        {
            if (!IsVisible) return;
            var any = Items?.Cast<ITrackItem>().Any(a => a.MapBlink) == true;
            if (!any && !_blinkDrawn) return;
            _blinkOn = any && !_blinkOn;
            InvalidateVisual();
        }

        private void OnTilesArrived() => InvalidateVisual();

        public void ZoomBy(int delta)
        {
            var z = Math.Clamp(_zoom + delta, MinZoom, MaxZoom);
            if (z == _zoom) return;
            _needsFit = false; _zoom = z; InvalidateVisual();
        }

        public void Fit() { _needsFit = true; InvalidateVisual(); }

        /// <summary>The rectangle of the world on screen (south, west, north, east) and the zoom, for layers that load only what is in view.</summary>
        public (double South, double West, double North, double East, int Zoom) GetView()
        {
            var w = ActualWidth; var h = ActualHeight; var z = _zoom;
            var cx = LonToX(_centerLon, z); var cy = LatToY(_centerLat, z);
            return (YToLat(cy + h / 2, z), XToLon(cx - w / 2, z), YToLat(cy - h / 2, z), XToLon(cx + w / 2, z), z);
        }

        public void CenterOn(double lat, double lon, int minZoom = 9)
        {
            _needsFit = false; _centerLat = lat; _centerLon = lon; _zoom = Math.Max(_zoom, minZoom); InvalidateVisual();
        }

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

        private List<ITrackItem> Positioned() =>
            (Items?.Cast<ITrackItem>() ?? Enumerable.Empty<ITrackItem>()).Where(a => a.MapLat != null && a.MapLon != null).ToList();

        private void FitTo(List<ITrackItem> items, double w, double h)
        {
            var lats = items.Select(a => a.MapLat!.Value).ToList();
            var lons = items.Select(a => a.MapLon!.Value).ToList();
            if (ReceiverLat is double rla && ReceiverLon is double rlo) { lats.Add(rla); lons.Add(rlo); }
            if (lats.Count == 0) return;
            double minLat = lats.Min(), maxLat = lats.Max(), minLon = lons.Min(), maxLon = lons.Max();
            var zoom = MinZoom;
            for (var z = 12; z >= MinZoom; z--)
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
            var w = ActualWidth; var h = ActualHeight;
            _hits.Clear();
            dc.DrawRectangle(PlaceholderBrush, null, new Rect(0, 0, w, h));
            if (w < 50 || h < 50) return;

            var items = Positioned();
            if (_needsFit && (items.Count > 0 || ReceiverLat != null))
            {
                FitTo(items, w, h);
                _needsFit = items.Count == 0;   // with only the receiver known, refit once the first items show up
            }

            var z = _zoom;
            var cx = LonToX(_centerLon, z);
            var cy = LatToY(_centerLat, z);
            Point Project(double lat, double lon) => new(w / 2 + LonToX(lon, z) - cx, h / 2 + LatToY(lat, z) - cy);

            var tilesPerSide = 1 << z;
            var x0 = (int)Math.Floor((cx - w / 2) / TileSize);
            var x1 = (int)Math.Floor((cx + w / 2) / TileSize);
            var y0 = Math.Max(0, (int)Math.Floor((cy - h / 2) / TileSize));
            var y1 = Math.Min(tilesPerSide - 1, (int)Math.Floor((cy + h / 2) / TileSize));
            for (var ty = y0; ty <= y1; ty++)
                for (var tx = x0; tx <= x1; tx++)
                {
                    var wrapped = ((tx % tilesPerSide) + tilesPerSide) % tilesPerSide;
                    var rect = new Rect(Math.Round(w / 2 + tx * TileSize - cx), Math.Round(h / 2 + ty * TileSize - cy), TileSize, TileSize);
                    var tile = OsmTileCache.Instance.TryGet(z, wrapped, ty);
                    if (tile != null) dc.DrawImage(tile, rect);
                }

            if (ShowTrails)
                foreach (var a in items)
                {
                    if (TrailsSelectedOnly && !ReferenceEquals(a, Selected)) continue;
                    var trail = a.MapTrail;
                    if (trail.Count < 2) continue;
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        ctx.BeginFigure(Project(trail[0].Lat, trail[0].Lon), false, false);
                        for (var i = 1; i < trail.Count; i++) ctx.LineTo(Project(trail[i].Lat, trail[i].Lon), true, true);
                    }
                    geo.Freeze();
                    dc.DrawGeometry(null, CasingPen, geo);
                    dc.DrawGeometry(null, new Pen(new SolidColorBrush(a.MapColor), 1.8) { LineJoin = PenLineJoin.Round }, geo);
                }

            if (Selected?.MapRoute is { } route)
            {
                var from = Project(route.FromLat, route.FromLon); var to = Project(route.ToLat, route.ToLon);
                var line = new Pen(new SolidColorBrush(Selected.MapColor) { Opacity = 0.75 }, 1.6) { DashStyle = new DashStyle(new double[] { 4, 4 }, 0) };
                dc.DrawLine(line, from, to);
                foreach (var (pt, label) in new[] { (from, route.FromLabel), (to, route.ToLabel) })
                {
                    dc.DrawEllipse(BadgeBrush, new Pen(AccentBrush, 2), pt, 5, 5);
                    Badge(dc, label, pt.X + 8, pt.Y - 8, TextBrush);
                }
            }

            if (ReceiverLat is double rl && ReceiverLon is double ro)
            {
                var p = Project(rl, ro);
                dc.DrawEllipse(BadgeBrush, new Pen(AccentBrush, 2), p, 7, 7);
                dc.DrawEllipse(AccentBrush, null, p, 2.5, 2.5);
                if (RangeKm is double rk && rk > 0)
                {
                    // metres per pixel at this latitude and zoom (256-pixel tiles)
                    var mpp = 40075016.686 * Math.Cos(rl * Math.PI / 180) / (TileSize * (1 << z));
                    var rpx = rk * 1000 / mpp;
                    var ringPen = new Pen(new SolidColorBrush(Color.FromRgb(0x3b, 0x9e, 0xff)) { Opacity = 0.85 }, 1.6) { DashStyle = new DashStyle(new double[] { 5, 4 }, 0) };
                    dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x14, 0x3b, 0x9e, 0xff)), ringPen, p, rpx, rpx);
                    Badge(dc, "VHF ~" + rk.ToString("0", CultureInfo.InvariantCulture) + " km", p.X + 6, p.Y - rpx - 20, MutedBrush);
                }
            }

            var labelAll = items.Count <= 50 && z >= 7;
            _blinkDrawn = false;
            foreach (var a in items)
            {
                var pt = Project(a.MapLat!.Value, a.MapLon!.Value);
                if (pt.X < -40 || pt.Y < -40 || pt.X > w + 40 || pt.Y > h + 40) continue;
                if (a.MapBlink)
                {
                    _blinkDrawn = true;
                    dc.DrawEllipse(new SolidColorBrush(a.MapColor) { Opacity = _blinkOn ? 0.45 : 0.12 }, new Pen(new SolidColorBrush(a.MapColor) { Opacity = _blinkOn ? 1 : 0.35 }, 2), pt, _blinkOn ? 18 : 12, _blinkOn ? 18 : 12);
                }
                var fill = new SolidColorBrush(a.MapColor) { Opacity = a.MapStale ? 0.45 : 1 };

                if (a.MapGlyph is string glyph)
                {
                    // a round plate in the colour of the category with the picture of the station on it
                    dc.DrawEllipse(BadgeBrush, new Pen(fill, 1.6), pt, 12.5, 12.5);
                    var gt = new FormattedText(glyph, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Emoji, Segoe UI Symbol"), 15.5, fill, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                    dc.DrawText(gt, new Point(pt.X - gt.Width / 2, pt.Y - gt.Height / 2));
                    if (a.MapHeading is double hd)
                    {
                        // a small arrow on the rim of the plate: where the vessel is heading
                        dc.PushTransform(new RotateTransform(hd, pt.X, pt.Y));
                        var tick = new StreamGeometry();
                        using (var c = tick.Open())
                        {
                            c.BeginFigure(new Point(pt.X, pt.Y - 20), true, true);
                            c.LineTo(new Point(pt.X + 4.5, pt.Y - 13), true, false);
                            c.LineTo(new Point(pt.X - 4.5, pt.Y - 13), true, false);
                        }
                        tick.Freeze();
                        dc.DrawGeometry(fill, OutlinePen, tick);
                        dc.Pop();
                    }
                    _hits.Add((a, pt));
                    var sel = ReferenceEquals(a, Selected);
                    if (sel) dc.DrawEllipse(null, new Pen(AccentBrush, 2.2), pt, 17, 17);
                    if (labelAll || sel) Badge(dc, a.MapLabel, pt.X + 15, pt.Y - 20, sel ? TextBrush : MutedBrush);
                    continue;
                }

                switch (a.MapShape)
                {
                    case TrackShape.Ship when a.MapHeading != null:
                        var g = ShipShape.Clone();
                        var tg = new TransformGroup();
                        tg.Children.Add(new ScaleTransform(0.9, 0.9));
                        tg.Children.Add(new RotateTransform(a.MapHeading.Value));
                        tg.Children.Add(new TranslateTransform(pt.X, pt.Y));
                        g.Transform = tg;
                        dc.DrawGeometry(fill, OutlinePen, g);
                        break;
                    case TrackShape.Plane or TrackShape.Helicopter:
                        var pg = (a.MapShape == TrackShape.Helicopter ? HeliShape : PlaneShape).Clone();
                        var ptg = new TransformGroup();
                        ptg.Children.Add(new ScaleTransform(0.95, 0.95));
                        ptg.Children.Add(new RotateTransform(a.MapHeading ?? 0));
                        ptg.Children.Add(new TranslateTransform(pt.X, pt.Y));
                        pg.Transform = ptg;
                        dc.DrawGeometry(fill, OutlinePen, pg);
                        break;
                    case TrackShape.Square:
                        dc.DrawRectangle(fill, OutlinePen, new Rect(pt.X - 5, pt.Y - 5, 10, 10));
                        break;
                    case TrackShape.Diamond:
                        var d = new StreamGeometry();
                        using (var ctx = d.Open())
                        {
                            ctx.BeginFigure(new Point(pt.X, pt.Y - 7), true, true);
                            ctx.LineTo(new Point(pt.X + 6, pt.Y), true, false);
                            ctx.LineTo(new Point(pt.X, pt.Y + 7), true, false);
                            ctx.LineTo(new Point(pt.X - 6, pt.Y), true, false);
                        }
                        d.Freeze();
                        dc.DrawGeometry(fill, OutlinePen, d);
                        break;
                    default:
                        dc.DrawEllipse(fill, OutlinePen, pt, 5, 5);
                        break;
                }
                _hits.Add((a, pt));

                var selected = ReferenceEquals(a, Selected);
                if (selected) dc.DrawEllipse(null, new Pen(AccentBrush, 2.2), pt, 15, 15);
                if (labelAll || selected) Badge(dc, a.MapLabel, pt.X + 12, pt.Y - 18, selected ? TextBrush : MutedBrush);
            }

            DrawInfoCard(dc, w, h);
            MapFullscreen.Draw(this, dc);

            var ft = Formatted(SDRCrew.Desktop.Infrastructure.MapStyle.Attribution, 10.5, TextBrush);
            var rect2 = new Rect(w - ft.Width - 16, h - ft.Height - 8, ft.Width + 12, ft.Height + 4);
            dc.DrawRoundedRectangle(BadgeBrush, null, rect2, 4, 4);
            dc.DrawText(ft, new Point(rect2.X + 6, rect2.Y + 2));
        }

        // The card of the item that was clicked: a title and rows of label / value, beside the item, kept inside the map. It is redrawn at every render, so it follows the
        // item when it moves, when the map is dragged or zoomed, and shows the latest values.
        private void DrawInfoCard(DrawingContext dc, double w, double h)
        {
            _infoRect = Rect.Empty; _closeRect = Rect.Empty;
            if (!ShowInfoCard || _infoItem == null) return;
            var hit = _hits.FirstOrDefault(x => ReferenceEquals(x.Item, _infoItem));
            if (hit.Item == null || _infoItem.MapInfo is not { Count: > 0 } rows) { if (hit.Item == null && !Positioned().Contains(_infoItem)) _infoItem = null; return; }
            var title = Formatted(_infoItem.MapLabel, 13, TextBrush); title.SetFontWeight(FontWeights.SemiBold);
            var labels = new List<FormattedText>(); var values = new List<FormattedText>(); double wl = 0, wv = 0, rowsH = 0;
            foreach (var (l, v) in rows)
            {
                var a = Formatted(l, 11.5, MutedBrush); var b = Formatted(v, 11.5, TextBrush); b.MaxTextWidth = 260;
                labels.Add(a); values.Add(b); wl = Math.Max(wl, a.Width); wv = Math.Max(wv, b.Width); rowsH += Math.Max(a.Height, b.Height) + 2;
            }
            const double pad = 10, gap = 10, close = 18;
            var cw = Math.Max(title.Width + close + 8, wl + gap + wv) + 2 * pad; var ch = title.Height + 6 + rowsH + 2 * pad;
            // beside the item (to the right and above); on the other side when it would leave the map
            var x = hit.Pt.X + 20; var y = hit.Pt.Y - ch / 2;
            if (x + cw > w - 6) x = hit.Pt.X - 20 - cw;
            x = Math.Clamp(x, 6, Math.Max(6, w - cw - 6)); y = Math.Clamp(y, 6, Math.Max(6, h - ch - 6));
            _infoRect = new Rect(x, y, cw, ch);
            dc.DrawLine(new Pen(AccentBrush, 1.2), hit.Pt, new Point(Math.Clamp(hit.Pt.X, x, x + cw), Math.Clamp(hit.Pt.Y, y, y + ch)));
            dc.DrawRoundedRectangle(BadgeBrush, new Pen(AccentBrush, 1.5), _infoRect, 7, 7);
            dc.DrawText(title, new Point(x + pad, y + pad));
            _closeRect = new Rect(x + cw - close - 4, y + 4, close, close);
            var cross = Formatted("✕", 12, MutedBrush); dc.DrawText(cross, new Point(_closeRect.X + (close - cross.Width) / 2, _closeRect.Y + (close - cross.Height) / 2));
            var ty = y + pad + title.Height + 6;
            for (var i = 0; i < labels.Count; i++)
            {
                dc.DrawText(labels[i], new Point(x + pad, ty)); dc.DrawText(values[i], new Point(x + pad + wl + gap, ty));
                ty += Math.Max(labels[i].Height, values[i].Height) + 2;
            }
        }

        private void Badge(DrawingContext dc, string text, double x, double y, Brush brush)
        {
            var ft = Formatted(text, 11, brush);
            dc.DrawRoundedRectangle(BadgeBrush, null, new Rect(x - 4, y - 1, ft.Width + 8, ft.Height + 2), 4, 4);
            dc.DrawText(ft, new Point(x, y));
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Focus(); CaptureMouse();
            _pressed = true; _dragged = false;
            _pressPoint = e.GetPosition(this);
            _pressCx = LonToX(_centerLon, _zoom);
            _pressCy = LatToY(_centerLat, _zoom);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_pressed)
            {
                if (!_pickMode && ShowInfoCard)
                {
                    var q = e.GetPosition(this);
                    Cursor = _infoItem != null && _closeRect.Contains(q) ? System.Windows.Input.Cursors.Hand
                           : _hits.Any(hh => (hh.Pt - q).Length <= PickRadius) ? System.Windows.Input.Cursors.Hand : null;
                }
                return;
            }
            var d = e.GetPosition(this) - _pressPoint;
            if (!_dragged && d.Length < 4) return;
            _dragged = true; _needsFit = false;
            _centerLon = XToLon(_pressCx - d.X, _zoom);
            _centerLat = YToLat(Math.Clamp(_pressCy - d.Y, 0, WorldSize(_zoom)), _zoom);
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            ReleaseMouseCapture();
            var wasDrag = _dragged;
            _pressed = false; _dragged = false;
            if (wasDrag) return;
            var p = e.GetPosition(this);
            if (_pickMode)
            {
                var z0 = _zoom; var cx0 = LonToX(_centerLon, z0); var cy0 = LatToY(_centerLat, z0);
                PositionPicked?.Invoke(this, (YToLat(cy0 + p.Y - ActualHeight / 2, z0), XToLon(cx0 + p.X - ActualWidth / 2, z0)));
                return;
            }
            // a click on the card is for the card: the cross closes it, anywhere else on it nothing happens (the item underneath is not picked)
            if (ShowInfoCard && _infoItem != null && _infoRect.Contains(p))
            {
                if (_closeRect.Contains(p)) { _infoItem = null; InvalidateVisual(); }
                return;
            }
            var best = _hits.Select(hit => (hit.Item, D: (hit.Pt - p).Length)).OrderBy(x => x.D).FirstOrDefault();
            var picked = best.Item != null && best.D <= PickRadius ? best.Item : null;
            if (ShowInfoCard) { _infoItem = picked?.MapInfo != null ? picked : null; InvalidateVisual(); }
            ItemPicked?.Invoke(this, picked);
        }

        // Right click: coordinates of the nearest item (within the pick radius) or of the clicked point -> copy / open in Google Maps.
        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseRightButtonUp(e);
            if (_pickMode) return;
            var p = e.GetPosition(this);
            var best = _hits.Select(hit => (hit.Item, D: (hit.Pt - p).Length)).OrderBy(x => x.D).FirstOrDefault();
            if (best.Item is { MapLat: { } la, MapLon: { } lo } && best.D <= PickRadius)
            {
                Infrastructure.MapCoordMenu.Show(this, la, lo, best.Item.MapLabel);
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
            var p = e.GetPosition(this);
            var w = ActualWidth; var h = ActualHeight;
            var cx = LonToX(_centerLon, _zoom); var cy = LatToY(_centerLat, _zoom);
            var lon = XToLon(cx + (p.X - w / 2), _zoom);
            var lat = YToLat(cy + (p.Y - h / 2), _zoom);
            _needsFit = false; _zoom = newZoom;
            _centerLon = XToLon(LonToX(lon, newZoom) - (p.X - w / 2), newZoom);
            _centerLat = YToLat(Math.Clamp(LatToY(lat, newZoom) - (p.Y - h / 2), 0, WorldSize(newZoom)), newZoom);
            InvalidateVisual();
            e.Handled = true;
        }

        private FormattedText Formatted(string s, double size, Brush brush) =>
            new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }
}
