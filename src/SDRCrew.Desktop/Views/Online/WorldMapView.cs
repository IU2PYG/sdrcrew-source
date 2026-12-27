using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SDRCrew.Web;
using SDRCrew.Web.Services.Online;
using SDRCrew.Web.Services.Satellite;

namespace SDRCrew.Desktop.Views.Online
{
    public enum WorldStyle { Flat, Globe, Satellites }

    public sealed record CityMark(double Lat, double Lon, string Name);

    public sealed record SatMark(string Name, double Lat, double Lon, double AltKm, double FrequencyMHz, IReadOnlyList<(double Lat, double Lon, double AltKm)> Track);

    // The world of the clock page, drawn here: a flat neon map, a neon globe, or a photo globe with the satellites.
    // Night and grey line are computed for every pixel; the globes turn by dragging them.
    public sealed class WorldMapView : FrameworkElement
    {
        private const double North = 82, South = -62, Rad = Math.PI / 180;
        private static byte[]? _earth;                      // NASA Blue Marble, plate carree, BGRA
        private static int _earthW, _earthH;
        private static List<(double Lat, double Lon)[]>? _coasts;

        private WriteableBitmap? _base;
        private string _baseKey = "";
        private DateTime _utc = DateTime.UtcNow;
        private (double Lat, double Lon) _sun;
        private Rect _area;
        private double _lat0 = 30, _lon0 = 12;
        private Point? _drag;
        private readonly List<(Point At, double Radius, Func<UIElement> Tip)> _hits = new();
        private readonly ToolTip _tip = new() { Placement = PlacementMode.Relative };
        private string _shown = "";

        public WorldStyle Style3 { get; private set; } = WorldStyle.Flat;
        public IReadOnlyList<DxSpot> Spots { get; set; } = Array.Empty<DxSpot>();
        public IReadOnlyList<CityMark> Cities { get; set; } = Array.Empty<CityMark>();
        public IReadOnlyList<SatMark> Satellites { get; set; } = Array.Empty<SatMark>();
        public (double Lat, double Lon, string Name)? Home { get; set; }

        public WorldMapView()
        {
            ClipToBounds = true;
            _tip.PlacementTarget = this;
            MouseLeave += (_, __) => HideTip();
            Unloaded += (_, __) => HideTip();
        }

        public void SetStyle(WorldStyle style)
        {
            Style3 = style;
            Cursor = style == WorldStyle.Flat ? Cursors.Arrow : Cursors.SizeAll;
            HideTip();
            InvalidateVisual();
        }

        public void CenterOnHome() { if (Home is { } h) { _lat0 = Math.Clamp(h.Lat * 0.6, -60, 60); _lon0 = h.Lon; } }

        public void Update(DateTime utc) { _utc = utc; _sun = SunPosition.SubSolar(utc); HideTip(); InvalidateVisual(); }

        public static Color BandColor(string band) => band switch
        {
            "160m" or "80m" or "60m" => Color.FromRgb(167, 139, 250),
            "40m" or "30m" => Color.FromRgb(56, 189, 248),
            "20m" or "17m" => Color.FromRgb(251, 191, 36),
            "15m" or "12m" or "10m" => Color.FromRgb(244, 114, 182),
            _ => Color.FromRgb(52, 211, 153),
        };

