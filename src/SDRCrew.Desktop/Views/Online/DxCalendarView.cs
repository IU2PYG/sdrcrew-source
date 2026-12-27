using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SDRCrew.Web;
using SDRCrew.Web.Services.Online;

namespace SDRCrew.Desktop.Views.Online
{
    // The announced DX operations (NG3K) as a calendar by month, week or day, with the list and the details on the right.
    // Operations the cluster is spotting right now can be tuned from here.
    public sealed class DxCalendarView : OnlinePage
    {
        private enum Mode { Month, Week, Day }
        private static readonly string[] Palette = { "#22D3EE", "#A78BFA", "#34D399", "#FB7185", "#38BDF8", "#E879F9", "#A3E635", "#FB923C" };
        private const int MonthLanes = 5, WeekLanes = 16;

        private readonly ContentControl _calendar = new() { Padding = new Thickness(0, 0, 4, 0) };
        private readonly StackPanel _details = new() { Margin = new Thickness(0, 0, 0, 8) };
        private readonly StackPanel _list = new();
        private readonly TextBox _search = new() { Margin = new Thickness(0, 0, 0, 8) };
        private readonly TextBlock _title = new() { FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        private readonly List<Button> _modeButtons = new();
        private List<DxOperation> _operations = new();
        private List<DxSpot> _spots = new();
        private DateTime _date = DateTime.UtcNow.Date;
        private DateTime _fetched = DateTime.MinValue;
        private DxOperation? _selected;
        private Mode _mode = Mode.Month;
        private bool _busy;

        public DxCalendarView() : base(Loc.T("Calendario DX", "DX calendar"),
            Loc.T("Le spedizioni annunciate su NG3K (ADXO, di Bill Feidt), in inglese. Quelle che il cluster sta segnalando si possono sintonizzare",
                  "The operations announced on NG3K (ADXO, by Bill Feidt). Those the cluster is spotting can be tuned"), TimeSpan.FromSeconds(120))
        {
            NightLook();
            _search.Soft();
            Tools.Children.Add(_title);
            Tools.Children.Add(MakeButton("‹", () => Move(-1)));
            Tools.Children.Add(MakeButton(Loc.T("Oggi", "Today"), () => { _date = DateTime.UtcNow.Date; Draw(); }));
            Tools.Children.Add(MakeButton("›", () => Move(1)));
            foreach (var (mode, text) in new[] { (Mode.Month, Loc.T("Mese", "Month")), (Mode.Week, Loc.T("Settimana", "Week")), (Mode.Day, Loc.T("Giorno", "Day")) })
            {
                var button = MakeButton(text, () => { _mode = mode; Draw(); });
                button.Tag = mode;
                _modeButtons.Add(button);
                Tools.Children.Add(button);
            }

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
            var sheet = NightControls.Glass(_calendar, Cyan, new Thickness(12, 10, 6, 0), new Thickness(4, 6, 4, 4));
            body.Children.Add(sheet);

            var side = new DockPanel { Margin = new Thickness(4, 8, 10, 0) };
            DockPanel.SetDock(_search, Dock.Top);
            _search.ToolTip = Loc.T("Cerca nominativo o paese", "Search call sign or country");
            _search.TextChanged += (_, __) => DrawList();
            side.Children.Add(_search);
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 6, 0), Content = new StackPanel { Children = { _details, _list } } };
            side.Children.Add(scroll);
            Grid.SetColumn(side, 1);
            body.Children.Add(side);
            SetBody(body);
        }

        private static readonly Color Cyan = Color.FromRgb(103, 232, 249);

        protected override async void Refresh()
        {
            if (_busy) return;
            _busy = true;
            try
            {
                if (DateTime.UtcNow - _fetched > TimeSpan.FromMinutes(30))
                {
                    _operations = await DxCalendar.FetchAsync();
                    _fetched = DateTime.UtcNow;
                }
                try { _spots = await DxCluster.FetchAsync(); } catch (Exception) { _spots = new(); }   // the calendar works without the cluster
                Draw();
            }
            catch (Exception e) { StatusText.Text = Loc.T("Calendario non disponibile: ", "Calendar not available: ") + e.Message; }
            finally { _busy = false; }
        }

