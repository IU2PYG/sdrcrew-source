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
    // The contests of the week (WA7BNM): the ones on the air at the top, then day by day. A click opens the rules.
    public sealed class ContestView : OnlinePage
    {
        private static readonly Color Cyan = Color.FromRgb(103, 232, 249), Green = Color.FromRgb(52, 211, 153), Amber = Color.FromRgb(251, 191, 36);
        private static readonly Color[] DayColours =
        {
            Color.FromRgb(34, 211, 238), Color.FromRgb(167, 139, 250), Color.FromRgb(244, 114, 182), Color.FromRgb(251, 146, 60),
            Color.FromRgb(96, 165, 250), Color.FromRgb(251, 191, 36), Color.FromRgb(232, 121, 249),
        };

        private readonly StackPanel _list = new() { Margin = new Thickness(20, 12, 24, 8) };
        private readonly TextBox _search = new() { Width = 200, VerticalContentAlignment = VerticalAlignment.Center };
        private List<ContestSlot> _slots = new();
        private DateTime _fetched = DateTime.MinValue;
        private bool _busy;

        public ContestView() : base(Loc.T("Calendario contest", "Contest calendar"),
            Loc.T("I contest della settimana dal WA7BNM Contest Calendar (di Bruce Horn). Un clic apre il regolamento",
                  "The contests of the week from the WA7BNM Contest Calendar (by Bruce Horn). A click opens the rules"), TimeSpan.FromSeconds(60))
        {
            NightLook();
            _search.Soft();
            _search.ToolTip = Loc.T("Cerca un contest", "Search a contest");
            _search.TextChanged += (_, __) => Draw();
            Tools.Children.Add(new TextBlock { Text = Loc.T("Cerca", "Search"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            Tools.Children.Add(_search);
            Tools.Children.Add(MakeButton(Loc.T("Aggiorna", "Refresh"), () => { _fetched = DateTime.MinValue; RefreshNow(); }));

            var links = new WrapPanel { Margin = new Thickness(20, 4, 20, 0) };
            foreach (var (text, url) in new[]
            {
                ("WA7BNM Contest Calendar", "https://www.contestcalendar.com/"),
                ("ARRL", "https://www.arrl.org/contest-calendar"),
                ("DARC", "https://www.darc.de/der-club/referate/conteste/"),
                (Loc.T("Contest VHF italiani", "Italian VHF contests"), "https://www.qsl.net/ik0xcc/calendario_contest.htm"),
            }) links.Children.Add(MakeButton(text + " ↗", () => OpenLink(url)));

            var body = new DockPanel();
            DockPanel.SetDock(links, Dock.Bottom);
            body.Children.Add(links);
            body.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _list });
            SetBody(body);
        }

        // the feed changes once a day, the countdowns every minute
        protected override async void Refresh()
        {
            if (_busy) return;
            if (DateTime.UtcNow - _fetched < TimeSpan.FromHours(3)) { Draw(); return; }
            _busy = true;
            StatusText.Text = Loc.T("Leggo il calendario…", "Reading the calendar…");
            try
            {
                _slots = await ContestCalendar.FetchAsync();
                _fetched = DateTime.UtcNow;
                Draw();
                StatusText.Text = Loc.T("Dati: WA7BNM Contest Calendar. Aggiornato alle ", "Data: WA7BNM Contest Calendar. Updated at ")
                    + DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
            }
            catch (Exception e) { StatusText.Text = Loc.T("Calendario non disponibile: ", "Calendar not available: ") + e.Message; }
            finally { _busy = false; }
        }

        private void Draw()
        {
            _list.Children.Clear();
            var now = DateTime.UtcNow;
            var wanted = _search.Text.Trim();
            var slots = _slots.Where(s => s.End > now && (wanted.Length == 0 || s.Name.Contains(wanted, StringComparison.CurrentCultureIgnoreCase))).ToList();

            var running = slots.Where(s => s.Start <= now).OrderBy(s => s.End).ToList();
            var next = slots.FirstOrDefault(s => s.Start > now);
            var summary = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, -10, 12) };
            summary.Children.Add(Tile(Loc.T("In corso adesso", "On the air now"), running.Count.ToString(CultureInfo.InvariantCulture), "", Green));
            summary.Children.Add(Tile(Loc.T("Il prossimo", "Next one"), next == null ? "—" : Span(next.Start - now), next?.Name ?? "", Amber));
            summary.Children.Add(Tile(Loc.T("In programma", "Coming up"), slots.Count(s => s.Start > now).ToString(CultureInfo.InvariantCulture), "", Cyan));
            _list.Children.Add(summary);

            if (running.Count > 0)
            {
                _list.Children.Add(Heading(Loc.T("● In corso", "● On the air"), Green));
                foreach (var s in running) _list.Children.Add(Row(s, Green, now));
            }
            var day = 0;
            foreach (var group in slots.Where(s => s.Start > now).GroupBy(s => s.Start.Date))
            {
                var colour = DayColours[day++ % DayColours.Length];
                var culture = CultureInfo.GetCultureInfo(Loc.Code);
                _list.Children.Add(Heading(culture.TextInfo.ToUpper(group.Key.ToString("dddd d MMMM", culture)), colour));
                foreach (var s in group) _list.Children.Add(Row(s, colour, now));
            }
            if (slots.Count == 0 && _slots.Count > 0) _list.Children.Add(Muted(Loc.T("Nessun contest trovato", "No contest found"), 14));
        }

        private static SolidColorBrush Tint(Color c, byte alpha) => new(Color.FromArgb(alpha, c.R, c.G, c.B));
        private static Brush Wash(Color c, byte from, byte to) => new LinearGradientBrush(Color.FromArgb(from, c.R, c.G, c.B), Color.FromArgb(to, c.R, c.G, c.B), 0);

        private static Border Tile(string label, string value, string under, Color colour)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Tint(colour, 255), FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = value, FontSize = 28, FontWeight = FontWeights.Bold });
            var line = Muted(under.Length == 0 ? " " : under, 12);
            line.TextWrapping = TextWrapping.NoWrap; line.TextTrimming = TextTrimming.CharacterEllipsis;
            panel.Children.Add(line);
            return new Border { Child = panel, Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(14, 8, 14, 8), CornerRadius = new CornerRadius(16),
                BorderThickness = new Thickness(1.2), BorderBrush = Tint(colour, 150), Background = Wash(colour, 80, 20) };
        }

        private static TextBlock Heading(string text, Color colour) => new()
        {
            Text = text, FontSize = 13, FontWeight = FontWeights.Bold, Foreground = Tint(colour, 255), Margin = new Thickness(4, 6, 0, 6),
        };

        private static Border Row(ContestSlot s, Color colour, DateTime now)
        {
            string Utc(DateTime t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);
            var row = new DockPanel();

            var times = s.Start.Date == s.End.Date || (s.End - s.Start) < TimeSpan.FromDays(1) && s.End.TimeOfDay == TimeSpan.Zero
                ? Utc(s.Start) + " – " + (s.End.Date > s.Start.Date ? "24:00" : Utc(s.End))
                : s.Start.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture) + " – " + s.End.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
            var clock = new StackPanel();
            clock.Children.Add(new TextBlock { Text = times + " UTC", FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            var local = Muted(Loc.T("ora locale ", "local time ") + s.Start.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), 11);
            local.HorizontalAlignment = HorizontalAlignment.Center;
            clock.Children.Add(local);
            var pill = new Border { Child = clock, Width = 210, Margin = new Thickness(0, 0, 14, 0), Padding = new Thickness(6, 4, 6, 4), CornerRadius = new CornerRadius(10),
                Background = Tint(colour, 55), BorderBrush = Tint(colour, 160), BorderThickness = new Thickness(1) };
            DockPanel.SetDock(pill, Dock.Left);
            row.Children.Add(pill);

            var state = new TextBlock
            {
                Text = s.Start <= now ? Loc.T("finisce tra ", "ends in ") + Span(s.End - now) : Loc.T("tra ", "in ") + Span(s.Start - now),
                FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Tint(s.Start <= now ? Green : colour, 255), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
            };
            DockPanel.SetDock(state, Dock.Right);
            row.Children.Add(state);

            var name = new TextBlock { Text = s.Note.Length == 0 ? s.Name : s.Name + "  (" + s.Note + ")", FontSize = 14, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            row.Children.Add(name);

            var card = new Border { Child = row, Margin = new Thickness(0, 0, 0, 7), Padding = new Thickness(10, 7, 14, 7), CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1), BorderBrush = Tint(colour, 90), Background = Wash(colour, 55, 14), Cursor = Cursors.Hand, ToolTip = s.Name };
            card.MouseLeftButtonUp += (_, __) => OpenLink(s.Link);
            card.MouseEnter += (_, __) => card.BorderBrush = Tint(colour, 255);
            card.MouseLeave += (_, __) => card.BorderBrush = Tint(colour, 90);
            return card;
        }

        private static string Span(TimeSpan t)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling(t.TotalMinutes));
            if (minutes < 60) return minutes + " min";
            if (minutes < 24 * 60) return minutes / 60 + " h " + (minutes % 60).ToString("00", CultureInfo.InvariantCulture) + " min";
            return minutes / 1440 + Loc.T(" g ", " d ") + minutes % 1440 / 60 + " h";
        }
    }
}