        // ── data ──
        private static void LoadEarth()
        {
            if (_earth != null) return;
            try
            {
                var source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "worldmap.jpg")));
                var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
                _earthW = bgra.PixelWidth; _earthH = bgra.PixelHeight;
                _earth = new byte[_earthW * _earthH * 4];
                bgra.CopyPixels(_earth, _earthW * 4, 0);
            }
            catch (Exception) { _earthW = _earthH = 1; _earth = new byte[] { 30, 15, 10, 255 }; }
        }

        private static List<(double, double)[]> Coasts()
        {
            if (_coasts != null) return _coasts;
            _coasts = new();
            try
            {
                using var stream = typeof(SatelliteEngine).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Satellite.Data.ne_50m_coastline.geojson")!;
                using var doc = JsonDocument.Parse(stream);
                foreach (var feature in doc.RootElement.GetProperty("features").EnumerateArray())
                {
                    var line = new List<(double, double)>();
                    var geometry = feature.GetProperty("geometry");
                    if (geometry.GetProperty("type").GetString() != "LineString") continue;
                    var points = geometry.GetProperty("coordinates");
                    var count = points.GetArrayLength();
                    var k = 0;
                    foreach (var p in points.EnumerateArray())
                    {
                        double lon = p[0].GetDouble(), lat = p[1].GetDouble();
                        k++;
                        if (line.Count > 0 && k < count && Math.Abs(lat - line[^1].Item1) + Math.Abs(lon - line[^1].Item2) < 0.7) continue;
                        line.Add((lat, lon));
                    }
                    if (line.Count > 2) _coasts.Add(line.ToArray());
                }
            }
            catch (Exception) { /* the land still shows without its outline */ }
            return _coasts;
        }

        // ── projection ──
        private Point Flat(double lat, double lon) => new(_area.X + (lon + 180) / 360 * _area.Width, _area.Y + (North - lat) / (North - South) * _area.Height);

        // a point at r Earth radii on the globe; false when the Earth hides it
        private bool Globe(double lat, double lon, double r, out Point p)
        {
            double f = lat * Rad, d = (lon - _lon0) * Rad, f0 = _lat0 * Rad;
            var right = r * Math.Cos(f) * Math.Sin(d);
            var up = r * (Math.Cos(f0) * Math.Sin(f) - Math.Sin(f0) * Math.Cos(f) * Math.Cos(d));
            var front = r * (Math.Sin(f0) * Math.Sin(f) + Math.Cos(f0) * Math.Cos(f) * Math.Cos(d));
            var radius = _area.Width / 2;
            p = new Point(_area.X + radius + right * radius, _area.Y + radius - up * radius);
            return front > 0 || right * right + up * up > 1;
        }

        private bool Project(double lat, double lon, out Point p)
        {
            if (Style3 == WorldStyle.Flat) { p = Flat(Math.Clamp(lat, South, North), lon); return true; }
            return Globe(lat, lon, 1, out p);
        }

        // ── layout and base picture ──
        private Rect Area()
        {
            double w = ActualWidth, h = ActualHeight;
            if (Style3 == WorldStyle.Flat)
            {
                var natural = 360 / (North - South);
                var height = Math.Min(h, w / natural * 1.35);
                var width = Math.Min(w, height * natural * 1.05);
                return new Rect((w - width) / 2, (h - height) / 2, width, height);
            }
            var side = Math.Min(w, h) * (Style3 == WorldStyle.Satellites ? 0.74 : 0.88);
            return new Rect((w - side) / 2, (h - side) / 2, side, side);
        }

        private void MakeBase()
        {
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var quality = _drag != null ? 0.5 : Math.Min(dpi, 1.5);
            int w = Math.Max(1, (int)(_area.Width * quality)), h = Math.Max(1, (int)(_area.Height * quality));
            var key = string.Create(CultureInfo.InvariantCulture, $"{Style3}|{w}x{h}|{_lat0:0.0}|{_lon0:0.0}|{_utc:HHmm}");
            if (key == _baseKey && _base != null) return;
            _baseKey = key;
            LoadEarth();
            var pixels = new byte[w * h * 4];
            var photo = Style3 == WorldStyle.Satellites;
            double sinSun = Math.Sin(_sun.Lat * Rad), cosSun = Math.Cos(_sun.Lat * Rad), f0 = _lat0 * Rad;
            double sin0 = Math.Sin(f0), cos0 = Math.Cos(f0);
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    double lat, lon, edge = 1;
                    if (Style3 == WorldStyle.Flat)
                    {
                        lat = North - (y + 0.5) / h * (North - South);
                        lon = -180 + (x + 0.5) / w * 360;
                    }
                    else
                    {
                        double u = (x + 0.5) / w * 2 - 1, up = 1 - (y + 0.5) / h * 2, rr = u * u + up * up;
                        if (rr > 1) continue;
                        var z = Math.Sqrt(1 - rr);
                        lat = Math.Asin(Math.Clamp(z * sin0 + up * cos0, -1, 1)) / Rad;
                        lon = _lon0 + Math.Atan2(u, z * cos0 - up * sin0) / Rad;
                        lon = ((lon + 540) % 360) - 180;
                        edge = z;
                    }
                    var tx = Math.Clamp((int)((lon + 180) / 360 * _earthW), 0, _earthW - 1);
                    var ty = Math.Clamp((int)((90 - lat) / 180 * _earthH), 0, _earthH - 1);
                    var t = (ty * _earthW + tx) * 4;
                    double b = _earth![t], g = _earth[t + 1], r = _earth[t + 2];

                    var high = Math.Sin(lat * Rad) * sinSun + Math.Cos(lat * Rad) * cosSun * Math.Cos((lon - _sun.Lon) * Rad);   // sine of the sun's height
                    var day = Math.Clamp((high + 0.20) / 0.30, 0, 1);
                    var dusk = Math.Max(0, 1 - Math.Abs(high + 0.05) / 0.09);

                    if (!photo)
                    {
                        var land = r + g > 42 && g >= b * 0.82;
                        var tone = land ? Math.Clamp((r + g + b) / 420, 0, 1) : 0;
                        if (land) { r = 30 + 45 * day + 40 * tone; g = 62 + 90 * day + 50 * tone; b = 130 + 95 * day + 25 * tone; }
                        else { r = 8 + 6 * day; g = 14 + 18 * day; b = 46 + 36 * day; }
                        r += dusk * (land ? 120 : 62); g += dusk * (land ? 45 : 22); b -= dusk * 20;
                    }
                    else
                    {
                        var light = 0.28 + 0.92 * day;
                        r = r * light * 1.15 + dusk * 60; g = g * light * 1.15 + dusk * 22; b = b * light * 1.2 + 10;
                    }
                    if (Style3 != WorldStyle.Flat)
                    {
                        var rim = Math.Pow(1 - edge, 3);             // the glow of the atmosphere at the limb
                        r += rim * 40; g += rim * 130; b += rim * 240;
                    }
                    var i = (y * w + x) * 4;
                    pixels[i] = (byte)Math.Clamp(b, 0, 255); pixels[i + 1] = (byte)Math.Clamp(g, 0, 255); pixels[i + 2] = (byte)Math.Clamp(r, 0, 255); pixels[i + 3] = 255;
                }
            }
            _base = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            _base.WritePixels(new Int32Rect(0, 0, w, h), pixels, w * 4, 0);
        }

        // ── drawing ──
        private static SolidColorBrush Fill(Color c, byte a = 255) { var b = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B)); b.Freeze(); return b; }

        private static void Glow(DrawingContext dc, Geometry line, Color c)
        {
            dc.DrawGeometry(null, new Pen(Fill(c, 40), 5), line);
            dc.DrawGeometry(null, new Pen(Fill(c, 190), 1.1), line);
        }

        private static void Dot(DrawingContext dc, Point p, Color c, double radius)
        {
            var halo = new RadialGradientBrush(Color.FromArgb(170, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B));
            dc.DrawEllipse(halo, null, p, radius * 3.2, radius * 3.2);
            dc.DrawEllipse(Fill(c), null, p, radius, radius);
            dc.DrawEllipse(Brushes.White, null, p, radius * 0.45, radius * 0.45);
        }

        // a line through points of the globe or the map, broken where it goes behind the Earth or wraps round the map
        private static Geometry Line(IEnumerable<(bool Seen, Point P)> points, double wrap)
        {
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                var open = false;
                var last = new Point();
                foreach (var (seen, p) in points)
                {
                    if (!seen) { open = false; continue; }
                    if (!open || (wrap > 0 && Math.Abs(p.X - last.X) > wrap)) g.BeginFigure(p, false, false);
                    else g.LineTo(p, true, false);
                    open = true; last = p;
                }
            }
            geometry.Freeze();
            return geometry;
        }

        protected override void OnRender(DrawingContext dc)
        {
            _hits.Clear();
            if (ActualWidth < 50 || ActualHeight < 50) return;
            _area = Area();
            MakeBase();
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
            var flat = Style3 == WorldStyle.Flat;
            var centre = new Point(_area.X + _area.Width / 2, _area.Y + _area.Height / 2);
            if (flat)
            {
                dc.PushClip(new RectangleGeometry(_area, 10, 10));
                dc.DrawImage(_base, _area);
            }
            else
            {
                var halo = new RadialGradientBrush();
                halo.GradientStops.Add(new GradientStop(Color.FromArgb(150, 56, 189, 248), 0.80));
                halo.GradientStops.Add(new GradientStop(Color.FromArgb(0, 56, 189, 248), 1));
                dc.DrawEllipse(halo, null, centre, _area.Width * 0.62, _area.Width * 0.62);
                dc.DrawImage(_base, _area);
            }

            var coast = Coasts();
            var coastPen = new Pen(Fill(Color.FromRgb(125, 211, 252), Style3 == WorldStyle.Satellites ? (byte)55 : (byte)150), 0.7);
            coastPen.Freeze();
            var outline = new StreamGeometry();
            using (var g = outline.Open())
                foreach (var line in coast)
                {
                    var open = false;
                    foreach (var (lat, lon) in line)
                    {
                        if (flat ? lat > North || lat < South : false) { open = false; continue; }
                        if (!Project(lat, lon, out var p)) { open = false; continue; }
                        if (!open) g.BeginFigure(p, false, false); else g.LineTo(p, true, false);
                        open = true;
                    }
                }
            outline.Freeze();
            dc.DrawGeometry(null, coastPen, outline);

            if (Project(_sun.Lat, _sun.Lon, out var sun)) Dot(dc, sun, Color.FromRgb(255, 205, 40), 7);

            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            FormattedText Text(string s, double size, Brush brush) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, dpi);
            void Label(Point p, string s, Color color)
            {
                var t = Text(s, 11, Brushes.White);
                var left = p.X + t.Width + 14 > ActualWidth ? p.X - t.Width - 10 : p.X + 8;
                dc.DrawRoundedRectangle(Fill(Color.FromRgb(8, 12, 34), 200), new Pen(Fill(color, 120), 1), new Rect(left - 4, p.Y - t.Height / 2 - 1, t.Width + 8, t.Height + 2), 4, 4);
                dc.DrawText(t, new Point(left, p.Y - t.Height / 2));
            }

            foreach (var c in Cities)
                if (Project(c.Lat, c.Lon, out var p)) { Dot(dc, p, Color.FromRgb(203, 213, 245), 2.5); Label(p, c.Name, Color.FromRgb(148, 163, 214)); }

            if (Style3 == WorldStyle.Satellites) DrawSatellites(dc, Label);
            else DrawSpots(dc);

            if (Home is { } home && Project(home.Lat, home.Lon, out var here)) { Dot(dc, here, Color.FromRgb(46, 232, 140), 5); Label(here, home.Name, Color.FromRgb(46, 232, 140)); }

            if (flat) dc.Pop();
            var credit = Text("NASA Blue Marble · Natural Earth", 10, Fill(Color.FromRgb(148, 163, 214), 200));
            dc.DrawText(credit, new Point(ActualWidth - credit.Width - 6, ActualHeight - credit.Height - 2));
        }

        private static bool Placed(double lat, double lon) => !double.IsNaN(lat) && !double.IsNaN(lon) && (lat != 0 || lon != 0);

        // a dot on the country of each station heard
        private void DrawSpots(DrawingContext dc)
        {
            var spots = Spots.Where(s => Placed(s.Lat, s.Lon)).Take(40).ToList();
            foreach (var group in spots.GroupBy(s => (s.Lat, s.Lon)))
            {
                if (!Project(group.Key.Lat, group.Key.Lon, out var p)) continue;
                var here = group.ToList();
                Dot(dc, p, BandColor(here[0].Band), 4);
                _hits.Add((p, 8, () => SpotTip(here)));
            }
        }

        private void DrawSatellites(DrawingContext dc, Action<Point, string, Color> label)
        {
            var colors = new[] { Color.FromRgb(34, 211, 238), Color.FromRgb(244, 114, 182), Color.FromRgb(251, 191, 36), Color.FromRgb(167, 139, 250) };
            var n = 0;
            foreach (var s in Satellites)
            {
                var color = colors[n % colors.Length];
                var first = n++ == 0;
                if (first || n <= 4)
                    Glow(dc, Line(s.Track.Select(t => (Globe(t.Lat, t.Lon, 1 + t.AltKm / 6371, out var q), q)), 0), color);
                if (!Globe(s.Lat, s.Lon, 1 + s.AltKm / 6371, out var p)) continue;
                // a little satellite: body and two solar panels
                dc.DrawRectangle(Fill(color), null, new Rect(p.X - 3, p.Y - 3, 6, 6));
                dc.DrawRectangle(Fill(color, 170), null, new Rect(p.X - 11, p.Y - 2, 7, 4));
                dc.DrawRectangle(Fill(color, 170), null, new Rect(p.X + 4, p.Y - 2, 7, 4));
                if (n <= 6) label(new Point(p.X + 6, p.Y - 9), s.Name, color);
                _hits.Add((p, 10, () => SatTip(s)));
            }
        }

        private static UIElement SpotTip(IReadOnlyList<DxSpot> under)
        {
            var panel = new StackPanel { MaxWidth = 340 };
            foreach (var s in under.Take(6))
            {
                var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 8, 0, 1) };
                if (SpotFlags.Of(s) is { } flag) head.Children.Add(new Image { Source = flag, Width = 21, Height = 14, Stretch = Stretch.Fill, Margin = new Thickness(0, 0, 8, 0) });
                head.Children.Add(new TextBlock { Text = s.DxCall + "  ·  " + s.Country, FontWeight = FontWeights.SemiBold });
                panel.Children.Add(head);
                panel.Children.Add(new TextBlock { Text = s.Khz.ToString("0.0", CultureInfo.InvariantCulture) + " kHz  ·  " + s.Band + "  ·  " + s.Mode });
                panel.Children.Add(new TextBlock { Text = s.Utc.ToString("HH:mm", CultureInfo.InvariantCulture) + " UTC  ·  " + Loc.T("segnalato da ", "spotted by ") + s.Spotter, TextWrapping = TextWrapping.Wrap });
                if (s.Info.Length > 0) panel.Children.Add(new TextBlock { Text = s.Info, TextWrapping = TextWrapping.Wrap });
            }
            if (under.Count > 6) panel.Children.Add(new TextBlock { Text = "+" + (under.Count - 6).ToString(CultureInfo.InvariantCulture), Margin = new Thickness(0, 6, 0, 0) });
            return panel;
        }

        private static UIElement SatTip(SatMark s)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = s.Name, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = string.Create(CultureInfo.InvariantCulture, $"{s.AltKm:0} km  ·  {s.FrequencyMHz:0.000} MHz") });
            return panel;
        }

        // ── mouse ──
        private void HideTip() { _tip.IsOpen = false; _shown = ""; }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (Style3 == WorldStyle.Flat) return;
            HideTip();
            _drag = e.GetPosition(this);
            CaptureMouse();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (_drag == null) return;
            _drag = null;
            ReleaseMouseCapture();
            InvalidateVisual();   // again at full quality
        }

        protected override void OnLostMouseCapture(MouseEventArgs e) { if (_drag != null) { _drag = null; InvalidateVisual(); } }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var at = e.GetPosition(this);
            if (_drag is { } from)
            {
                var scale = 180 / Math.Max(1, _area.Width);
                _lon0 = ((_lon0 - (at.X - from.X) * scale + 540) % 360) - 180;
                _lat0 = Math.Clamp(_lat0 + (at.Y - from.Y) * scale, -80, 80);
                _drag = at;
                InvalidateVisual();
                return;
            }
            var hit = _hits.FindIndex(h => (h.At - at).Length <= h.Radius);
            if (hit < 0) { HideTip(); return; }
            var key = hit.ToString(CultureInfo.InvariantCulture);
            if (key == _shown) return;
            _shown = key;
            _tip.IsOpen = false;
            _tip.Content = _hits[hit].Tip();
            _tip.HorizontalOffset = at.X + 14;
            _tip.VerticalOffset = at.Y + 14;
            _tip.IsOpen = true;
        }
    }
}
