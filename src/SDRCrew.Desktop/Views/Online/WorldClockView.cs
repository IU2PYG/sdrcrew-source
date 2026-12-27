using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Online;
using SDRCrew.Web.Services.Satellite;

namespace SDRCrew.Desktop.Views.Online
{
    // World clocks, the world with day, night, grey line and the latest spots (map, globe or satellites), and the propagation
    // data of N0NBH (hamqsl.com) with the K index forecast of NOAA.
    public sealed class WorldClockView : OnlinePage
    {
        private static readonly (string It, string En, string Zone, double Lat, double Lon)[] Cities =
        {
            ("Los Angeles", "Los Angeles", "America/Los_Angeles", 34.0, -118.2), ("New York", "New York", "America/New_York", 40.7, -74.0),
            ("San Paolo", "São Paulo", "America/Sao_Paulo", -23.5, -46.6), ("Londra", "London", "Europe/London", 51.5, -0.1),
            ("Tokyo", "Tokyo", "Asia/Tokyo", 35.7, 139.7), ("Sydney", "Sydney", "Australia/Sydney", -33.9, 151.2),
        };
        private static readonly Color Cyan = Color.FromRgb(103, 232, 249), Pink = Color.FromRgb(244, 114, 182), Amber = Color.FromRgb(251, 191, 36);

        private readonly WorldMapView _map = new();
        private readonly UniformGrid _clocks = new() { Rows = 1, Margin = new Thickness(10, 10, 10, 4) };
        private readonly StackPanel _side = new() { Margin = new Thickness(2, 10, 12, 8) };
        private readonly Border _kpHost = new() { Margin = new Thickness(8, 0, 12, 6) };
        private readonly List<(TextBlock Time, TextBlock Day, TextBlock Sky, TimeZoneInfo? Zone, double Lat, double Lon)> _faces = new();
        private readonly List<(WorldStyle Style, ToggleButton Button)> _styles = new();
        private readonly CheckBox _showSpots;
        private List<DxSpot> _spots = new();
        private PropagationData? _data;
        private List<KpPoint> _kp = new();
        private bool _busy, _centred;
        private int _minute = -1;

