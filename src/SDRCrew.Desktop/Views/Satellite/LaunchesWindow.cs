using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SDRCrew.Web;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Satellite
{
    // Next launches from the Launch Library 2 (The Space Devs). Times are shown in the PC's local time.
    public sealed class LaunchesWindow : Window
    {
        private readonly StackPanel _root = new() { Margin = new Thickness(20) };

        public LaunchesWindow()
        {
            Title = Loc.T("Prossimi lanci", "Next launches");
            Width = 640; MinWidth = 460; MaxHeight = 760; SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            if (Application.Current.MainWindow is { IsLoaded: true } mw) Owner = mw;
            SetResourceReference(BackgroundProperty, "BgBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
            FontFamily = new FontFamily("Segoe UI"); FontSize = 14;
            Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _root };
            Render(null, true);
            _ = LoadAsync();
        }

        private async System.Threading.Tasks.Task LoadAsync()
        {
            var l = await LaunchSchedule.FetchAsync();
            Dispatcher.Invoke(() => Render(l, false));
        }

        private TextBlock Muted(string text, double size = 12) { var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap }; t.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); return t; }

        private void Render(System.Collections.Generic.List<LaunchInfo>? list, bool loading)
        {
            _root.Children.Clear();
            _root.Children.Add(new TextBlock { Text = Loc.T("Prossimi lanci", "Next launches"), FontSize = 22, FontWeight = FontWeights.SemiBold });
            _root.Children.Add(new Border { Height = 10 });
            if (loading) _root.Children.Add(Muted(Loc.T("Leggo il calendario dei lanci…", "Reading the launch schedule…")));
            else if (list == null || list.Count == 0) _root.Children.Add(Muted(Loc.T("Calendario non raggiungibile (il servizio gratuito ha un limite di richieste: riprova tra qualche minuto).", "Schedule not reachable (the free service limits the number of requests: try again in a few minutes).")));
            else foreach (var l in list)
            {
                var when = l.NetUtc.ToLocalTime().ToString("ddd dd/MM HH:mm", Loc.Italian ? new System.Globalization.CultureInfo("it-IT") : new System.Globalization.CultureInfo("en-GB"));
                _root.Children.Add(new TextBlock { Text = $"{when}  ·  {l.Name}", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                var sub = string.Join(" · ", new[] { l.Provider, l.Location, l.Status }.Where(s => s.Length > 0));
                if (sub.Length > 0) _root.Children.Add(Muted(sub));
                _root.Children.Add(new Border { Height = 8 });
            }
            _root.Children.Add(Muted(Loc.T("Dati: Launch Library 2, The Space Devs (thespacedevs.com). Gli orari sono del tuo PC e possono cambiare.", "Data: Launch Library 2, The Space Devs (thespacedevs.com). Times are your PC's local time and may change."), 11));
        }
    }
}
