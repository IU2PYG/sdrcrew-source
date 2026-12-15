using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SDRCrew.Web;
using SDRCrew.Web.Services.Sdrplay;

namespace SDRCrew.Desktop.Views.Sdrplay
{
    /// <summary>
    /// Opens when an SDRplay receiver starts and the advisor has something to say: a setting that works against the frequency in use (with the right
    /// value ready to apply), or the question whether the aerial is on the port in use. Whatever the user answers is remembered.
    /// </summary>
    public sealed class SdrplayAdviceWindow : Window
    {
        private readonly SdrplayCheck _check;
        private int _open;

        public static void Install()
        {
            // dev aid: SDRCREW_ADVICE_DEMO=1 shows the window with sample items at startup (no RSP needed), to look at it
            if (Environment.GetEnvironmentVariable("SDRCREW_ADVICE_DEMO") == "1")
                System.Threading.Tasks.Task.Run(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(4000);
                    var demo = new SdrplayCheck("RSPdx", 98_500_000, new Advice[]
                    {
                        new("demo1", false, Loc.T("Notch attivo", "Notch filter is on"), Loc.T("Il filtro notch broadcast (MW/FM) è acceso, ma stai ascoltando la banda FM broadcast (98,5 MHz): taglia proprio il segnale che vuoi sentire. Va spento.", "The broadcast notch is on but you are listening to FM."), new[] { new AdviceAction(Loc.T("Spegni il notch", "Turn the notch off"), () => { }) }, Loc.T("Lascia com'è", "Leave it")),
                        new("demo2", true, Loc.T("Controlla l'antenna", "Check the aerial"), Loc.T("Il ricevitore (RSPdx) ha più prese d'antenna e ora sta usando «Antenna A» per ascoltare la banda FM broadcast (98,5 MHz). L'antenna è collegata proprio a quella presa?", "Is your aerial on that port?"), new[] { new AdviceAction(Loc.T("Uso la presa Antenna B", "I use Antenna B"), () => { }), new AdviceAction(Loc.T("Uso la presa Antenna C", "I use Antenna C"), () => { }) }, Loc.T("Sì, è quella giusta", "Yes, that is the right one")),
                    });
                    SdrplayAdvisor.RaiseDemo(demo);
                });
            SdrplayAdvisor.CheckReady += c =>
            {
                var app = Application.Current; if (app == null) { SdrplayAdvisor.Done(); return; }
                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { new SdrplayAdviceWindow(c) { Owner = app.MainWindow is { IsVisible: true } mw ? mw : null }.Show(); }
                    catch { SdrplayAdvisor.Done(); }
                }));
            };
        }

        private SdrplayAdviceWindow(SdrplayCheck check)
        {
            _check = check;
            Title = Loc.T($"Controllo {check.Model}", $"{check.Model} check");
            Width = 560; SizeToContent = SizeToContent.Height; MaxHeight = 760; MinWidth = 420;
            WindowStartupLocation = Owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true; Topmost = true;
            SetResourceReference(BackgroundProperty, "BgBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
            FontFamily = new FontFamily("Segoe UI"); FontSize = 14;

            var root = new StackPanel { Margin = new Thickness(16) };
            root.Children.Add(new TextBlock
            {
                Text = Loc.T($"Prima di ascoltare ({check.FreqHz / 1e6:0.###} MHz) ti consiglio di controllare {check.Items.Count} {(check.Items.Count == 1 ? "cosa" : "cose")} sul tuo {check.Model}, perché con queste impostazioni potresti sentire poco o niente:",
                             $"Before you listen ({check.FreqHz / 1e6:0.###} MHz) I suggest checking {check.Items.Count} thing{(check.Items.Count == 1 ? "" : "s")} on your {check.Model}, because with these settings you may hear little or nothing:"),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
            });
            _open = check.Items.Count;
            foreach (var a in check.Items) root.Children.Add(Card(a));
            var close = new Button { Content = Loc.T("Chiudi", "Close"), HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 6, 0, 0) };
            close.Click += (_, __) => Close();
            root.Children.Add(close);
            Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root };
            Closed += (_, __) => SdrplayAdvisor.Done();
        }

        private UIElement Card(Advice a)
        {
            var card = new Border { Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 10), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
            card.SetResourceReference(Border.BackgroundProperty, "BgAltBrush"); card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = (a.IsQuestion ? "? " : "! ") + a.Title, FontWeight = FontWeights.SemiBold, FontSize = 15 });
            panel.Children.Add(new TextBlock { Text = a.Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 10) });
            var buttons = new WrapPanel();
            var done = new TextBlock { FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0x4a, 0xde, 0x80)), Visibility = Visibility.Collapsed };

            void Finish(string text)
            {
                buttons.Visibility = Visibility.Collapsed; done.Text = "✓ " + text; done.Visibility = Visibility.Visible;
                if (--_open <= 0) { var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) }; t.Tick += (_, __) => { t.Stop(); Close(); }; t.Start(); }
            }
            Button Make(string label, bool primary, Action onClick)
            {
                var b = new Button { Content = label, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 6) };
                if (primary) b.FontWeight = FontWeights.SemiBold;
                b.Click += (_, __) => onClick();
                return b;
            }
            foreach (var act in a.Actions)
            {
                var act2 = act;
                buttons.Children.Add(Make(act.Label, !a.IsQuestion, () =>
                {
                    try { act2.Apply(); if (act2.ConfirmKey != null) SdrplayAdvisor.Confirm(act2.ConfirmKey); } catch { }
                    Finish(Loc.T("Fatto.", "Done."));
                }));
            }
            buttons.Children.Add(Make(a.KeepLabel, a.IsQuestion, () => { SdrplayAdvisor.Confirm(a.Key); Finish(Loc.T("Va bene, non te lo chiedo più per questa configurazione.", "OK, I will not ask again for this setup.")); }));
            panel.Children.Add(buttons); panel.Children.Add(done);
            card.Child = panel;
            return card;
        }
    }
}
