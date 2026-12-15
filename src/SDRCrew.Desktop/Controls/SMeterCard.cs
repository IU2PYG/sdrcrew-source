using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace SDRCrew.Desktop.Controls
{
    // The colours of the analogue S-meter, shared by every tab that shows it and kept in AppData.
    public sealed class SMeterColors : INotifyPropertyChanged
    {
        public static SMeterColors Instance { get; } = new();
        public event PropertyChangedEventHandler? PropertyChanged;

        private sealed class Stored { public string? Face { get; set; } public string? Needle { get; set; } public string? Scale { get; set; } public string? Red { get; set; } public string? Title { get; set; } }

        private static string PathOf => System.IO.Path.Combine(SDRCrew.Web.Services.AppPaths.UserDataDir, "smeter_colors.json");

        private Color _face = SMeter.DefaultFace, _needle = SMeter.DefaultNeedle, _scale = SMeter.DefaultScale, _red = SMeter.DefaultRedScale, _title = SMeter.DefaultTitle;

        private SMeterColors()
        {
            try
            {
                if (!File.Exists(PathOf)) return;
                var s = JsonSerializer.Deserialize<Stored>(File.ReadAllText(PathOf));
                if (s == null) return;
                _face = ColorSwatchPicker.Parse(s.Face, _face); _needle = ColorSwatchPicker.Parse(s.Needle, _needle);
                _scale = ColorSwatchPicker.Parse(s.Scale, _scale); _red = ColorSwatchPicker.Parse(s.Red, _red);
                _title = ColorSwatchPicker.Parse(s.Title, _title);
            }
            catch { /* unreadable file: defaults */ }
        }

        public Color Face { get => _face; set => Put(ref _face, value, nameof(Face)); }
        public Color Needle { get => _needle; set => Put(ref _needle, value, nameof(Needle)); }
        public Color Scale { get => _scale; set => Put(ref _scale, value, nameof(Scale)); }
        public Color Red { get => _red; set => Put(ref _red, value, nameof(Red)); }
        public Color Title { get => _title; set => Put(ref _title, value, nameof(Title)); }

        // ---- named colour sets: saved by the user, recalled, renamed and deleted from the card ----
        public sealed class Preset
        {
            public string Name { get; set; } = "";
            public string? Face { get; set; } public string? Needle { get; set; } public string? Scale { get; set; } public string? Red { get; set; } public string? Title { get; set; }
            public override string ToString() => Name;
        }

        private static string PresetsPath => System.IO.Path.Combine(SDRCrew.Web.Services.AppPaths.UserDataDir, "smeter_presets.json");
        public ObservableCollection<Preset> Presets { get; } = LoadPresets();

        private static ObservableCollection<Preset> LoadPresets()
        {
            try { if (File.Exists(PresetsPath)) return new ObservableCollection<Preset>((JsonSerializer.Deserialize<System.Collections.Generic.List<Preset>>(File.ReadAllText(PresetsPath)) ?? new()).Where(x => !string.IsNullOrWhiteSpace(x.Name))); }
            catch { /* unreadable file: no saved sets */ }
            return new ObservableCollection<Preset>();
        }

        private void SavePresets()
        {
            try { Directory.CreateDirectory(SDRCrew.Web.Services.AppPaths.UserDataDir); File.WriteAllText(PresetsPath, JsonSerializer.Serialize(Presets.ToList(), new JsonSerializerOptions { WriteIndented = true })); }
            catch { }
        }

        public Preset? Find(string name) => Presets.FirstOrDefault(x => string.Equals(x.Name, name.Trim(), StringComparison.CurrentCultureIgnoreCase));

        /// <summary>Stores the colours now on screen under <paramref name="name"/> (an existing set with that name is replaced).</summary>
        public Preset SavePreset(string name)
        {
            name = name.Trim();
            var p = Find(name); var isNew = p == null; p ??= new Preset { Name = name };
            p.Name = name; p.Face = ColorSwatchPicker.ToHex(_face); p.Needle = ColorSwatchPicker.ToHex(_needle); p.Scale = ColorSwatchPicker.ToHex(_scale); p.Red = ColorSwatchPicker.ToHex(_red); p.Title = ColorSwatchPicker.ToHex(_title);
            if (isNew) Presets.Add(p);
            SavePresets(); return p;
        }

        public void Apply(Preset p)
        {
            Face = ColorSwatchPicker.Parse(p.Face, _face); Needle = ColorSwatchPicker.Parse(p.Needle, _needle); Scale = ColorSwatchPicker.Parse(p.Scale, _scale);
            Red = ColorSwatchPicker.Parse(p.Red, _red); Title = ColorSwatchPicker.Parse(p.Title, _title);
        }

        /// <summary>False when the new name is empty or already used by another set.</summary>
        public bool RenamePreset(Preset p, string newName)
        {
            newName = newName.Trim();
            if (newName.Length == 0) return false;
            var other = Find(newName); if (other != null && !ReferenceEquals(other, p)) return false;
            var i = Presets.IndexOf(p); p.Name = newName;
            if (i >= 0) { Presets.RemoveAt(i); Presets.Insert(i, p); }      // refreshes the list that shows it
            SavePresets(); return true;
        }

        public void DeletePreset(Preset p) { Presets.Remove(p); SavePresets(); }

        public void Reset()
        {
            _face = SMeter.DefaultFace; _needle = SMeter.DefaultNeedle; _scale = SMeter.DefaultScale; _red = SMeter.DefaultRedScale; _title = SMeter.DefaultTitle;
            foreach (var n in new[] { nameof(Face), nameof(Needle), nameof(Scale), nameof(Red), nameof(Title) }) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
            Save();
        }

        private void Put(ref Color field, Color value, string name)
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            Save();
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(SDRCrew.Web.Services.AppPaths.UserDataDir);
                File.WriteAllText(PathOf, JsonSerializer.Serialize(new Stored
                {
                    Face = ColorSwatchPicker.ToHex(_face), Needle = ColorSwatchPicker.ToHex(_needle), Scale = ColorSwatchPicker.ToHex(_scale),
                    Red = ColorSwatchPicker.ToHex(_red), Title = ColorSwatchPicker.ToHex(_title),
                }));
            }
            catch { }
        }
    }

    // A collapsible "S-METER" card: the analogue dial plus the five colour choosers. Drop it under SORGENTE in any tab that
    // has a signal level, binding Dbm / S9Dbm / Active (and Approximate where the gain is a guess).
    public class SMeterCard : Border
    {
        public static readonly DependencyProperty DbmProperty = DependencyProperty.Register(nameof(Dbm), typeof(double), typeof(SMeterCard), new PropertyMetadata(-150.0));
        public static readonly DependencyProperty S9DbmProperty = DependencyProperty.Register(nameof(S9Dbm), typeof(double), typeof(SMeterCard), new PropertyMetadata(-73.0));
        public static readonly DependencyProperty ActiveProperty = DependencyProperty.Register(nameof(Active), typeof(bool), typeof(SMeterCard), new PropertyMetadata(false));
        public static readonly DependencyProperty ApproximateProperty = DependencyProperty.Register(nameof(Approximate), typeof(bool), typeof(SMeterCard), new PropertyMetadata(false));

        public double Dbm { get => (double)GetValue(DbmProperty); set => SetValue(DbmProperty, value); }
        public double S9Dbm { get => (double)GetValue(S9DbmProperty); set => SetValue(S9DbmProperty, value); }
        public bool Active { get => (bool)GetValue(ActiveProperty); set => SetValue(ActiveProperty, value); }
        public bool Approximate { get => (bool)GetValue(ApproximateProperty); set => SetValue(ApproximateProperty, value); }

        public SMeterCard()
        {
            SetResourceReference(StyleProperty, "Card");
            Margin = new Thickness(0, 0, 0, 14);
            Padding = new Thickness(0);

            var meter = new SMeter { HorizontalAlignment = HorizontalAlignment.Stretch };
            Bind(meter, SMeter.DbmProperty, this, nameof(Dbm));
            Bind(meter, SMeter.S9DbmProperty, this, nameof(S9Dbm));
            Bind(meter, SMeter.ActiveProperty, this, nameof(Active));
            Bind(meter, SMeter.ApproximateProperty, this, nameof(Approximate));
            var c = SMeterColors.Instance;
            Bind(meter, SMeter.FaceColorProperty, c, nameof(SMeterColors.Face));
            Bind(meter, SMeter.NeedleColorProperty, c, nameof(SMeterColors.Needle));
            Bind(meter, SMeter.ScaleColorProperty, c, nameof(SMeterColors.Scale));
            Bind(meter, SMeter.RedScaleColorProperty, c, nameof(SMeterColors.Red));
            Bind(meter, SMeter.TitleColorProperty, c, nameof(SMeterColors.Title));

            var rows = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            void Row(string label, DependencyProperty _, string prop)
            {
                var r = rows.RowDefinitions.Count;
                rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var t = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
                t.SetResourceReference(StyleProperty, "SmallMutedText");
                Grid.SetRow(t, r);
                var p = new ColorSwatchPicker { Margin = new Thickness(0, 2, 0, 2) };
                Grid.SetRow(p, r); Grid.SetColumn(p, 1);
                p.SetBinding(ColorSwatchPicker.ColorProperty, new Binding(prop) { Source = c, Mode = BindingMode.TwoWay });
                rows.Children.Add(t); rows.Children.Add(p);
            }
            Row(SDRCrew.Web.Loc.T("Sfondo", "Background"), null!, nameof(SMeterColors.Face));
            Row(SDRCrew.Web.Loc.T("Lancetta", "Needle"), null!, nameof(SMeterColors.Needle));
            Row(SDRCrew.Web.Loc.T("Scala graduata nera", "Black scale"), null!, nameof(SMeterColors.Scale));
            Row(SDRCrew.Web.Loc.T("Scala graduata rossa", "Red scale"), null!, nameof(SMeterColors.Red));
            Row(SDRCrew.Web.Loc.T("Scritta S-METER", "S-METER lettering"), null!, nameof(SMeterColors.Title));

            var reset = new Button { Content = SDRCrew.Web.Loc.T("Colori originali", "Default colours"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            reset.SetResourceReference(StyleProperty, "GhostButton");
            reset.Click += (_, __) => SMeterColors.Instance.Reset();

            // saved colour sets: pick one to apply it, "Save as..." keeps the colours on screen under a name, then rename / delete
            var savedTitle = new TextBlock { Text = SDRCrew.Web.Loc.T("Colori salvati", "Saved colours"), Margin = new Thickness(0, 14, 0, 4) };
            savedTitle.SetResourceReference(StyleProperty, "SmallMutedText");
            var combo = new ComboBox { ItemsSource = c.Presets, DisplayMemberPath = nameof(SMeterColors.Preset.Name), HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 30 };
            var inSet = false;                                                  // true while the list is changed by code: no "apply" then
            var save = new Button { Content = SDRCrew.Web.Loc.T("Salva con nome…", "Save as…"), Margin = new Thickness(0, 6, 6, 0) };
            var rename = new Button { Content = SDRCrew.Web.Loc.T("Rinomina…", "Rename…"), Margin = new Thickness(0, 6, 6, 0) };
            var delete = new Button { Content = SDRCrew.Web.Loc.T("Elimina", "Delete"), Margin = new Thickness(0, 6, 0, 0) };
            foreach (var bt in new[] { save, rename, delete }) bt.SetResourceReference(StyleProperty, "GhostButton");
            void Enable() { rename.IsEnabled = delete.IsEnabled = combo.SelectedItem is SMeterColors.Preset; }
            Enable();
            combo.SelectionChanged += (_, __) => { Enable(); if (!inSet && combo.SelectedItem is SMeterColors.Preset sp) c.Apply(sp); };
            save.Click += (_, __) =>
            {
                var name = NamePrompt.Ask(SDRCrew.Web.Loc.T("Salva i colori", "Save the colours"), SDRCrew.Web.Loc.T("Nome di questo gruppo di colori:", "Name for this set of colours:"), (combo.SelectedItem as SMeterColors.Preset)?.Name ?? "");
                if (string.IsNullOrWhiteSpace(name)) return;
                if (c.Find(name) != null && AppMessageBox.Show(Application.Current?.MainWindow, SDRCrew.Web.Loc.T($"Esiste già un gruppo chiamato «{name.Trim()}». Lo sostituisco con i colori attuali?", $"A set called «{name.Trim()}» already exists. Replace it with the current colours?"),
                        "S-METER", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                var p = c.SavePreset(name); inSet = true; combo.SelectedItem = p; inSet = false; Enable();
            };
            rename.Click += (_, __) =>
            {
                if (combo.SelectedItem is not SMeterColors.Preset sp) return;
                var name = NamePrompt.Ask(SDRCrew.Web.Loc.T("Rinomina", "Rename"), SDRCrew.Web.Loc.T("Nuovo nome:", "New name:"), sp.Name);
                if (string.IsNullOrWhiteSpace(name) || name.Trim() == sp.Name) return;
                inSet = true;
                if (!c.RenamePreset(sp, name))
                    AppMessageBox.Show(Application.Current?.MainWindow, SDRCrew.Web.Loc.T("Esiste già un gruppo con questo nome.", "A set with this name already exists."), "S-METER", MessageBoxButton.OK, MessageBoxImage.Warning);
                combo.SelectedItem = sp; inSet = false; Enable();
            };
            delete.Click += (_, __) =>
            {
                if (combo.SelectedItem is not SMeterColors.Preset sp) return;
                if (AppMessageBox.Show(Application.Current?.MainWindow, SDRCrew.Web.Loc.T($"Elimino il gruppo di colori «{sp.Name}»?", $"Delete the colour set «{sp.Name}»?"), "S-METER", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                inSet = true; c.DeletePreset(sp); combo.SelectedItem = null; inSet = false; Enable();
            };
            var buttons = new WrapPanel { Orientation = Orientation.Horizontal };       // wraps when the right column is narrow
            buttons.Children.Add(save); buttons.Children.Add(rename); buttons.Children.Add(delete);

            var body = new StackPanel { Margin = new Thickness(16, 0, 16, 16) };
            body.Children.Add(meter);
            // The five colour choosers fold into their own small expander (closed by default) so the card stays compact.
            var colours = new StackPanel();
            colours.Children.Add(rows);
            colours.Children.Add(reset);
            colours.Children.Add(savedTitle); colours.Children.Add(combo); colours.Children.Add(buttons);
            var coloursHeader = new TextBlock { Text = SDRCrew.Web.Loc.T("Colori personalizzati", "Custom colours") };
            coloursHeader.SetResourceReference(StyleProperty, "SmallMutedText");
            body.Children.Add(new Expander { IsExpanded = false, Header = coloursHeader, Content = colours, Margin = new Thickness(0, 8, 0, 0) });

            var header = new TextBlock { Text = "S-METER", Margin = new Thickness(0) };
            header.SetResourceReference(StyleProperty, "SectionTitle");
            var exp = new Expander { IsExpanded = true, Header = header, Content = body };
            exp.SetResourceReference(StyleProperty, "CardExpander");
            Child = exp;
        }

        private static void Bind(DependencyObject target, DependencyProperty prop, object source, string path)
            => BindingOperations.SetBinding(target, prop, new Binding(path) { Source = source, Mode = BindingMode.OneWay });
    }

    // A small dark dialog that asks for one line of text (the app has message boxes but no text prompt).
    internal static class NamePrompt
    {
        public static string? Ask(string title, string label, string initial)
        {
            var win = new Window
            {
                Title = title, Width = 380, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = new FontFamily("Segoe UI"), FontSize = 14,
            };
            var owner = Application.Current?.MainWindow; if (owner != null && owner.IsLoaded) win.Owner = owner;
            win.SetResourceReference(Window.BackgroundProperty, "BgBrush"); win.SetResourceReference(Window.ForegroundProperty, "TextBrush");
            var box = new TextBox { Text = initial, MaxLength = 40, Margin = new Thickness(0, 8, 0, 0), MinHeight = 30 };
            var ok = new Button { Content = "OK", IsDefault = true, Padding = new Thickness(22, 6, 22, 6), Margin = new Thickness(8, 0, 0, 0) };
            var cancel = new Button { Content = SDRCrew.Web.Loc.T("Annulla", "Cancel"), IsCancel = true, Padding = new Thickness(18, 6, 18, 6) };
            ok.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton"); cancel.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
            string? result = null;
            ok.Click += (_, __) => { result = box.Text; win.DialogResult = true; };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
            buttons.Children.Add(cancel); buttons.Children.Add(ok);
            var panel = new StackPanel { Margin = new Thickness(22, 20, 22, 20) };
            panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }); panel.Children.Add(box); panel.Children.Add(buttons);
            win.Content = panel;
            win.Loaded += (_, __) => { box.Focus(); box.SelectAll(); };
            return win.ShowDialog() == true ? result : null;
        }
    }
}
