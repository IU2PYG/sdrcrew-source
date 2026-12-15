using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;

namespace SDRCrew.Desktop.Views.Credits
{
    // The Credits tab: who made SDRCrew and tested it, then every program, library and data source it relies on, each with its
    // purpose, licence and web site (click to open). Built in code, from CreditsData.
    public sealed class CreditsView : UserControl
    {
        public CreditsView()
        {
            SetResourceReference(BackgroundProperty, "BgBrush");
            SetResourceReference(ForegroundProperty, "TextBrush");
            FontFamily = new FontFamily("Segoe UI"); FontSize = 14;

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var bar = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(20, 10, 20, 10) };
            bar.SetResourceReference(Border.BackgroundProperty, "BgAltBrush");
            bar.SetResourceReference(Border.BorderBrushProperty, "BorderBrush2");
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(new SdrLogo { Width = 34, Height = 34, Margin = new Thickness(0, 0, 12, 0) });
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(new TextBlock { Text = "Credits", FontSize = 17, FontWeight = FontWeights.SemiBold });
            titles.Children.Add(Muted(Loc.T("Chi ha fatto SDRCrew e il lavoro degli altri su cui si appoggia", "Who made SDRCrew, and the work of others it stands on")));
            head.Children.Add(titles);
            bar.Child = head;
            Grid.SetRow(bar, 0);
            root.Children.Add(bar);

            var page = new StackPanel { Margin = new Thickness(24, 20, 24, 28), MaxWidth = 880, HorizontalAlignment = HorizontalAlignment.Left };

            // --- the people ---
            var people = Card();
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new SdrLogo { Width = 96, Height = 96, Margin = new Thickness(0, 0, 20, 0), VerticalAlignment = VerticalAlignment.Top });
            var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 640 };
            var name = new TextBlock { FontSize = 26, FontWeight = FontWeights.Bold };
            name.Inlines.Add(new Run("SDRCrew "));
            var ver = new Run(AppInfo.Version.Length > 0 ? "v" + AppInfo.Version : "");
            ver.SetResourceReference(TextElement.ForegroundProperty, "OrangeBrush");
            name.Inlines.Add(ver);
            who.Children.Add(name);
            var table = PeopleGrid.Build((Brush)Application.Current.FindResource("MutedBrush"), (Brush)Application.Current.FindResource("TextBrush"));
            table.Margin = new Thickness(0, 10, 0, 0);
            who.Children.Add(table);
            who.Children.Add(new TextBlock { Text = AppInfo.Thanks, FontStyle = FontStyles.Italic, TextWrapping = TextWrapping.Wrap, LineHeight = 21, Margin = new Thickness(0, 12, 0, 0) });
            row.Children.Add(who);
            people.Child = row;
            page.Children.Add(people);

            // --- the software ---
            var intro = Card();
            var introText = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, LineHeight = 21,
                Text = Loc.T("SDRCrew non esisterebbe senza il lavoro di tante persone che hanno scritto e condiviso i loro programmi. Qui sotto trovi tutto ciò che usa, con il nome, a cosa serve, la licenza e il sito dove trovarlo (clic sull'indirizzo per aprirlo). Ogni programma resta dei suoi autori e con la sua licenza: grazie a tutti.",
                             "SDRCrew would not exist without the work of the many people who wrote and shared their programs. Below is everything it uses, with the name, what it is for, the licence and the web site (click the address to open it). Each program stays with its authors and under its own licence: thank you all."),
            };
            intro.Child = introText;
            page.Children.Add(intro);

            foreach (var g in CreditsData.Groups)
            {
                var card = Card();
                var list = new StackPanel();
                list.Children.Add(new TextBlock { Text = g.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
                foreach (var it in g.Items) list.Children.Add(ItemRow(it));
                card.Child = list;
                page.Children.Add(card);
            }

            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = page };
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);
            Content = root;
        }

        private static Border Card()
        {
            var b = new Border { Margin = new Thickness(0, 0, 0, 14) };
            if (Application.Current.TryFindResource("Card") is Style s) b.Style = s;
            return b;
        }

        private static TextBlock Muted(string text)
        {
            var t = new TextBlock { Text = text, FontSize = 12 };
            t.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            return t;
        }

        private static UIElement Person(string label, string value, Thickness margin)
        {
            // label on the left, value(s) on the right: several lines when there are several people
            var g = new Grid { Margin = margin };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var l = new TextBlock { Text = label + ": ", FontSize = 15, VerticalAlignment = VerticalAlignment.Top };
            l.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            var v = new TextBlock { Text = value, FontSize = 15, FontWeight = FontWeights.SemiBold, LineHeight = 22, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
            Grid.SetColumn(v, 1);
            g.Children.Add(l); g.Children.Add(v);
            return g;
        }

        private static UIElement ItemRow(CreditItem it)
        {
            var p = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            var head = new TextBlock { TextWrapping = TextWrapping.Wrap };
            head.Inlines.Add(new Run(it.Name) { FontWeight = FontWeights.SemiBold });
            if (it.Licence.Length > 0)
            {
                var lic = new Run("   " + it.Licence);
                lic.SetResourceReference(TextElement.ForegroundProperty, "OrangeBrush");
                head.Inlines.Add(lic);
            }
            p.Children.Add(head);
            var role = Muted(it.Role); role.FontSize = 13; role.TextWrapping = TextWrapping.Wrap;
            p.Children.Add(role);

            var link = new TextBlock { FontSize = 13 };
            var h = new Hyperlink(new Run(it.Url)) { NavigateUri = new Uri(it.Url) };
            h.RequestNavigate += (_, e) => { try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { } e.Handled = true; };
            link.Inlines.Add(h);
            p.Children.Add(link);
            return p;
        }
    }
}
