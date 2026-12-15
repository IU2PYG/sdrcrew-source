using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using SDRCrew.Web;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Dv
{
    // The user's own database for DMR (talkgroups, radios, repeaters) and TETRA (radios / groups, networks): a table per kind instead of
    // editing the text files by hand. It writes the same files the programme already reads (dmr_personal.csv, tetra_personal.csv), so
    // everything typed here wins over the downloaded lists and survives every update.
    public sealed class PersonalListsWindow : Window
    {
        /// <summary>One table row: up to six text cells, shown as columns A..F.</summary>
        public sealed class PRow
        {
            public string A { get; set; } = ""; public string B { get; set; } = ""; public string C { get; set; } = "";
            public string D { get; set; } = ""; public string E { get; set; } = ""; public string F { get; set; } = "";
        }

        private readonly DmrUserDirectory _dmr;
        private readonly ObservableCollection<PRow> _tg = new(), _users = new(), _repeaters = new(), _ssi = new(), _gssi = new(), _icons = new(), _networks = new();
        private readonly TextBlock _status;

        public PersonalListsWindow(DmrUserDirectory dmr)
        {
            _dmr = dmr;
            Title = Loc.T("Il mio database: DMR e TETRA", "My database: DMR and TETRA");
            Width = 900; Height = 620; MinWidth = 700; MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            if (Application.Current.MainWindow is { IsLoaded: true } mw) Owner = mw;
            SetResourceReference(BackgroundProperty, "BgBrush");
            SetResourceReference(ForegroundProperty, "TextBrush");
            FontFamily = new FontFamily("Segoe UI"); FontSize = 14;

            Load();

            var root = new DockPanel { Margin = new Thickness(16) };
            var hint = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
                Text = Loc.T("Quello che scrivi qui ha la precedenza sugli elenchi scaricati e resta dopo ogni aggiornamento. Aggiungi righe con «+ Aggiungi riga», poi premi Salva. Le voci che togli spariscono del tutto al prossimo avvio.",
                             "What you type here wins over the downloaded lists and stays after every update. Add rows with “+ Add row”, then press Save. Entries you remove are gone for good at the next start."),
            };
            DockPanel.SetDock(hint, Dock.Top); root.Children.Add(hint);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            _status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0), Opacity = 0.8 };
            var save = new Button { Content = Loc.T("Salva", "Save"), Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 0, 8, 0) };
            if (Application.Current.TryFindResource("PrimaryButton") is Style ps) save.Style = ps;
            save.Click += (_, __) => Save();
            var close = new Button { Content = Loc.T("Chiudi", "Close"), Padding = new Thickness(18, 6, 18, 6) };
            if (Application.Current.TryFindResource("GhostButton") is Style gs) close.Style = gs;
            close.Click += (_, __) => Close();
            buttons.Children.Add(_status); buttons.Children.Add(save); buttons.Children.Add(close);
            DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);

            var tabs = new TabControl();
            tabs.Items.Add(Tab(Loc.T("DMR · Talkgroup", "DMR · Talkgroups"), _tg,
                Loc.T("Il nome può includere lo slot, ad esempio «Italia · TS2».", "The name can include the slot, for example “Italy · TS2”."),
                (Loc.T("TG (numero)", "TG (number)"), 110), (Loc.T("Nome", "Name"), 360)));
            tabs.Items.Add(Tab(Loc.T("DMR · Radio", "DMR · Radios"), _users, "",
                (Loc.T("ID radio", "Radio ID"), 100), (Loc.T("Nominativo", "Callsign"), 120), (Loc.T("Nome", "Name"), 160), (Loc.T("Città", "City"), 160)));
            tabs.Items.Add(Tab(Loc.T("DMR · Ripetitori", "DMR · Repeaters"), _repeaters,
                Loc.T("Frequenza e offset in MHz (offset negativo, ad esempio -7.6); il color code da 0 a 15.", "Frequency and offset in MHz (negative offset, for example -7.6); colour code 0 to 15."),
                (Loc.T("ID", "ID"), 90), (Loc.T("Nominativo", "Callsign"), 110), (Loc.T("MHz", "MHz"), 80), (Loc.T("Offset", "Offset"), 70), (Loc.T("Color code", "Colour code"), 80), (Loc.T("Città", "City"), 160)));
            tabs.Items.Add(Tab(Loc.T("TETRA · Radio (ISSI)", "TETRA · Radios (ISSI)"), _ssi,
                Loc.T("ISSI: il numero di una singola radio.", "ISSI: the number of a single radio."),
                (Loc.T("ISSI", "ISSI"), 130), (Loc.T("Nome", "Name"), 360)));
            tabs.Items.Add(Tab(Loc.T("TETRA · Gruppi (GSSI)", "TETRA · Groups (GSSI)"), _gssi,
                Loc.T("GSSI: il numero di un gruppo di conversazione (talkgroup).", "GSSI: the number of a talk group."),
                (Loc.T("GSSI", "GSSI"), 130), (Loc.T("Nome", "Name"), 360)));
            tabs.Items.Add(IconTab());
            tabs.Items.Add(Tab(Loc.T("TETRA · Reti", "TETRA · Networks"), _networks, "",
                ("MCC", 80), ("MNC", 80), (Loc.T("Nome", "Name"), 360)));
            root.Children.Add(tabs);
            Content = root;
        }

        private TabItem IconTab()
        {
            var tab = Tab(Loc.T("TETRA · Icone", "TETRA · Icons"), _icons,
                Loc.T("Scegli l'icona che la mappa mostra per le radio il cui numero inizia con il prefisso (es. 118 = tutte quelle che iniziano con 118; un numero intero vale solo per quella radio). Se più prefissi coincidono vince il più lungo.",
                      "Pick the icon the map shows for radios whose number starts with the prefix (e.g. 118 = every number starting with 118; a whole number applies to that one radio). When several prefixes match the longest wins."),
                (Loc.T("Prefisso", "Prefix"), 120));
            var grid = (DataGrid)((DockPanel)tab.Content).Children.OfType<DataGrid>().First();
            var items = TetraPersonalList.IconCatalog.Select(c => new IconChoice(c.Glyph, c.Glyph + "  " + Loc.T(c.It, c.En))).ToList();
            grid.Columns.Add(new DataGridComboBoxColumn
            {
                Header = Loc.T("Icona", "Icon"), Width = new DataGridLength(300), ItemsSource = items,
                SelectedValuePath = nameof(IconChoice.Glyph), DisplayMemberPath = nameof(IconChoice.Label),
                SelectedValueBinding = new Binding("B") { UpdateSourceTrigger = UpdateSourceTrigger.LostFocus },
            });
            return tab;
        }

        private sealed record IconChoice(string Glyph, string Label);

        private static TabItem Tab(string header, ObservableCollection<PRow> rows, string note, params (string Header, double Width)[] cols)
        {
            var grid = new DataGrid
            {
                ItemsSource = rows, AutoGenerateColumns = false, CanUserAddRows = true, CanUserDeleteRows = true, CanUserSortColumns = false,
                HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), RowHeight = 28,
                SelectionUnit = DataGridSelectionUnit.CellOrRowHeader,
            };
            var props = new[] { "A", "B", "C", "D", "E", "F" };
            for (var i = 0; i < cols.Length; i++)
                grid.Columns.Add(new DataGridTextColumn { Header = cols[i].Header, Binding = new Binding(props[i]) { UpdateSourceTrigger = UpdateSourceTrigger.LostFocus }, Width = new DataGridLength(cols[i].Width) });
            var panel = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            if (note.Length > 0)
            {
                var n = new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6), Opacity = 0.75 };
                DockPanel.SetDock(n, Dock.Top); panel.Children.Add(n);
            }
            var add = new Button { Content = Loc.T("+ Aggiungi riga", "+ Add row"), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 8, 0, 0) };
            if (Application.Current.TryFindResource("GhostButton") is Style gb) add.Style = gb;
            add.Click += (_, __) =>
            {
                grid.CommitEdit(DataGridEditingUnit.Row, true);
                var row = new PRow(); rows.Add(row);
                grid.SelectedItem = row; grid.ScrollIntoView(row);
                grid.CurrentCell = new DataGridCellInfo(row, grid.Columns[0]);
                grid.Focus(); grid.BeginEdit();
            };
            DockPanel.SetDock(add, Dock.Bottom); panel.Children.Add(add);
            panel.Children.Add(grid);
            return new TabItem { Header = header, Content = panel };
        }

        private void Load()
        {
            string path = _dmr.EnsurePersonalList();
            try
            {
                var (tg, users, reps) = DmrUserDirectory.ParsePersonal(File.ReadAllLines(path));
                foreach (var p in tg.OrderBy(p => p.Key)) _tg.Add(new PRow { A = p.Key.ToString(CultureInfo.InvariantCulture), B = p.Value });
                foreach (var u in users) _users.Add(new PRow { A = u.RadioId.ToString(CultureInfo.InvariantCulture), B = u.Callsign, C = u.FirstName, D = u.City });
                foreach (var r in reps)
                    _repeaters.Add(new PRow
                    {
                        A = r.Id.ToString(CultureInfo.InvariantCulture), B = r.Callsign,
                        C = r.FrequencyMHz > 0 ? r.FrequencyMHz.ToString("0.#####", CultureInfo.InvariantCulture) : "",
                        D = r.OffsetMHz != 0 ? r.OffsetMHz.ToString("0.#####", CultureInfo.InvariantCulture) : "",
                        E = r.ColorCode >= 0 ? r.ColorCode.ToString(CultureInfo.InvariantCulture) : "", F = r.City,
                    });
            }
            catch { /* unreadable file: start with empty tables */ }
            foreach (var e in TetraPersonalList.Load())
            {
                if (e.Kind == "icon") { _icons.Add(new PRow { A = e.Extra, B = e.Name }); continue; }
                if (e.Kind == "gssi") _gssi.Add(new PRow { A = e.A.ToString(CultureInfo.InvariantCulture), B = e.Name });
                else if (e.Kind == "issi") _ssi.Add(new PRow { A = e.A.ToString(CultureInfo.InvariantCulture), B = e.Name });
                else _networks.Add(new PRow { A = e.A.ToString(CultureInfo.InvariantCulture), B = e.B.ToString(CultureInfo.InvariantCulture), C = e.Name });
            }
        }

        private static string Clean(string s) => (s ?? "").Replace(',', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        private static bool IsNumber(string s) => uint.TryParse((s ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _);

        /// <summary>The text of the DMR personal file for these tables (rows with a bad number or an empty name are left out).</summary>
        public static List<string> BuildDmrLines(IEnumerable<PRow> tg, IEnumerable<PRow> users, IEnumerable<PRow> repeaters, out int skipped)
        {
            skipped = 0;
            var lines = new List<string>
            {
                "# SDRCrew - elenco personale DMR / personal DMR list",
                "#   tg,<id>,<nome/name>",
                "#   user,<radio id>,<nominativo/callsign>,<nome/name>,<citta'/city>",
                "#   repeater,<id>,<nominativo/callsign>,<MHz>,<offset MHz>,<color code>,<citta'/city>",
            };
            foreach (var r in tg)
            {
                if (IsNumber(r.A) && Clean(r.B).Length > 0) lines.Add($"tg,{r.A.Trim()},{Clean(r.B)}");
                else if (!string.IsNullOrWhiteSpace(r.A + r.B)) skipped++;
            }
            foreach (var r in users)
            {
                if (IsNumber(r.A)) lines.Add($"user,{r.A.Trim()},{Clean(r.B)},{Clean(r.C)},{Clean(r.D)}");
                else if (!string.IsNullOrWhiteSpace(r.A + r.B + r.C + r.D)) skipped++;
            }
            foreach (var r in repeaters)
            {
                if (IsNumber(r.A)) lines.Add($"repeater,{r.A.Trim()},{Clean(r.B)},{Clean(r.C)},{Clean(r.D)},{Clean(r.E)},{Clean(r.F)}");
                else if (!string.IsNullOrWhiteSpace(r.A + r.B + r.C + r.D + r.E + r.F)) skipped++;
            }
            return lines;
        }

        private void Save()
        {
            var skipped = 0;
            try
            {
                var lines = BuildDmrLines(_tg, _users, _repeaters, out var s1);
                skipped += s1;
                File.WriteAllLines(_dmr.EnsurePersonalList(), lines);
                _dmr.ReloadPersonal();

                var tetra = new List<TetraPersonalList.Entry>();
                foreach (var (list, kind) in new[] { (_ssi, "issi"), (_gssi, "gssi") })
                    foreach (var r in list)
                    {
                        if (long.TryParse(r.A?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var ssi) && Clean(r.B).Length > 0) tetra.Add(new(kind, ssi, 0, Clean(r.B)));
                        else if (!string.IsNullOrWhiteSpace(r.A + r.B)) skipped++;
                    }
                foreach (var r in _icons)
                {
                    var prefix = r.A?.Trim() ?? "";
                    if (prefix.Length > 0 && prefix.All(char.IsDigit) && Clean(r.B).Length > 0) tetra.Add(new("icon", 0, 0, Clean(r.B), prefix));
                    else if (!string.IsNullOrWhiteSpace(r.A + r.B)) skipped++;
                }
                foreach (var r in _networks)
                {
                    if (int.TryParse(r.A?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var mcc) && int.TryParse(r.B?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var mnc) && Clean(r.C).Length > 0)
                        tetra.Add(new("network", mcc, mnc, Clean(r.C)));
                    else if (!string.IsNullOrWhiteSpace(r.A + r.B + r.C)) skipped++;
                }
                TetraPersonalList.Save(tetra);
                _status.Text = skipped == 0 ? Loc.T("Salvato.", "Saved.")
                    : string.Format(CultureInfo.CurrentCulture, Loc.T("Salvato. {0} righe incomplete sono state ignorate.", "Saved. {0} incomplete rows were ignored."), skipped);
            }
            catch (Exception ex)
            {
                _status.Text = Loc.T("Non riesco a salvare: ", "Cannot save: ") + ex.Message;
            }
        }
    }
}
