using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SDRCrew.Web;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Satellite
{
    // Space weather from NOAA SWPC (public domain): Kp, solar wind, flux, flares, storm scales, with a few plain words on what they mean for HF and for the satellite signals.
    public sealed class SpaceWeatherWindow : Window
    {
        private readonly StackPanel _root = new() { Margin = new Thickness(20) };

        public SpaceWeatherWindow()
        {
            Title = Loc.T("Meteo spaziale", "Space weather");
            Width = 520; MinWidth = 420; MaxHeight = 700; SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            if (Application.Current.MainWindow is { IsLoaded: true } mw) Owner = mw;
            SetResourceReference(BackgroundProperty, "BgBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
            FontFamily = new FontFamily("Segoe UI"); FontSize = 14;
            Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _root };
            Render(null);
            _ = LoadAsync();
        }

        private async System.Threading.Tasks.Task LoadAsync()
        {
            var d = await SpaceWeather.FetchAsync();
            Dispatcher.Invoke(() => Render(d));
        }

        private TextBlock Muted(string text, double size = 12) { var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap }; t.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); return t; }

        private void Row(string label, string value)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) }); g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var l = Muted(label); Grid.SetColumn(l, 0); var v = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap }; Grid.SetColumn(v, 1);
            g.Children.Add(l); g.Children.Add(v); _root.Children.Add(g);
        }

        private void Render(SpaceWeatherData? d)
        {
            _root.Children.Clear();
            _root.Children.Add(new TextBlock { Text = Loc.T("Meteo spaziale", "Space weather"), FontSize = 22, FontWeight = FontWeights.SemiBold });
            if (d == null) { _root.Children.Add(Muted(Loc.T("Leggo i dati da NOAA SWPC…", "Reading the data from NOAA SWPC…"))); return; }
            var n = Loc.T("non disponibile", "not available"); var inv = System.Globalization.CultureInfo.InvariantCulture;
            _root.Children.Add(new Border { Height = 12 });
            Row(Loc.T("Indice Kp (3 ore)", "Kp index (3 hours)"), d.Kp is { } kp ? kp.ToString("0.0", inv) + (d.KpTime is { } kt ? $"  ({kt:dd/MM HH:mm} UTC)" : "") : n);
            Row(Loc.T("Tempesta geomagnetica (scala G)", "Geomagnetic storm (G scale)"), d.GScale is { } g ? "G" + g : n);
            Row(Loc.T("Brillamenti (scala R)", "Flares (R scale)"), d.RScale is { } r ? "R" + r : n);
            Row(Loc.T("Radiazione solare (scala S)", "Solar radiation (S scale)"), d.SScale is { } s ? "S" + s : n);
            Row(Loc.T("Raggi X (GOES, 0,1-0,8 nm)", "X-rays (GOES, 0.1-0.8 nm)"), d.XrayClass.Length > 0 ? d.XrayClass : n);
            Row(Loc.T("Flusso solare a 10,7 cm", "Solar flux at 10.7 cm"), d.SolarFlux10cm is { } f ? f.ToString("0", inv) + " sfu" : n);
            Row(Loc.T("Vento solare", "Solar wind"), d.WindSpeedKms is { } w ? w + " km/s" : n);
            Row(Loc.T("Campo magnetico (Bt / Bz)", "Magnetic field (Bt / Bz)"), d.Bt is { } bt && d.BzGsm is { } bz ? $"{bt:0} / {bz:0} nT" : n);
            _root.Children.Add(new Border { Height = 8 });
            _root.Children.Add(new TextBlock { Text = Loc.T("Cosa significa", "What it means"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            foreach (var line in SpaceWeather.Meaning(d, Loc.Italian)) _root.Children.Add(new TextBlock { Text = "• " + line, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
            _root.Children.Add(new Border { Height = 10 });
            _root.Children.Add(Muted(Loc.T("Dati: NOAA Space Weather Prediction Center (pubblico dominio), letti ", "Data: NOAA Space Weather Prediction Center (public domain), read ") + d.FetchedUtc.ToString("HH:mm") + " UTC. " +
                Loc.T("Le frasi sono regole pratiche, non una previsione.", "The sentences are rules of thumb, not a forecast."), 11));
        }
    }
}
