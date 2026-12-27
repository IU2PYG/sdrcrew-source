using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using SDRCrew.Web;
using SDRCrew.Web.Services.Online;

namespace SDRCrew.Desktop.Views.Online
{
    // The DX cluster spots, filtered by band, mode and text; a double click tunes the SDR receiver there.
    public sealed class ClusterView : OnlinePage
    {
        private readonly DataGrid _grid = MakeTable();
        private readonly ComboBox _band = new() { Width = 160, Margin = new Thickness(8, 0, 0, 0) };
        private readonly ComboBox _mode = new() { Width = 150, Margin = new Thickness(8, 0, 0, 0) };
        private readonly TextBox _search = new() { Width = 170, Margin = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        private List<DxSpot> _spots = new();
        private bool _busy;

        public ClusterView() : base("DX Cluster", Loc.T("Gli spot di DXSummit, senza registrazione. Doppio clic: il ricevitore SDR si sintonizza lì", "The spots of DXSummit, no sign-up. Double click: the SDR receiver tunes there"), TimeSpan.FromSeconds(60))
        {
            NightLook();
            _band.Soft(); _mode.Soft(); _search.Soft();
            _grid.Stripes();
            var allBands = Loc.T("Tutte le bande", "All bands");
            var allModes = Loc.T("Tutti i modi", "All modes");
            _band.ItemsSource = new[] { allBands }.Concat(DxCluster.Bands.Select(b => b.Name)).ToList();
            _mode.ItemsSource = new[] { allModes, "SSB", "CW", "FT8", "FT4", "RTTY", "FM" };
            _band.SelectedIndex = 0; _mode.SelectedIndex = 0;
            _band.SelectionChanged += (_, __) => Filter();
            _mode.SelectionChanged += (_, __) => Filter();
            _search.TextChanged += (_, __) => Filter();
            _search.ToolTip = Loc.T("Cerca nominativo, paese o commento", "Search call sign, country or comment");
            Tools.Children.Add(_band); Tools.Children.Add(_mode); Tools.Children.Add(_search);
            Tools.Children.Add(MakeButton(Loc.T("Sintonizza", "Tune"), Tune, true));

            Column(_grid, "UTC", nameof(DxSpot.Utc), 60, "HH:mm");
            Column(_grid, "kHz", nameof(DxSpot.Khz), 90, "0.0");
            _grid.Columns.Add(NightControls.BandColumn(Loc.T("Banda", "Band"), nameof(DxSpot.Band), 60));
            _grid.Columns.Add(NightControls.ModeColumn(Loc.T("Modo", "Mode"), nameof(DxSpot.Mode), 66));
            Column(_grid, Loc.T("Stazione DX", "DX station"), nameof(DxSpot.DxCall), 120);
            var flag = new FrameworkElementFactory(typeof(Image));
            flag.SetBinding(Image.SourceProperty, new Binding { Converter = new SpotFlags() });
            flag.SetValue(FrameworkElement.WidthProperty, 21d);
            flag.SetValue(FrameworkElement.HeightProperty, 14d);
            flag.SetValue(Image.StretchProperty, Stretch.Fill);
            _grid.Columns.Add(new DataGridTemplateColumn { CellTemplate = new DataTemplate { VisualTree = flag }, Width = new DataGridLength(44) });
            Column(_grid, Loc.T("Paese", "Country"), nameof(DxSpot.Country), 170);
            Column(_grid, Loc.T("Segnalato da", "Spotted by"), nameof(DxSpot.Spotter), 110);
            Column(_grid, Loc.T("Commento", "Comment"), nameof(DxSpot.Info), 0);
            _grid.MouseDoubleClick += (_, e) => { if (e.ChangedButton == MouseButton.Left) Tune(); };
            SetBody(NightControls.Glass(_grid, Color.FromRgb(103, 232, 249), new Thickness(14, 12, 14, 0), new Thickness(0, 4, 0, 4)));
        }

        protected override async void Refresh()
        {
            if (_busy) return;
            _busy = true;
            try
            {
                _spots = await DxCluster.FetchAsync();
                Filter();
            }
            catch (Exception e) { StatusText.Text = Loc.T("Cluster non disponibile: ", "Cluster not available: ") + e.Message; }
            finally { _busy = false; }
        }

        private void Filter()
        {
            var text = _search.Text.Trim();
            var band = _band.SelectedIndex > 0 ? (string)_band.SelectedItem : null;
            var mode = _mode.SelectedIndex > 0 ? (string)_mode.SelectedItem : null;
            var selected = _grid.SelectedItem as DxSpot;
            var rows = _spots.Where(s => (band == null || s.Band == band) && (mode == null || s.Mode == mode)
                && (text.Length == 0 || (s.DxCall + " " + s.Country + " " + s.Info).Contains(text, StringComparison.OrdinalIgnoreCase))).ToList();
            _grid.ItemsSource = rows;
            if (selected != null) _grid.SelectedItem = rows.FirstOrDefault(s => s.DxCall == selected.DxCall && s.Khz == selected.Khz);
            StatusText.Text = rows.Count.ToString(CultureInfo.InvariantCulture) + Loc.T(" spot · aggiornato alle ", " spots · updated at ") + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                + Loc.T(" · il modo senza commento è stimato dalla frequenza", " · without a comment the mode is guessed from the frequency");
        }

        private void Tune()
        {
            if (_grid.SelectedItem is not DxSpot spot || Application.Current.MainWindow is not MainWindow w) return;
            var note = w.RunCommandText(DxCluster.TuneCommand(spot));
            w.ShowTab("spectrum");
            StatusText.Text = note;
        }
    }
}