        private void Move(int step)
        {
            _date = _mode switch { Mode.Month => _date.AddMonths(step), Mode.Week => _date.AddDays(7 * step), _ => _date.AddDays(step) };
            Draw();
        }

        private static DateTime Monday(DateTime d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));

        private static CultureInfo Culture => CultureInfo.CurrentUICulture;

        private static Brush Colour(string call, byte alpha)
        {
            var hash = 0u;
            foreach (var ch in call) hash = hash * 31 + ch;
            var c = (Color)ColorConverter.ConvertFromString(Palette[hash % (uint)Palette.Length]);
            var brush = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
            brush.Freeze();
            return brush;
        }

        private List<DxSpot> SpotsOf(DxOperation o) => !o.IsOn(DateTime.UtcNow) ? new() :
            _spots.Where(s => o.Matches(s.DxCall)).GroupBy(s => Math.Round(s.Khz)).Select(g => g.First()).OrderBy(s => s.Khz).Take(8).ToList();

        private void Draw()
        {
            foreach (var b in _modeButtons) b.SetResourceReference(StyleProperty, (Mode)b.Tag == _mode ? "PrimaryButton" : "GhostButton");
            var monday = Monday(_date);
            _title.Text = _mode switch
            {
                Mode.Month => _date.ToString("MMMM yyyy", Culture),
                Mode.Week => monday.ToString("d MMM", Culture) + " - " + monday.AddDays(6).ToString("d MMM yyyy", Culture),
                _ => _date.ToString("dddd d MMMM yyyy", Culture),
            };
            _calendar.Content = _mode == Mode.Day ? DayList() : Weeks();
            DrawDetails();
            DrawList();
            var on = _operations.Count(o => o.IsOn(DateTime.UtcNow));
            StatusText.Text = string.Format(CultureInfo.InvariantCulture, Loc.T("{0} annunciate, {1} in corso oggi (date UTC)", "{0} announced, {1} on the air today (UTC dates)"), _operations.Count, on);
        }

        private UIElement Weeks()
        {
            var first = _mode == Mode.Month ? Monday(new DateTime(_date.Year, _date.Month, 1)) : Monday(_date);
            var last = _mode == Mode.Month ? new DateTime(_date.Year, _date.Month, 1).AddMonths(1).AddDays(-1) : first.AddDays(6);
            var panel = new StackPanel();
            var names = new UniformGrid { Rows = 1 };
            for (var i = 0; i < 7; i++)
            {
                var day = Muted(first.AddDays(i).ToString("ddd", Culture), 12);
                day.HorizontalAlignment = HorizontalAlignment.Center; day.FontWeight = FontWeights.SemiBold; day.Foreground = new SolidColorBrush(Cyan);
                names.Children.Add(day);
            }
            panel.Children.Add(names);
            for (var week = first; week <= last; week = week.AddDays(7)) panel.Children.Add(Week(week, _mode == Mode.Month ? MonthLanes : WeekLanes));
            return new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new Border { Child = panel, Padding = new Thickness(0, 0, 16, 0) } };
        }

        // one row of seven days: each operation is a bar over the days it lasts, on the first free line
        private UIElement Week(DateTime monday, int lanes)
        {
            var sunday = monday.AddDays(6);
            var grid = new Grid();
            for (var i = 0; i < 7; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(24) });
            for (var i = 0; i < lanes; i++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(21) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(17) });

            for (var i = 0; i < 7; i++)
            {
                var day = monday.AddDays(i);
                var today = day == DateTime.UtcNow.Date;
                var cell = new Border { Margin = new Thickness(2), CornerRadius = new CornerRadius(10), Cursor = Cursors.Hand, BorderThickness = new Thickness(today ? 2 : 1),
                    BorderBrush = new SolidColorBrush(today ? Cyan : Color.FromArgb(70, 120, 140, 230)),
                    Background = new SolidColorBrush(today ? Color.FromArgb(60, 103, 232, 249) : _mode == Mode.Month && day.Month != _date.Month ? Color.FromArgb(25, 90, 100, 180) : Color.FromArgb(65, 70, 84, 180)) };
                cell.MouseLeftButtonUp += (_, __) => OpenDay(day);
                Grid.SetColumn(cell, i); Grid.SetRowSpan(cell, lanes + 2);
                grid.Children.Add(cell);
                var number = new TextBlock { Text = day.Day.ToString(CultureInfo.InvariantCulture), FontSize = 12, Margin = new Thickness(10, 5, 0, 0), IsHitTestVisible = false };
                if (day == DateTime.UtcNow.Date) { number.FontWeight = FontWeights.Bold; number.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush"); }
                else if (_mode == Mode.Month && day.Month != _date.Month) number.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                Grid.SetColumn(number, i);
                grid.Children.Add(number);
            }

            var free = new int[lanes];
            var hidden = new int[7];
            var inWeek = _operations.Where(o => o.Start <= sunday && o.End >= monday)
                // those starting or ending in this week first: the long ones would otherwise fill every line
                .OrderByDescending(o => o.Start >= monday || o.End <= sunday).ThenBy(o => o.Start < monday ? monday : o.Start).ThenBy(o => o.Call, StringComparer.Ordinal);
            foreach (var o in inWeek)
            {
                var from = o.Start <= monday ? 0 : (o.Start - monday).Days;
                var to = o.End >= sunday ? 6 : (o.End - monday).Days;
                var mask = 0;
                for (var i = from; i <= to; i++) mask |= 1 << i;
                var lane = Array.FindIndex(free, taken => (taken & mask) == 0);
                if (lane < 0) { for (var i = from; i <= to; i++) hidden[i]++; continue; }
                free[lane] |= mask;
                var bar = new Border
                {
                    Margin = new Thickness(4, 1, 4, 1), CornerRadius = new CornerRadius(10), Cursor = Cursors.Hand, Padding = new Thickness(8, 0, 4, 0),
                    Background = Colour(o.Call, 0x8C), BorderBrush = o == _selected ? Brushes.White : Colour(o.Call, 0xF0), BorderThickness = new Thickness(o == _selected ? 2 : 1),
                    ToolTip = o.Call + " · " + o.Entity + " · " + Range(o),
                    Child = new TextBlock { Text = (SpotsOf(o).Count > 0 ? "● " : "") + o.Call + "  " + o.Entity, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
                };
                bar.MouseLeftButtonUp += (_, e) => { e.Handled = true; Select(o); };
                Grid.SetColumn(bar, from); Grid.SetColumnSpan(bar, to - from + 1); Grid.SetRow(bar, lane + 1);
                grid.Children.Add(bar);
            }
            for (var i = 0; i < 7; i++)
            {
                if (hidden[i] == 0) continue;
                var day = monday.AddDays(i);
                var more = Muted("+" + hidden[i].ToString(CultureInfo.InvariantCulture) + " " + Loc.T("altre", "more"), 11);
                more.Margin = new Thickness(7, 0, 0, 0); more.Cursor = Cursors.Hand;
                more.MouseLeftButtonUp += (_, __) => OpenDay(day);
                Grid.SetColumn(more, i); Grid.SetRow(more, lanes + 1);
                grid.Children.Add(more);
            }
            return grid;
        }

        private UIElement DayList()
        {
            var panel = new StackPanel();
            foreach (var o in _operations.Where(o => o.IsOn(_date))) panel.Children.Add(Row(o, true));
            if (panel.Children.Count == 0) panel.Children.Add(Muted(Loc.T("Nessuna spedizione annunciata in questo giorno", "No operation announced on this day"), 13));
            return new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new Border { Child = panel, Padding = new Thickness(0, 0, 16, 0) } };
        }

        private void OpenDay(DateTime day) { _date = day; _mode = Mode.Day; Draw(); }

        private void Select(DxOperation o) { _selected = o; Draw(); }

        private static string Range(DxOperation o) => o.Start == o.End ? o.Start.ToString("d MMM yyyy", Culture)
            : o.Start.ToString("d MMM", Culture) + " - " + o.End.ToString("d MMM yyyy", Culture);

        private Border Row(DxOperation o, bool full)
        {
            var text = new StackPanel();
            var spotted = SpotsOf(o).Count > 0;
            text.Children.Add(new TextBlock { Text = (spotted ? "● " : "") + o.Call + "  ·  " + o.Entity, FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            text.Children.Add(Muted(Range(o) + (o.IsOn(DateTime.UtcNow) ? "  ·  " + (spotted ? Loc.T("segnalata ora", "spotted now") : Loc.T("in corso", "on the air")) : ""), 11));
            if (full && o.Info.Length > 0) text.Children.Add(Muted(o.Info, 12));
            var row = new Border { Child = text, Padding = new Thickness(12, 7, 10, 7), Margin = new Thickness(0, 0, 0, 6), CornerRadius = new CornerRadius(12), Cursor = Cursors.Hand,
                BorderThickness = new Thickness(1), BorderBrush = Colour(o.Call, 0x90), Background = Colour(o.Call, 0x30) };
            row.MouseLeftButtonUp += (_, __) => Select(o);
            return row;
        }

        private void DrawDetails()
        {
            _details.Children.Clear();
            if (_selected is not { } o) return;
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = o.Call, FontSize = 18, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = o.Entity + "  ·  " + Range(o), TextWrapping = TextWrapping.Wrap, FontSize = 13 });
            if (o.Info.Length > 0) panel.Children.Add(Muted(o.Info, 12));
            if (o.QslVia.Length > 0) panel.Children.Add(Muted("QSL: " + o.QslVia, 12));
            if (o.Source.Length > 0) panel.Children.Add(Muted(Loc.T("Fonte: ", "Source: ") + o.Source, 12));
            var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            foreach (var spot in SpotsOf(o))
            {
                var tune = MakeButton(spot.Khz.ToString("0.0", CultureInfo.InvariantCulture) + " " + spot.Mode, () => Tune(spot), true);
                tune.Margin = new Thickness(0, 0, 6, 6);
                tune.ToolTip = Loc.T("Sintonizza il ricevitore SDR", "Tune the SDR receiver");
                buttons.Children.Add(tune);
            }
            var link = MakeButton(Loc.T("Apri il sito", "Open the site"), () => OpenLink(o.Link.Length > 0 ? o.Link : DxCalendar.Page));
            link.Margin = new Thickness(0, 0, 6, 6);
            buttons.Children.Add(link);
            panel.Children.Add(buttons);
            var box = new Border { Child = panel, Padding = new Thickness(12, 8, 8, 6), CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1.5), BorderBrush = Colour(o.Call, 0xF0), Background = Colour(o.Call, 0x45), Margin = new Thickness(0, 0, 0, 8) };
            _details.Children.Add(box);
        }

        // spotted now first, then those on the air, then the next ones
        private void DrawList()
        {
            _list.Children.Clear();
            var text = _search.Text.Trim();
            var today = DateTime.UtcNow.Date;
            foreach (var o in _operations.Where(o => o.End >= today && (text.Length == 0 || (o.Call + " " + o.Entity).Contains(text, StringComparison.OrdinalIgnoreCase)))
                         .OrderByDescending(o => SpotsOf(o).Count > 0).ThenByDescending(o => o.IsOn(today)).ThenBy(o => o.Start).Take(80))
                _list.Children.Add(Row(o, false));
        }

        private void Tune(DxSpot spot)
        {
            if (Application.Current.MainWindow is not MainWindow w) return;
            var note = w.RunCommandText(DxCluster.TuneCommand(spot));
            w.ShowTab("spectrum");
            StatusText.Text = note;
        }
    }
}
