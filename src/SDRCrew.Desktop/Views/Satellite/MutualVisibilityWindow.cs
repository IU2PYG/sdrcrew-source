using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Satellite;

namespace SDRCrew.Desktop.Views.Satellite
{
    // "Visibilità reciproca": when two stations (you and a friend, given as locators) can both see a low-orbit satellite at the same time,
    // which is when a QSO through it is possible. Plain geometry from the satellite's stored orbit; times in UTC (what hams agree on) and local.
    public sealed class MutualVisibilityWindow : Window
    {
        private readonly SatelliteEngine _sat;
        private readonly SatTarget _target;
        private readonly TextBox _mine, _other;
        private readonly ComboBox _minEl, _hours;
        private readonly TextBlock _summary;
        private readonly ListBox _list;
        private string _copyText = "";

        public MutualVisibilityWindow(SatelliteEngine sat, SatTarget target, string myLocator)
        {
            _sat = sat; _target = target;
            Title = Loc.T("Visibilità reciproca · ", "Mutual visibility · ") + target.Name;
            Width = 780; Height = 560; MinWidth = 640; MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            if (Application.Current.MainWindow is { IsLoaded: true } mw) Owner = mw;
            SetResourceReference(BackgroundProperty, "BgBrush");
            SetResourceReference(ForegroundProperty, "TextBrush");
            FontFamily = new FontFamily("Segoe UI"); FontSize = 14;

            var root = new StackPanel { Margin = new Thickness(18) };
            root.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
                Text = Loc.T("Dice quando tu e un'altra stazione potete vedere insieme questo satellite: sono i momenti in cui un collegamento attraverso di lui è possibile. Scrivi i locatori (per esempio JN54) oppure le coordinate «45.5, 9.2».",
                             "Shows when you and another station can see this satellite at the same time: the moments a contact through it is possible. Type the locators (for example JN54) or coordinates \"45.5, 9.2\"."),
            });

