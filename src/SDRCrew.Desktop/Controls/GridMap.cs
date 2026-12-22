using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>A station for the locator map.</summary>
    public interface IGridItem
    {
        string? MapGrid { get; }
        string MapLabel { get; }
        string MapBand { get; }
        string MapMode { get; }
        int MapSnrDb { get; }
        DateTime MapTimeUtc { get; }
        double? MapKm { get; }
    }

    // World map in the style of GridTracker: OpenStreetMap tiles with the Maidenhead grid on top, and every locator square in which a station was
    // decoded filled with the colour of its band (the most recent station decides when several share a square). Drag to pan, wheel to zoom, hover a
    // square to see who is in it. Lines from the receiver to the squares heard in the last few minutes show where the band is open.
    public class GridMap : FrameworkElement
    {
        private const int MinZoom = 1, MaxZoom = 12;
        private const double TileSize = 256;

        public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(nameof(Items), typeof(IEnumerable), typeof(GridMap),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty VersionProperty = DependencyProperty.Register(nameof(Version), typeof(int), typeof(GridMap),
            new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty BandFilterProperty = DependencyProperty.Register(nameof(BandFilter), typeof(string), typeof(GridMap),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty MaxAgeMinutesProperty = DependencyProperty.Register(nameof(MaxAgeMinutes), typeof(int), typeof(GridMap),
            new FrameworkPropertyMetadata(60, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ReceiverLocatorProperty = DependencyProperty.Register(nameof(ReceiverLocator), typeof(string), typeof(GridMap),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ShowLinesProperty = DependencyProperty.Register(nameof(ShowLines), typeof(bool), typeof(GridMap),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

        public IEnumerable? Items { get => (IEnumerable?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
        public int Version { get => (int)GetValue(VersionProperty); set => SetValue(VersionProperty, value); }
        /// <summary>Band label ("20m") to show only that band, empty for all.</summary>
        public string BandFilter { get => (string)GetValue(BandFilterProperty); set => SetValue(BandFilterProperty, value); }
        /// <summary>Only stations heard in the last N minutes; 0 = everything.</summary>
        public int MaxAgeMinutes { get => (int)GetValue(MaxAgeMinutesProperty); set => SetValue(MaxAgeMinutesProperty, value); }
        public string ReceiverLocator { get => (string)GetValue(ReceiverLocatorProperty); set => SetValue(ReceiverLocatorProperty, value); }
        public bool ShowLines { get => (bool)GetValue(ShowLinesProperty); set => SetValue(ShowLinesProperty, value); }

        public static readonly IReadOnlyDictionary<string, Color> BandColors = new Dictionary<string, Color>
        {
            ["160m"] = Color.FromRgb(0x8b, 0x5c, 0xf6), ["80m"] = Color.FromRgb(0x63, 0x66, 0xf1), ["60m"] = Color.FromRgb(0x3b, 0x82, 0xf6),
            ["40m"] = Color.FromRgb(0x06, 0xb6, 0xd4), ["30m"] = Color.FromRgb(0x14, 0xb8, 0xa6), ["20m"] = Color.FromRgb(0x22, 0xc5, 0x5e),
            ["17m"] = Color.FromRgb(0x84, 0xcc, 0x16), ["15m"] = Color.FromRgb(0xea, 0xb3, 0x08), ["12m"] = Color.FromRgb(0xf5, 0x9e, 0x0b),
            ["10m"] = Color.FromRgb(0xf9, 0x73, 0x16), ["6m"] = Color.FromRgb(0xef, 0x44, 0x44), ["4m"] = Color.FromRgb(0xec, 0x48, 0x99),
            ["2m"] = Color.FromRgb(0xd9, 0x46, 0xef), ["70cm"] = Color.FromRgb(0xc0, 0x84, 0xfc), ["23cm"] = Color.FromRgb(0x94, 0xa3, 0xb8),
        };

        private static readonly Brush PlaceholderBrush = Make(0x11, 0x18, 0x27);
        private static readonly Brush BadgeBrush = new SolidColorBrush(Color.FromArgb(0xe0, 0x0b, 0x12, 0x20));
        private static readonly Brush WhiteText = Make(0xf1, 0xf5, 0xf9);
        private static readonly Brush MutedText = Make(0xb4, 0xbf, 0xd0);
        private static readonly Pen FieldPen = new(new SolidColorBrush(Color.FromArgb(0x90, 0x10, 0x20, 0x40)), 1.2);
        private static readonly Pen SquarePen = new(new SolidColorBrush(Color.FromArgb(0x55, 0x10, 0x20, 0x40)), 0.7);
        private static Brush Make(byte r, byte g, byte b) { var br = new SolidColorBrush(Color.FromRgb(r, g, b)); br.Freeze(); return br; }

        private double _centerLat = 35, _centerLon = 10;
        private int _zoom = 3;
        private bool _fitted;
        private Point _press; private double _pressCx, _pressCy; private bool _pressed, _dragged;
        private Point _mouse; private bool _mouseIn;

        public GridMap()
        {
            SDRCrew.Desktop.Controls.MapFullscreen.Attach(this);
            ClipToBounds = true;
            Loaded += (_, __) => OsmTileCache.Instance.TilesArrived += OnTiles;
            Unloaded += (_, __) => OsmTileCache.Instance.TilesArrived -= OnTiles;
        }

        private void OnTiles() => InvalidateVisual();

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

        // south-west corner and size of the 4-character locator square (2 degrees wide, 1 high); false for anything that is not one
        private static bool Square(string? grid, out double lat0, out double lon0)
        {
            lat0 = lon0 = 0;
            if (grid is not { Length: >= 4 }) return false;
            var g = grid.ToUpperInvariant();
            if (g[0] is < 'A' or > 'R' || g[1] is < 'A' or > 'R' || !char.IsAsciiDigit(g[2]) || !char.IsAsciiDigit(g[3])) return false;
            lon0 = -180 + (g[0] - 'A') * 20 + (g[2] - '0') * 2;
            lat0 = -90 + (g[1] - 'A') * 10 + (g[3] - '0');
            return true;
        }

        private sealed record Cell(string Square, double Lat0, double Lon0, List<IGridItem> Stations);

        private List<Cell> Cells()
        {
            var now = DateTime.UtcNow;
            var cells = new Dictionary<string, Cell>();
            foreach (var it in Items?.Cast<IGridItem>() ?? Enumerable.Empty<IGridItem>())
            {
                if (BandFilter.Length > 0 && it.MapBand != BandFilter) continue;
                if (MaxAgeMinutes > 0 && (now - it.MapTimeUtc).TotalMinutes > MaxAgeMinutes) continue;
                if (!Square(it.MapGrid, out var la, out var lo)) continue;
                var key = it.MapGrid!.Substring(0, 4).ToUpperInvariant();
                if (!cells.TryGetValue(key, out var c)) cells[key] = c = new Cell(key, la, lo, new());
                c.Stations.Add(it);
            }
            foreach (var c in cells.Values) c.Stations.Sort((a, b) => b.MapTimeUtc.CompareTo(a.MapTimeUtc));
            return cells.Values.ToList();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth; var h = ActualHeight;
            dc.DrawRectangle(PlaceholderBrush, null, new Rect(0, 0, w, h));
            if (w < 80 || h < 60) return;

            var cells = Cells();
            var haveHome = MaidenheadLocator.TryParse(ReceiverLocator, out var homeLat, out var homeLon);
            if (!_fitted && (cells.Count > 0 || haveHome))
            {
                _fitted = true;
                if (haveHome) { _centerLat = homeLat; _centerLon = homeLon; _zoom = 3; }
            }

            var z = _zoom;
            var cx = LonToX(_centerLon, z); var cy = LatToY(_centerLat, z);
            Point Pt(double lat, double lon) => new(w / 2 + LonToX(lon, z) - cx, h / 2 + LatToY(lat, z) - cy);

            // tiles (the world repeats sideways)
            var n = 1 << z;
            var x0 = (int)Math.Floor((cx - w / 2) / TileSize); var x1 = (int)Math.Floor((cx + w / 2) / TileSize);
            var y0 = Math.Max(0, (int)Math.Floor((cy - h / 2) / TileSize)); var y1 = Math.Min(n - 1, (int)Math.Floor((cy + h / 2) / TileSize));
            for (var ty = y0; ty <= y1; ty++)
                for (var tx = x0; tx <= x1; tx++)
                {
                    var rect = new Rect(Math.Round(w / 2 + tx * TileSize - cx), Math.Round(h / 2 + ty * TileSize - cy), TileSize, TileSize);
                    var tile = OsmTileCache.Instance.TryGet(z, ((tx % n) + n) % n, ty);
                    if (tile != null) dc.DrawImage(tile, rect);
                }

            // visible lon/lat range, to bound the grid loops
            var lonMin = XToLon(cx - w / 2, z); var lonMax = XToLon(cx + w / 2, z);
            var latMax = YToLat(Math.Max(0, cy - h / 2), z); var latMin = YToLat(Math.Min(WorldSize(z), cy + h / 2), z);

            // Maidenhead grid: fields (20 x 10 degrees) always, squares (2 x 1) once the map is zoomed in enough to read them
            for (var lon = Math.Floor(lonMin / 20) * 20; lon <= lonMax; lon += 20)
                dc.DrawLine(FieldPen, Pt(Math.Min(85, latMax), lon), Pt(Math.Max(-85, latMin), lon));
            for (var lat = Math.Floor(latMin / 10) * 10; lat <= latMax; lat += 10)
                dc.DrawLine(FieldPen, Pt(lat, lonMin), Pt(lat, lonMax));
            if (z >= 5)
            {
                for (var lon = Math.Floor(lonMin / 2) * 2; lon <= lonMax; lon += 2)
                    dc.DrawLine(SquarePen, Pt(latMax, lon), Pt(latMin, lon));
                for (var lat = Math.Floor(latMin); lat <= latMax; lat += 1)
                    dc.DrawLine(SquarePen, Pt(lat, lonMin), Pt(lat, lonMax));
            }
            if (z <= 6)
                for (var lon = Math.Floor(lonMin / 20) * 20; lon <= lonMax; lon += 20)
                    for (var lat = Math.Floor(latMin / 10) * 10; lat <= latMax; lat += 10)
                    {
                        var fi = (int)Math.Floor((lon + 180) / 20); var fj = (int)Math.Floor((lat + 90) / 10);
                        if (fi is < 0 or > 17 || fj is < 0 or > 17) continue;
                        var p = Pt(lat + 10, lon);
                        var label = $"{(char)('A' + fi)}{(char)('A' + fj)}";
                        var ft = Formatted(label, 11, MutedText);
                        dc.DrawText(ft, new Point(p.X + 4, p.Y + 2));
                    }

            // lines from the receiver to what was heard in the last 15 minutes
            if (ShowLines && haveHome)
            {
                var home = Pt(homeLat, homeLon);
                foreach (var c in cells)
                {
                    if ((DateTime.UtcNow - c.Stations[0].MapTimeUtc).TotalMinutes > 15) continue;
                    var col = ColorOf(c.Stations[0].MapBand);
                    dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(0x80, col.R, col.G, col.B)), 1.1), home, Pt(c.Lat0 + 0.5, c.Lon0 + 1));
                }
            }

            // the squares themselves
            string? hoverKey = null;
            foreach (var c in cells)
            {
                var a = Pt(c.Lat0 + 1, c.Lon0); var b = Pt(c.Lat0, c.Lon0 + 2);
                var rect = new Rect(a, b);
                // zoomed far out a 2 x 1 degree square is a speck: keep a visible minimum, centred on the real square
                if (rect.Width < 11 || rect.Height < 8)
                {
                    var mc = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
                    rect = new Rect(mc.X - Math.Max(rect.Width, 11) / 2, mc.Y - Math.Max(rect.Height, 8) / 2, Math.Max(rect.Width, 11), Math.Max(rect.Height, 8));
                }
                if (rect.Right < -2 || rect.Left > w + 2 || rect.Bottom < -2 || rect.Top > h + 2) continue;
                var top = c.Stations[0];
                var col = ColorOf(top.MapBand);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0xa8, col.R, col.G, col.B)), new Pen(new SolidColorBrush(Color.FromRgb(col.R, col.G, col.B)), 1.4), rect);
                var hovered = _mouseIn && rect.Contains(_mouse);
                if (hovered) { hoverKey = c.Square; dc.DrawRectangle(null, new Pen(Brushes.White, 2), rect); }
                if (rect.Width >= 34)
                {
                    var txt = rect.Width >= 60 ? top.MapLabel : c.Square;
                    var ft = Formatted(c.Stations.Count > 1 && rect.Width >= 60 ? $"{txt} +{c.Stations.Count - 1}" : txt, Math.Clamp(rect.Width / 7, 9, 14), Brushes.White);
                    if (ft.Width < rect.Width) dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.Width) / 2, rect.Y + (rect.Height - ft.Height) / 2));
                }
            }

            if (haveHome)
            {
                var p = Pt(homeLat, homeLon);
                dc.DrawEllipse(BadgeBrush, new Pen(Brushes.White, 2), p, 7, 7);
                dc.DrawEllipse(Brushes.White, null, p, 2.5, 2.5);
            }

            // legend (bands that have something on screen) and the hover card
            DrawLegend(dc, cells);
            if (hoverKey != null) DrawHover(dc, cells.First(c => c.Square == hoverKey), w, h);

            var attribution = Formatted(SDRCrew.Desktop.Infrastructure.MapStyle.Attribution, 10, WhiteText);
            var ar = new Rect(w - attribution.Width - 14, h - attribution.Height - 8, attribution.Width + 10, attribution.Height + 4);
            dc.DrawRoundedRectangle(BadgeBrush, null, ar, 4, 4);
            dc.DrawText(attribution, new Point(ar.X + 5, ar.Y + 2));
            SDRCrew.Desktop.Controls.MapFullscreen.Draw(this, dc);
        }

        private static Color ColorOf(string band) => BandColors.TryGetValue(band, out var c) ? c : Color.FromRgb(0x94, 0xa3, 0xb8);

        private void DrawLegend(DrawingContext dc, List<Cell> cells)
        {
            var bands = cells.SelectMany(c => c.Stations).Select(s => s.MapBand).Distinct()
                .OrderBy(b => Array.IndexOf(SDRCrew.Web.Models.HamBand.OrderedLabels, b)).ToList();
            if (bands.Count == 0) return;
            var y = 10.0;
            var box = new Rect(8, 8, 58, 8 + bands.Count * 18);
            dc.DrawRoundedRectangle(BadgeBrush, null, box, 6, 6);
            foreach (var b in bands)
            {
                dc.DrawRectangle(new SolidColorBrush(ColorOf(b)), null, new Rect(14, y + 3, 12, 12));
                dc.DrawText(Formatted(b, 11.5, WhiteText), new Point(31, y));
                y += 18;
            }
        }

        private void DrawHover(DrawingContext dc, Cell c, double w, double h)
        {
            var lines = new List<string> { $"{c.Square}  ·  {c.Stations.Count}" };
            foreach (var s in c.Stations.Take(10))
                lines.Add($"{s.MapLabel,-10} {s.MapBand,-5} {s.MapMode,-5} {s.MapSnrDb,4} dB  {s.MapTimeUtc:HH:mm}" + (s.MapKm is double km ? $"  {km:0} km" : ""));
            if (c.Stations.Count > 10) lines.Add($"… +{c.Stations.Count - 10}");
            var fts = lines.Select((t, i) => new FormattedText(t, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(i == 0 ? "Segoe UI Semibold" : "Consolas"),
                i == 0 ? 12.5 : 11.5, WhiteText, VisualTreeHelper.GetDpi(this).PixelsPerDip)).ToList();
            var bw = fts.Max(f => f.Width) + 16; var bh = fts.Sum(f => f.Height) + 12;
            var x = Math.Min(_mouse.X + 16, w - bw - 6); var y = Math.Min(_mouse.Y + 16, h - bh - 6);
            dc.DrawRoundedRectangle(BadgeBrush, new Pen(Brushes.White, 0.8), new Rect(x, y, bw, bh), 6, 6);
            var ty = y + 6;
            foreach (var f in fts) { dc.DrawText(f, new Point(x + 8, ty)); ty += f.Height; }
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Focus(); CaptureMouse();
            _pressed = true; _dragged = false; _press = e.GetPosition(this);
            _pressCx = LonToX(_centerLon, _zoom); _pressCy = LatToY(_centerLat, _zoom);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouse = e.GetPosition(this); _mouseIn = true;
            if (_pressed)
            {
                var d = _mouse - _press;
                if (!_dragged && d.Length < 4) return;
                _dragged = true; _fitted = true;
                _centerLon = XToLon(_pressCx - d.X, _zoom);
                _centerLat = YToLat(Math.Clamp(_pressCy - d.Y, 0, WorldSize(_zoom)), _zoom);
            }
            InvalidateVisual();
        }

        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); _mouseIn = false; InvalidateVisual(); }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            ReleaseMouseCapture(); _pressed = false; _dragged = false;
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            var nz = Math.Clamp(_zoom + (e.Delta > 0 ? 1 : -1), MinZoom, MaxZoom);
            if (nz == _zoom) return;
            var p = e.GetPosition(this); var w = ActualWidth; var h = ActualHeight;
            var cx = LonToX(_centerLon, _zoom); var cy = LatToY(_centerLat, _zoom);
            var lon = XToLon(cx + (p.X - w / 2), _zoom); var lat = YToLat(cy + (p.Y - h / 2), _zoom);
            _fitted = true; _zoom = nz;
            _centerLon = XToLon(LonToX(lon, nz) - (p.X - w / 2), nz);
            _centerLat = YToLat(Math.Clamp(LatToY(lat, nz) - (p.Y - h / 2), 0, WorldSize(nz)), nz);
            InvalidateVisual(); e.Handled = true;
        }

        /// <summary>Centre the map on a locator square (clicking a station in the list).</summary>
        public void CenterOnGrid(string? grid)
        {
            if (!MaidenheadLocator.TryParse(grid, out var lat, out var lon)) return;
            _fitted = true; _centerLat = lat; _centerLon = lon; _zoom = Math.Max(_zoom, 5); InvalidateVisual();
        }

        private FormattedText Formatted(string s, double size, Brush brush) =>
            new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }
}