        public WorldClockView() : base(Loc.T("Orologio mondiale", "World clock"), Loc.T("Ora nel mondo, giorno e notte con la linea grigia, propagazione", "Time around the world, day and night with the grey line, propagation"), TimeSpan.FromMinutes(5))
        {
            NightLook();

            _showSpots = new CheckBox { Content = Loc.T("Mostra gli spot DX", "Show DX spots"), IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Foreground = Foreground };
            _showSpots.Click += (_, __) => DrawMap();
            Tools.Children.Add(_showSpots);
            Tools.Children.Add(MakeButton(Loc.T("Aggiorna", "Refresh"), RefreshNow));

            AddClock("UTC", TimeZoneInfo.Utc, double.NaN, double.NaN, Cyan);
            var home = MaidenheadLocator.TryParse(StationLocator.Value, out var lat, out var lon);
            AddClock(Loc.T("Ora locale", "Local time"), TimeZoneInfo.Local, home ? lat : 45, home ? lon : 10, Amber);
            var n = 0;
            foreach (var c in Cities)
            {
                TimeZoneInfo? zone = null;
                try { zone = TimeZoneInfo.FindSystemTimeZoneById(c.Zone); } catch (Exception) { }
                AddClock(Loc.T(c.It, c.En), zone, c.Lat, c.Lon, (n++ % 3) switch { 0 => Pink, 1 => Cyan, _ => Amber });
            }

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(312) });
            var left = new DockPanel();
            DockPanel.SetDock(_clocks, Dock.Top);
            left.Children.Add(_clocks);
            var views = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 0, 8), VerticalAlignment = VerticalAlignment.Bottom };
            foreach (var (style, text) in new[] { (WorldStyle.Flat, Loc.T("Mappa 2D", "2D map")), (WorldStyle.Globe, Loc.T("Globo 3D", "3D globe")), (WorldStyle.Satellites, Loc.T("Satelliti", "Satellites")) })
            {
                var button = new ToggleButton { Content = text, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(16, 5, 16, 5), IsChecked = style == WorldStyle.Flat };
                button.Template = Pill();
                button.Click += (_, __) => Choose(style);
                _styles.Add((style, button));
                views.Children.Add(button);
            }
            var under = new DockPanel();
            DockPanel.SetDock(views, Dock.Left);
            under.Children.Add(views);
            under.Children.Add(_kpHost);
            DockPanel.SetDock(under, Dock.Bottom);
            left.Children.Add(under);
            left.Children.Add(new Border { Child = _map, Margin = new Thickness(12, 2, 12, 2) });
            body.Children.Add(left);
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _side };
            Grid.SetColumn(scroll, 1);
            body.Children.Add(scroll);
            SetBody(body);
            // for screenshots: open straight on one of the other views
            if (Enum.TryParse<WorldStyle>(Environment.GetEnvironmentVariable("SDRCREW_CLOCKVIEW"), out var asked)) Choose(asked);

            var tick = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            tick.Tick += (_, __) => Tick();
            IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) { Tick(); DrawMap(); tick.Start(); } else tick.Stop(); };
        }

        // the rounded glowing buttons under the map
        private static ControlTemplate Pill()
        {
            var border = new FrameworkElementFactory(typeof(Border), "b");
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));
            border.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(49, 57, 116)));
            border.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(16, 20, 52)));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
            var text = new FrameworkElementFactory(typeof(ContentPresenter));
            border.AppendChild(text);
            var template = new ControlTemplate(typeof(ToggleButton)) { VisualTree = border };
            var on = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
            on.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(Cyan), "b"));
            on.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(20, 52, 88)), "b"));
            template.Triggers.Add(on);
            return template;
        }

        private void Choose(WorldStyle style)
        {
            foreach (var (s, b) in _styles) b.IsChecked = s == style;
            _map.SetStyle(style);
            DrawMap();
        }

        private void AddClock(string name, TimeZoneInfo? zone, double lat, double lon, Color color)
        {
            var time = new TextBlock { FontSize = 21, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, Foreground = new SolidColorBrush(color),
                Effect = new DropShadowEffect { Color = color, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.75 } };
            var day = Muted("", 11); day.HorizontalAlignment = HorizontalAlignment.Center;
            var sky = new TextBlock { FontSize = 14, FontFamily = new FontFamily("Segoe UI Symbol"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, -2, 2, 0) };
            var label = new TextBlock { Text = name, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var panel = new Grid();
            var stack = new StackPanel();
            stack.Children.Add(label); stack.Children.Add(time); stack.Children.Add(day);
            panel.Children.Add(stack);
            sky.VerticalAlignment = VerticalAlignment.Bottom;
            panel.Children.Add(sky);
            var card = new Border { Child = panel, Margin = new Thickness(3), Padding = new Thickness(4, 6, 4, 4), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(120, color.R, color.G, color.B)),
                Background = new LinearGradientBrush(Color.FromRgb(26, 31, 76), Color.FromRgb(15, 17, 46), 90) };
            _clocks.Children.Add(card);
            _faces.Add((time, day, sky, zone, lat, lon));
        }

        private void Tick()
        {
            var utc = DateTime.UtcNow;
            var culture = Loc.Chosen ?? CultureInfo.CurrentUICulture;
            var sun = SunPosition.SubSolar(utc);
            foreach (var (time, day, sky, zone, lat, lon) in _faces)
            {
                var t = zone == null ? (DateTime?)null : TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
                time.Text = t?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "--:--";
                day.Text = t?.ToString("ddd d MMM", culture) ?? "";
                if (double.IsNaN(lat)) continue;
                var up = SunPosition.Elevation(lat, lon, sun) > 0;
                sky.Text = up ? "☀" : "☾";
                sky.Foreground = new SolidColorBrush(up ? Amber : Color.FromRgb(203, 213, 245));
            }
            if (utc.Minute != _minute) DrawMap();
        }

        private void DrawMap()
        {
            var utc = DateTime.UtcNow;
            _minute = utc.Minute;
            _map.Spots = _showSpots.IsChecked == true ? _spots : Array.Empty<DxSpot>();
            _map.Cities = Cities.Select(c => new CityMark(c.Lat, c.Lon, Loc.T(c.It, c.En))).ToList();
            _map.Home = MaidenheadLocator.TryParse(StationLocator.Value, out var lat, out var lon) ? (lat, lon, StationLocator.Value) : null;
            if (!_centred) { _centred = true; _map.CenterOnHome(); }
            if (_map.Style3 == WorldStyle.Satellites)
            {
                _map.Satellites = SatellitesNow(utc);
                if (_map.Satellites.Count == 0) StatusText.Text = Loc.T("Nessuna orbita salvata: aggiorna i TLE nella scheda Satelliti", "No orbit saved yet: update the TLEs in the Satellites tab");
            }
            _map.Update(utc);
        }

        // the space station first, then the radio amateur and weather satellites whose orbit is already on this PC
        private static List<SatMark> SatellitesNow(DateTime utc)
        {
            var list = new List<SatMark>();
            foreach (var t in SatCatalog.Targets.Where(t => t.Norad > 0 && t.Kind == SatKind.Leo).GroupBy(t => t.Norad).Select(g => g.First())
                         .OrderByDescending(t => t.Norad == 25544))
            {
                if (SatelliteEngine.SubPoint(t, utc) is not { } now) continue;
                var track = new List<(double, double, double)>();
                if (list.Count < 4)
                    for (var m = -25; m <= 50; m++)
                        if (SatelliteEngine.SubPoint(t, utc.AddMinutes(m)) is { } p) track.Add(p);
                list.Add(new SatMark(t.Name, now.Lat, now.Lon, now.AltKm, t.FrequencyMHz, track));
                if (list.Count >= 24) break;
            }
            return list;
        }

        protected override async void Refresh()
        {
            if (_busy) return;
            _busy = true;
            try
            {
                if (_data == null) StatusText.Text = Loc.T("Leggo i dati di propagazione…", "Reading the propagation data…");
                try
                {
                    _data = await Propagation.FetchAsync();
                    StatusText.Text = Loc.T("Dati solari: N0NBH, hamqsl.com · spot: DXSummit · le condizioni delle bande sono una stima, non una garanzia",
                        "Solar data: N0NBH, hamqsl.com · spots: DXSummit · band conditions are an estimate, not a promise");
                }
                catch (Exception e) { StatusText.Text = Loc.T("Dati di propagazione non disponibili: ", "Propagation data not available: ") + e.Message; }
                try { _kp = await Propagation.FetchKpAsync(); } catch (Exception) { }          // the page stays without the chart
                ShowPanels();
                try { _spots = await DxCluster.FetchAsync(60); DrawMap(); } catch (Exception) { }   // the map stays without spots
            }
            finally { _busy = false; }
        }

        // ── the panels on the right ──
        private StackPanel Card(string title)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
            var card = new Border { Child = panel, Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 10), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
                Background = new LinearGradientBrush(Color.FromRgb(24, 28, 70), Color.FromRgb(14, 16, 44), 90) };
            card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush2");
            _side.Children.Add(card);
            return panel;
        }

        private static Color Level(double value, double fair, double poor) =>
            value >= poor ? Color.FromRgb(244, 63, 94) : value >= fair ? Color.FromRgb(251, 191, 36) : Color.FromRgb(52, 211, 153);

        private void ShowPanels()
        {
            _side.Children.Clear();
            if (_data is { } d)
            {
                var card = Card(Loc.T("Dati di propagazione", "Propagation data"));
                var top = new DockPanel();
                var gauge = new SolarGauge(Loc.T("Flusso solare (SFI)", "Solar flux (SFI)"), d.Sfi);
                DockPanel.SetDock(gauge, Dock.Left);
                top.Children.Add(gauge);
                var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                top.Children.Add(right);
                card.Children.Add(top);
                var k = double.TryParse(d.K, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
                var line = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                var number = new TextBlock { Text = d.K.Length > 0 ? d.K : "–", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(double.IsNaN(k) ? Cyan : Level(k, 4, 5)) };
                DockPanel.SetDock(number, Dock.Right);
                line.Children.Add(number);
                line.Children.Add(Muted(Loc.T("Indice K", "K index"), 13));
                right.Children.Add(line);
                var bar = new UniformGrid { Rows = 1, Height = 7, Margin = new Thickness(0, 0, 0, 8) };
                for (var i = 0; i < 9; i++)
                    bar.Children.Add(new Border { Margin = new Thickness(1, 0, 1, 0), CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(i < k ? Level(k, 4, 5) : Color.FromRgb(42, 48, 96)) });
                right.Children.Add(bar);

                var tiles = new UniformGrid { Columns = 3 };
                void Tile(string label, string value)
                {
                    var stack = new StackPanel();
                    var name = Muted(label, 9.5); name.TextWrapping = TextWrapping.Wrap; name.MinHeight = 26; name.ToolTip = label;
                    stack.Children.Add(name);
                    stack.Children.Add(new TextBlock { Text = value.Length > 0 ? value : "–", FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = value });
                    tiles.Children.Add(new Border { Child = stack, Margin = new Thickness(2), Padding = new Thickness(5, 3, 4, 3), CornerRadius = new CornerRadius(7), Background = new SolidColorBrush(Color.FromArgb(120, 49, 57, 116)) });
                }
                Tile(Loc.T("Macchie solari (SN)", "Sunspots (SN)"), d.Sunspots);
                Tile(Loc.T("Indice A", "A index"), d.A);
                Tile(Loc.T("Raggi X", "X-rays"), d.Xray);
                Tile(Loc.T("Vento solare (km/s)", "Solar wind (km/s)"), d.SolarWind);
                Tile(Loc.T("Campo magnetico Bz (nT)", "Magnetic field Bz (nT)"), d.Bz);
                Tile("Aurora", d.Aurora);
                Tile(Loc.T("Flusso di protoni", "Proton flux"), d.ProtonFlux);
                Tile(Loc.T("Campo geomagnetico", "Geomagnetic field"), d.GeomagField);
                Tile(Loc.T("Rumore di fondo", "Signal noise"), d.Noise);
                var muf = new DockPanel();
                var mufValue = new TextBlock { Text = d.Muf.Length > 0 ? d.Muf : "–", FontWeight = FontWeights.SemiBold, FontSize = 14 };
                DockPanel.SetDock(mufValue, Dock.Right);
                muf.Children.Add(mufValue);
                muf.Children.Add(Muted("MUF", 12));
                right.Children.Add(muf);
                card.Children.Add(tiles);

                var hf = Card(Loc.T("Bande HF", "HF bands"));
                BandRow(hf, "", Loc.T("Giorno", "Day"), Loc.T("Notte", "Night"), false);
                foreach (var bands in d.Bands.Select(b => b.Bands).Distinct())
                    BandRow(hf, bands, d.Bands.FirstOrDefault(b => b.Bands == bands && b.Day)?.Condition ?? "", d.Bands.FirstOrDefault(b => b.Bands == bands && !b.Day)?.Condition ?? "", true);

                if (d.Vhf.Count > 0)
                {
                    var vhf = Card("VHF");
                    foreach (var (name, state) in d.Vhf)
                    {
                        var closed = state == "Band Closed";
                        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                        var value = new TextBlock { Text = "● " + (closed ? Loc.T("chiusa", "closed") : state), FontSize = 12, FontWeight = FontWeights.SemiBold,
                            Foreground = new SolidColorBrush(closed ? Color.FromRgb(148, 163, 214) : Color.FromRgb(52, 211, 153)) };
                        DockPanel.SetDock(value, Dock.Right);
                        row.Children.Add(value);
                        row.Children.Add(Muted(name.Replace("vhf-aurora", "Aurora"), 12));
                        vhf.Children.Add(row);
                    }
                }
            }
            if (_kp.Count > 0)
            {
                // under the map, where there is room
                var card = new StackPanel();
                card.Children.Add(new TextBlock { Text = Loc.T("Indice Kp: misurato e previsto", "Kp index: measured and forecast"), FontSize = 12, FontWeight = FontWeights.SemiBold });
                card.Children.Add(new KpChart(_kp) { Height = 64, Margin = new Thickness(0, 3, 0, 0) });
                _kpHost.ToolTip = Loc.T("Barre piene: misurato. Vuote: previsione NOAA. Sotto 4 è tranquillo.", "Full bars: measured. Hollow: NOAA forecast. Below 4 is quiet.");
                _kpHost.Child = card;
            }
            if (_data != null)
            {
                var updated = Muted(Loc.T("Dati del ", "Data of ") + _data.Updated, 11);
                _side.Children.Add(updated);
            }
        }

        private static void BandRow(Panel panel, string bands, string day, string night, bool coloured)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            foreach (var w in new[] { 1.1, 1.0, 1.0 }) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });
            void Cell(int column, string text, Color? color, int bars)
            {
                var content = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = column == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Center };
                if (color is { } c)
                {
                    // signal bars: three good, two fair, one poor
                    for (var i = 1; i <= 3; i++)
                        content.Children.Add(new Border { Width = 3, Height = 3 + i * 3, Margin = new Thickness(0, 0, 1.5, 0), VerticalAlignment = VerticalAlignment.Bottom,
                            Background = new SolidColorBrush(i <= bars ? c : Color.FromRgb(49, 57, 116)) });
                }
                content.Children.Add(new TextBlock { Text = text, FontSize = 12.5, Margin = new Thickness(color == null ? 0 : 4, 0, 0, 0), FontWeight = color == null ? FontWeights.Normal : FontWeights.SemiBold,
                    Foreground = color is { } f ? new SolidColorBrush(f) : new SolidColorBrush(column == 0 ? Color.FromRgb(233, 238, 255) : Color.FromRgb(148, 163, 214)) });
                Grid.SetColumn(content, column);
                g.Children.Add(content);
            }
            (Color? Color, int Bars) Look(string s) => !coloured ? (null, 0) : s switch
            {
                "Good" => (Color.FromRgb(52, 211, 153), 3), "Fair" => (Color.FromRgb(251, 191, 36), 2), "Poor" => (Color.FromRgb(244, 63, 94), 1), _ => (null, 0),
            };
            string Word(string s) => s switch { "Good" => Loc.T("Buona", "Good"), "Fair" => Loc.T("Discreta", "Fair"), "Poor" => Loc.T("Scarsa", "Poor"), _ => s };
            var (dayColor, dayBars) = Look(day);
            var (nightColor, nightBars) = Look(night);
            Cell(0, bands, null, 0);
            Cell(1, coloured ? Word(day) : day, dayColor, dayBars);
            Cell(2, coloured ? Word(night) : night, nightColor, nightBars);
            panel.Children.Add(g);
        }
    }
}