            var form = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            for (var c = 0; c < 4; c++) form.ColumnDefinitions.Add(new ColumnDefinition { Width = c % 2 == 0 ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            form.RowDefinitions.Add(new RowDefinition()); form.RowDefinitions.Add(new RowDefinition());
            _mine = new TextBox { Text = myLocator, Margin = new Thickness(8, 0, 16, 8), MinWidth = 120 };
            _other = new TextBox { Margin = new Thickness(8, 0, 0, 8), MinWidth = 120 };
            _minEl = new ComboBox { Margin = new Thickness(8, 0, 16, 0), MinWidth = 120, ItemsSource = new[] { "0°", "5°", "10°", "15°" }, SelectedIndex = 1 };
            _hours = new ComboBox { Margin = new Thickness(8, 0, 0, 0), MinWidth = 120, ItemsSource = new[] { "24", "48", "72" }, SelectedIndex = 1 };
            AddRow(form, 0, Loc.T("La tua posizione", "Your position"), _mine, Loc.T("Altra stazione", "Other station"), _other);
            AddRow(form, 1, Loc.T("Elevazione minima", "Minimum elevation"), _minEl, Loc.T("Ore da guardare", "Hours to look at"), _hours);
            root.Children.Add(form);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
            var go = new Button { Content = Loc.T("Calcola", "Calculate"), Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 0, 8, 0) };
            if (Application.Current.TryFindResource("PrimaryButton") is Style ps) go.Style = ps;
            go.Click += (_, __) => Calculate();
            var copy = new Button { Content = Loc.T("Copia l'elenco", "Copy the list"), Padding = new Thickness(14, 6, 14, 6) };
            if (Application.Current.TryFindResource("GhostButton") is Style gs) copy.Style = gs;
            copy.Click += (_, __) => { if (_copyText.Length > 0) { try { Clipboard.SetText(_copyText); copy.Content = Loc.T("Copiato", "Copied"); } catch { } } };
            buttons.Children.Add(go); buttons.Children.Add(copy);
            root.Children.Add(buttons);

            _summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            _summary.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            root.Children.Add(_summary);

            _list = new ListBox { Height = 250, FontFamily = new FontFamily("Consolas"), FontSize = 13, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
            root.Children.Add(_list);
            Content = root;
            _other.Focus();
        }

        /// <summary>Dev aid (SDRCREW_MUTUALSHOT): fills in the other station, calculates and saves a picture of the window.</summary>
        public void RunDemo(string other, string pngPath)
        {
            _other.Text = other; Calculate();
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    var el = (FrameworkElement)Content;
                    var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    var dv = new DrawingVisual();
                    using (var dc = dv.RenderOpen()) { dc.DrawRectangle((Brush)FindResource("BgBrush"), null, new Rect(0, 0, ActualWidth, ActualHeight)); dc.DrawRectangle(new VisualBrush(el), null, new Rect(0, 0, el.ActualWidth, el.ActualHeight)); }
                    rtb.Render(dv);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                    using var f = System.IO.File.Create(pngPath); enc.Save(f);
                }
                catch { }
            }));
        }

        private static void AddRow(Grid g, int row, string l1, UIElement c1, string l2, UIElement c2)
        {
            TextBlock Label(string t) { var b = new TextBlock { Text = t, VerticalAlignment = VerticalAlignment.Center }; b.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); return b; }
            var a = Label(l1); Grid.SetRow(a, row); Grid.SetColumn(a, 0);
            Grid.SetRow(c1, row); Grid.SetColumn(c1, 1);
            var b2 = Label(l2); Grid.SetRow(b2, row); Grid.SetColumn(b2, 2);
            Grid.SetRow(c2, row); Grid.SetColumn(c2, 3);
            g.Children.Add(a); g.Children.Add(c1); g.Children.Add(b2); g.Children.Add(c2);
        }

        private void Calculate()
        {
            _list.Items.Clear(); _copyText = "";
            if (!MaidenheadLocator.TryParse(_mine.Text, out var laA, out var loA)) { _summary.Text = Loc.T("La tua posizione non è valida (scrivi un locatore come JN54 oppure «45.5, 9.2»).", "Your position is not valid (type a locator like JN54 or \"45.5, 9.2\")."); return; }
            if (!MaidenheadLocator.TryParse(_other.Text, out var laB, out var loB)) { _summary.Text = Loc.T("La posizione dell'altra stazione non è valida (locatore come JN54 oppure «45.5, 9.2»).", "The other station's position is not valid (a locator like JN54 or \"45.5, 9.2\")."); return; }
            var minEl = double.Parse(((string)_minEl.SelectedItem).TrimEnd('°'), CultureInfo.InvariantCulture);
            var hours = double.Parse((string)_hours.SelectedItem, CultureInfo.InvariantCulture);
            var res = _sat.MutualVisibility(_target, laA, loA, laB, loB, DateTime.UtcNow, hours, minEl);
            if (res == null) { _summary.Text = Loc.T("Di questo satellite non ho ancora l'orbita: aggiornala dalla scheda Satelliti e riprova.", "I do not have this satellite's orbit yet: update it in the Satellites tab and try again."); return; }
            var age = SatelliteEngine.TleAge(_target);
            if (res.Count == 0)
            {
                _summary.Text = Loc.T($"Nelle prossime {hours:0} ore le due stazioni non vedono mai insieme il satellite sopra {minEl:0}°. Prova con più ore o con un'elevazione minima più bassa.",
                                      $"In the next {hours:0} hours the two stations never see the satellite together above {minEl:0}°. Try more hours or a lower minimum elevation.");
                return;
            }
            var sb = new StringBuilder();
            sb.AppendLine($"{_target.Name}  ·  {_mine.Text.Trim()} ↔ {_other.Text.Trim()}  ·  UTC");
            foreach (var w in res)
            {
                var line = string.Format(CultureInfo.CurrentUICulture, "{0:ddd dd MMM}  {0:HH:mm}–{1:HH:mm} UTC  ({2:HH:mm}–{3:HH:mm} {4})  {5,3:0} min   {6} {7,3:0}°  {8} {9,3:0}°",
                    w.StartUtc, w.EndUtc, w.StartUtc.ToLocalTime(), w.EndUtc.ToLocalTime(), Loc.T("locale", "local"), Math.Max(1, w.Duration.TotalMinutes),
                    Loc.T("tu", "you"), w.MaxElevationA, Loc.T("altro", "other"), w.MaxElevationB);
                _list.Items.Add(line); sb.AppendLine(line);
            }
            _copyText = sb.ToString();
            var best = res.OrderByDescending(w => Math.Min(w.MaxElevationA, w.MaxElevationB)).First();
            _summary.Text = Loc.T($"{res.Count} finestre nelle prossime {hours:0} ore. La migliore: {best.StartUtc:ddd dd MMM HH:mm} UTC, per {Math.Max(1, best.Duration.TotalMinutes):0} min (elevazione massima {best.MaxElevationA:0}° tu, {best.MaxElevationB:0}° l'altro).",
                                  $"{res.Count} windows in the next {hours:0} hours. The best: {best.StartUtc:ddd dd MMM HH:mm} UTC, for {Math.Max(1, best.Duration.TotalMinutes):0} min (maximum elevation {best.MaxElevationA:0}° you, {best.MaxElevationB:0}° the other).")
                + (age is { } a && a.TotalDays > 7 ? Loc.T($" Attenzione: l'orbita ha {a.TotalDays:0} giorni, gli orari possono essere imprecisi.", $" Note: the orbit is {a.TotalDays:0} days old, the times may be off.") : "");
        }
    }
}
