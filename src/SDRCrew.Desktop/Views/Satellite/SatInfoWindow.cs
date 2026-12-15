using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SDRCrew.Web;
using SDRCrew.Web.Services.Satellite;

namespace SDRCrew.Desktop.Views.Satellite
{
    // The card of one satellite: who runs it, when and from where it was launched, what it does, and a picture when a free one is bundled. The hand-written
    // part and the launch facts are embedded (they work off line); for a satellite that is not described the launch facts come from one query to CelesTrak.
    public sealed class SatInfoWindow : Window
    {
        private readonly StackPanel _root = new() { Margin = new Thickness(20) };
        private readonly SatTarget _target;

        public SatInfoWindow(SatTarget target)
        {
            _target = target;
            Title = Loc.T("Scheda del satellite", "Satellite card") + " · " + target.Name;
            Width = 560; MinWidth = 440; MaxHeight = 760; SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            if (Application.Current.MainWindow is { IsLoaded: true } mw) Owner = mw;
            SetResourceReference(BackgroundProperty, "BgBrush");
            SetResourceReference(ForegroundProperty, "TextBrush");
            FontFamily = new FontFamily("Segoe UI"); FontSize = 14;
            Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _root };
            Render(SatInfoData.Build(target.Norad, target.Name), loading: !SatInfoData.HasEntry(target.Norad) && target.Norad > 0 && SatInfoData.Snapshot(target.Norad) == null);
            if (target.Norad > 0 && SatInfoData.Snapshot(target.Norad) == null) _ = LoadOnlineAsync();
        }

        private async System.Threading.Tasks.Task LoadOnlineAsync()
        {
            await SatInfoData.FetchLaunchAsync(_target.Norad);
            Dispatcher.Invoke(() => Render(SatInfoData.Build(_target.Norad, _target.Name), loading: false));
        }

        private TextBlock Muted(string text, double size = 12) { var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap }; t.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); return t; }

        private void Row(string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var g = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var l = Muted(label); Grid.SetColumn(l, 0);
            var v = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap }; Grid.SetColumn(v, 1);
            g.Children.Add(l); g.Children.Add(v); _root.Children.Add(g);
        }

        private void Render(SatCard c, bool loading)
        {
            _root.Children.Clear();
            _root.Children.Add(new TextBlock { Text = c.Name, FontSize = 22, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var sub = c.Norad > 0 ? $"NORAD {c.Norad}" + (c.DesignatorId.Length > 0 ? $" · {c.DesignatorId}" : "") : "";
            if (sub.Length > 0) _root.Children.Add(Muted(sub));

            var photo = LoadPhoto(c.Photo);
            if (photo != null)
            {
                _root.Children.Add(new Image { Source = photo, MaxHeight = 280, Stretch = Stretch.Uniform, Margin = new Thickness(0, 12, 0, 2), HorizontalAlignment = HorizontalAlignment.Left });
                var credit = c.Photo!.Credit + (c.Photo.License.Length > 0 ? " · " + c.Photo.License : "");
                _root.Children.Add(Muted(Loc.T("Foto: ", "Photo: ") + credit, 11));
            }

            var gap = new Border { Height = 12 }; _root.Children.Add(gap);
            if (c.Mission.Length > 0) _root.Children.Add(new TextBlock { Text = c.Mission, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
            Row(Loc.T("Gestito da", "Operated by"), c.Operator);
            Row(Loc.T("Paese", "Country"), c.Country);
            Row(Loc.T("Costruttore", "Built by"), c.Maker);
            Row(Loc.T("Data di lancio", "Launch date"), c.LaunchDate);
            Row(Loc.T("Lanciato da", "Launch site"), c.LaunchSite);
            Row(Loc.T("Stato", "Status"), c.Status);
            if (_target.Norad > 0 && SatelliteEngine.TryGetTleLines(_target, out var tl1, out var tl2) && OrbitShape.FromTle(tl1, tl2) is { } orb)
            {
                var ci = System.Globalization.CultureInfo.CurrentCulture;
                Row(Loc.T("Orbita (dal TLE)", "Orbit (from the TLE)"), string.Format(ci, Loc.T("{0:0}–{1:0} km di quota, inclinazione {2:0.0}°, periodo {3:0} minuti", "{0:0}–{1:0} km altitude, inclination {2:0.0}°, period {3:0} minutes"), orb.PerigeeKm, orb.ApogeeKm, orb.InclinationDeg, orb.PeriodMin));
                if (orb.ReentrySoon) Row(Loc.T("Attenzione", "Warning"), Loc.T("Orbita molto bassa: il satellite sta per rientrare in atmosfera (giorni o settimane).", "Very low orbit: the satellite is about to re-enter the atmosphere (days to weeks)."));
            }
            Row(Loc.T("Strumenti", "Instruments"), c.Instruments);
            Row(Loc.T("Frequenza nel catalogo", "Catalogue frequency"), _target.FrequencyMHz > 0 ? _target.FrequencyMHz.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + " MHz" : "");
            Row(Loc.T("Come si riceve", "How it is received"), _target.LocalHint);

            if (loading) _root.Children.Add(Muted(Loc.T("Cerco i dati di lancio su CelesTrak…", "Looking up the launch data on CelesTrak…")));
            else if (c.Source.Length == 0 && !c.Curated)
                _root.Children.Add(Muted(Loc.T("Nessuna scheda disponibile per questo satellite (e dati di lancio non raggiungibili).", "No card available for this satellite (and the launch data could not be reached).")));
            var foot = c.Source.Length > 0 ? Loc.T("Dati di lancio e stato: ", "Launch data and status: ") + c.Source + ". " : "";
            _root.Children.Add(new Border { Height = 10 });
            _root.Children.Add(Muted(foot + Loc.T("Testi scritti da SDRCrew a mano: controllali sulle fonti ufficiali prima di citarli.", "Texts written by hand for SDRCrew: check them against official sources before quoting them."), 11));
        }

        private static BitmapSource? LoadPhoto(SatPhotoInfo? p)
        {
            if (p == null || p.File.Length == 0) return null;
            try
            {
                var b = new BitmapImage(); b.BeginInit(); b.UriSource = new Uri("pack://application:,,,/SDRCrew;component/Assets/Satellites/" + p.File); b.DecodePixelWidth = 900; b.CacheOption = BitmapCacheOption.OnLoad; b.EndInit(); b.Freeze();
                return b;
            }
            catch (Exception) { return null; }
        }
    }
}
