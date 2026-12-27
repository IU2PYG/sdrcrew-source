using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services.Online;

namespace SDRCrew.Desktop.Views.Online
{
    // Tools for the short-wave listener: the listener reports and their sending to eQSL.cc.
    public sealed class SwlToolsView : OnlinePage
    {
        private sealed record Row(string Id, string Utc, string Call, string Working, string Mhz, string Mode, string Rst, string State);

        private readonly DataGrid _grid = MakeTable();
        private readonly TextBox _user = new();
        private readonly PasswordBox _password = new();
        private readonly TextBox _date = new(), _time = new(), _mhz = new(), _call = new(), _working = new(), _rst = new() { Text = "59" }, _note = new();
        private readonly ComboBox _mode = new() { IsEditable = true, ItemsSource = new[] { "SSB", "USB", "LSB", "CW", "AM", "FM", "FT8", "FT4", "RTTY", "PSK31", "SSTV", "DMR", "C4FM", "DSTAR" }, Text = "SSB" };
        private readonly CheckBox _auto, _decodes;

        public SwlToolsView() : base(Loc.T("Strumenti SWL", "SWL tools"), Loc.T("Rapporti di ascolto e invio delle eQSL con eQSL.cc", "Listener reports and eQSL sending through eQSL.cc"), TimeSpan.FromHours(1))
        {
            NightLook();
            _user.Soft(); _password.Soft(); _date.Soft(); _time.Soft(); _mhz.Soft(); _call.Soft(); _working.Soft(); _rst.Soft(); _note.Soft(); _mode.Soft();
            var column = new StackPanel { Margin = new Thickness(14, 12, 22, 8) };
            var left = new StackPanel();
            column.Children.Add(NightControls.Glass(left, Color.FromRgb(103, 232, 249), new Thickness(0, 0, 0, 10), new Thickness(14, 12, 14, 12)));
            left.Children.Add(Heading(Loc.T("IL TUO ACCOUNT eQSL.cc", "YOUR eQSL.cc ACCOUNT")));
            _user.Text = SwlService.Settings.User;
            _password.Password = SwlService.Password;
            left.Children.Add(Field(Loc.T("Utente (nominativo SWL)", "User (SWL call sign)"), _user));
            left.Children.Add(Field("Password", _password));
            var account = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 4) };
            var save = MakeButton(Loc.T("Salva", "Save"), SaveAccount);
            save.Margin = new Thickness(0, 0, 8, 0);
            account.Children.Add(save);
            account.Children.Add(MakeButton(Loc.T("Registrati su eQSL.cc", "Sign up on eQSL.cc"), () => OpenLink("https://www.eqsl.cc/qslcard/Register.cfm")));
            left.Children.Add(account);
            left.Children.Add(Muted(Loc.T("La password resta su questo PC, cifrata da Windows, e viene inviata solo a eQSL.cc.", "The password stays on this PC, encrypted by Windows, and is sent only to eQSL.cc."), 11));

            _auto = new CheckBox { Content = Wrap(Loc.T("Invia da solo ogni rapporto appena salvato", "Send every report as soon as it is saved")), IsChecked = SwlService.Settings.SendAutomatically, Margin = new Thickness(0, 10, 0, 0) };
            _auto.Click += (_, __) => { SwlService.Settings.SendAutomatically = _auto.IsChecked == true; SwlService.Save(); SwlService.SendIfAutomatic(); };
            _decodes = new CheckBox { Content = Wrap(Loc.T("Crea i rapporti dai segnali digitali che ricevi", "Create reports from the digital signals you receive")), IsChecked = SwlService.Settings.FromDecodes };
            _decodes.Click += Decodes_Click;
            _auto.Soft(); _decodes.Soft();
            left = new StackPanel();
            column.Children.Add(NightControls.Glass(left, Color.FromRgb(244, 114, 182), new Thickness(0, 0, 0, 10), new Thickness(14, 6, 14, 10)));
            left.Children.Add(_auto);
            left.Children.Add(_decodes);
            left.Children.Add(Muted(Loc.T("Uno per stazione, banda e modo. Solo dal tuo ricevitore, mai da uno remoto.", "One per station, band and mode. From your own receiver only, never a remote one."), 11));
            AddAutomaticFilters(left);

            var heading = Heading(Loc.T("NUOVO RAPPORTO", "NEW REPORT"));
            left = new StackPanel();
            column.Children.Add(NightControls.Glass(left, Color.FromRgb(251, 191, 36), new Thickness(0), new Thickness(14, 12, 14, 12)));
            left.Children.Add(heading);
            SetNow();
            left.Children.Add(Pair(Field(Loc.T("Data UTC", "UTC date"), _date), Field(Loc.T("Ora UTC", "UTC time"), _time)));
            left.Children.Add(Pair(Field("MHz", _mhz), Field(Loc.T("Modo", "Mode"), _mode)));
            left.Children.Add(Pair(Field(Loc.T("Stazione ascoltata", "Station heard"), _call), Field(Loc.T("In collegamento con", "Working"), _working)));
            left.Children.Add(Pair(Field("RST", _rst), Field(Loc.T("Nota", "Note"), _note)));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            var add = MakeButton(Loc.T("Salva il rapporto", "Save report"), Add, true);
            add.Margin = new Thickness(0, 0, 8, 0);
            buttons.Children.Add(add);
            buttons.Children.Add(MakeButton(Loc.T("Ora adesso", "Time now"), SetNow));
            left.Children.Add(buttons);

            Tools.Children.Add(MakeButton(Loc.T("Invia quelli in attesa", "Send pending"), () => _ = SwlService.SendPendingAsync(true), true));
            Tools.Children.Add(MakeButton(Loc.T("Elimina", "Delete"), Delete));
            Tools.Children.Add(MakeButton(Loc.T("Esporta ADIF…", "Export ADIF…"), Export));

            Column(_grid, "UTC", nameof(Row.Utc), 125);
            Column(_grid, Loc.T("Ascoltata", "Heard"), nameof(Row.Call), 100);
            Column(_grid, Loc.T("Con", "With"), nameof(Row.Working), 90);
            Column(_grid, "MHz", nameof(Row.Mhz), 80);
            _grid.Columns.Add(NightControls.ModeColumn(Loc.T("Modo", "Mode"), nameof(Row.Mode), 66));
            _grid.Stripes();
            Column(_grid, "RST", nameof(Row.Rst), 45);
            Column(_grid, "eQSL", nameof(Row.State), 0);

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(404) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            body.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = column });
            var log = NightControls.Glass(_grid, Color.FromRgb(103, 232, 249), new Thickness(0, 12, 14, 0), new Thickness(0, 4, 0, 4));
            Grid.SetColumn(log, 1);
            body.Children.Add(log);
            SetBody(body);

            SwlService.Log.Changed += () => Dispatcher.BeginInvoke(new Action(Reload));
            SwlService.Status += s => Dispatcher.BeginInvoke(new Action(() => StatusText.Text = s));
            Reload();
        }

        // how many automatic reports a day, and from which parts of the world
        private void AddAutomaticFilters(Panel panel)
        {
            var noLimit = Loc.T("Senza limite", "No limit");
            var perDay = new ComboBox { IsEditable = true, Width = 160, HorizontalAlignment = HorizontalAlignment.Left, ItemsSource = new[] { "10", "30", "50", "100", "200", "500", noLimit } };
            perDay.Text = SwlService.Settings.PerDay <= 0 ? noLimit : SwlService.Settings.PerDay.ToString(CultureInfo.InvariantCulture);
            void SavePerDay(string text)
            {
                if (text == noLimit) SwlService.Settings.PerDay = 0;
                else if (int.TryParse(text.Trim(), out var n) && n > 0) SwlService.Settings.PerDay = n;
                else return;
                SwlService.Save();
            }
            perDay.SelectionChanged += (_, __) => { if (perDay.SelectedItem is string s) SavePerDay(s); };
            perDay.LostKeyboardFocus += (_, __) => SavePerDay(perDay.Text);
            var limit = Field(Loc.T("Quanti rapporti al giorno", "Reports a day"), perDay.Soft());
            limit.Margin = new Thickness(0, 8, 0, 6);
            panel.Children.Add(limit);

            panel.Children.Add(Muted(Loc.T("Continenti", "Continents"), 11));
            var continents = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
            foreach (var code in SwlZoneFilter.Continents)
            {
                var name = code switch
                {
                    "EU" => Loc.T("Europa", "Europe"), "AF" => Loc.T("Africa", "Africa"), "AS" => Loc.T("Asia", "Asia"),
                    "NA" => Loc.T("Nord America", "North America"), "SA" => Loc.T("Sud America", "South America"), _ => Loc.T("Oceania", "Oceania"),
                };
                var box = new CheckBox { Content = name, IsChecked = !SwlService.Settings.ExcludedContinents.Contains(code), MinWidth = 108, Margin = new Thickness(0, 0, 4, 0) };
                box.Click += (_, __) =>
                {
                    SwlService.Settings.ExcludedContinents.Remove(code);
                    if (box.IsChecked != true) SwlService.Settings.ExcludedContinents.Add(code);
                    SwlService.Save();
                };
                continents.Children.Add(box.Soft());
            }
            panel.Children.Add(continents);

            var zones = new TextBox { Text = SwlService.Settings.CqZones }.Soft();
            zones.TextChanged += (_, __) =>
            {
                SwlService.Settings.CqZones = zones.Text.Trim();
                SwlService.Save();
                StatusText.Text = SwlZoneFilter.ParseZones(zones.Text) == null
                    ? Loc.T("Zone non leggibili: scrivile come 14, 15, 20-22. Finché non sono corrette non creo rapporti.", "Zones not readable: write them as 14, 15, 20-22. No report is created until they are right.")
                    : "";
            };
            panel.Children.Add(Field(Loc.T("Solo zone CQ (vuoto = tutte), es. 14, 15, 20-22", "Only CQ zones (empty = all), e.g. 14, 15, 20-22"), zones));
        }

        // reports left pending (no network, eQSL down) are tried again when the page is shown
        protected override void Refresh()
        {
            if (SwlService.HasAccount && SwlService.Log.All().Any(r => r.Status == SwlStatus.Pending)) SwlService.SendIfAutomatic();
        }

        private static TextBlock Heading(string text) { var t = Muted(text); t.FontWeight = FontWeights.SemiBold; t.Margin = new Thickness(0, 0, 0, 6); return t; }

        private static TextBlock Wrap(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13 };

        private static StackPanel Field(string label, Control input)
        {
            var p = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            p.Children.Add(Muted(label, 11));
            p.Children.Add(input);
            return p;
        }

        private static Grid Pair(UIElement a, UIElement b)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) }); g.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(b, 2);
            g.Children.Add(a); g.Children.Add(b);
            return g;
        }

        private void SetNow()
        {
            var now = DateTime.UtcNow;
            _date.Text = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            _time.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        private void SaveAccount()
        {
            SwlService.SetAccount(_user.Text, _password.Password);
            StatusText.Text = Loc.T("Account salvato su questo PC.", "Account saved on this PC.");
            SwlService.SendIfAutomatic();
        }

        private void Decodes_Click(object sender, RoutedEventArgs e)
        {
            var on = _decodes.IsChecked == true;
            if (on && SwlService.Settings.SendAutomatically && AppMessageBox.Show(Window.GetWindow(this),
                    Loc.T("Con l'invio automatico acceso, le stazioni decodificate riceveranno da sole la tua eQSL, senza che tu le controlli. Accendere?",
                        "With automatic sending on, the decoded stations will receive your eQSL without you checking them. Turn it on?"),
                    Loc.T("Strumenti SWL", "SWL tools"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                _decodes.IsChecked = false;
                on = false;
            }
            SwlService.Settings.FromDecodes = on;
            SwlService.Save();
        }

        private void Add()
        {
            var inv = CultureInfo.InvariantCulture;
            if (!DateTime.TryParseExact(_date.Text.Trim() + " " + _time.Text.Trim(), "yyyy-MM-dd HH:mm", inv, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
            {
                StatusText.Text = Loc.T("Data e ora vanno scritte come 2026-12-27 e 18:30.", "Write date and time as 2026-12-27 and 18:30.");
                return;
            }
            double.TryParse(_mhz.Text.Trim().Replace(',', '.'), NumberStyles.Float, inv, out var mhz);
            var report = new SwlReport
            {
                Utc = utc, Mhz = mhz, Mode = _mode.Text.Trim().ToUpperInvariant(), Call = _call.Text.Trim().ToUpperInvariant(),
                Working = _working.Text.Trim().ToUpperInvariant(), Rst = _rst.Text.Trim(), Note = _note.Text.Trim(),
            };
            if (Eqsl.Check(report) is { } problem) { StatusText.Text = problem; return; }
            SwlService.Log.Add(report);
            _call.Text = ""; _working.Text = ""; _note.Text = "";
            StatusText.Text = Loc.T("Rapporto salvato.", "Report saved.");
            SwlService.SendIfAutomatic();
        }

        private void Delete()
        {
            if (_grid.SelectedItem is Row r) SwlService.Log.Remove(r.Id);
        }

        private void Export()
        {
            var all = SwlService.Log.All();
            if (all.Count == 0) { StatusText.Text = Loc.T("Non ci sono rapporti da esportare.", "There are no reports to export."); return; }
            var dialog = new SaveFileDialog { Filter = "ADIF (*.adi)|*.adi", FileName = "swl_" + DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".adi" };
            if (dialog.ShowDialog() != true) return;
            try { File.WriteAllText(dialog.FileName, Eqsl.Adif(all), Encoding.ASCII); StatusText.Text = dialog.FileName; }
            catch (Exception e) { StatusText.Text = e.Message; }
        }

        private void Reload()
        {
            var selected = (_grid.SelectedItem as Row)?.Id;
            var rows = SwlService.Log.All().Select(r => new Row(r.Id, r.Utc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), r.Call, r.Working,
                r.Mhz.ToString("0.000", CultureInfo.InvariantCulture), r.Mode, r.Rst,
                r.Status switch
                {
                    SwlStatus.Sent => Loc.T("Inviata", "Sent"),
                    SwlStatus.Rejected => Loc.T("Rifiutata: ", "Rejected: ") + r.Answer,
                    _ => Loc.T("In attesa", "Pending"),
                })).ToList();
            _grid.ItemsSource = rows;
            _grid.SelectedItem = rows.FirstOrDefault(r => r.Id == selected);
        }
    }
}
