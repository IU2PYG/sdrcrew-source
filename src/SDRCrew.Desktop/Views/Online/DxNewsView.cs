using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SDRCrew.Web;
using SDRCrew.Web.Services.Online;

namespace SDRCrew.Desktop.Views.Online
{
    // DX and short-wave listening headlines; a click opens the article on their site.
    public sealed class DxNewsView : OnlinePage
    {
        private readonly StackPanel _list = new() { Margin = new Thickness(20, 12, 28, 12) };
        private readonly Dictionary<string, BitmapSource?> _pictures = new();
        private readonly SemaphoreSlim _downloads = new(3);
        private bool _busy;
        private List<NewsItem> _items = new();
        private readonly List<Button> _filters = new();
        private bool? _swl;   // null = everything

        public DxNewsView() : base("DX News", Loc.T("Notizie DX e SWL (in inglese): un clic apre l'articolo sul sito di chi l'ha scritto", "DX and short-wave news: a click opens the article on the publisher's site"), TimeSpan.FromMinutes(30))
        {
            NightLook();
            foreach (var (swl, text) in new (bool?, string)[] { (null, Loc.T("Tutte", "All")), (false, "DX"), (true, "SWL") })
            {
                var button = MakeButton(text, () => { _swl = swl; Draw(); });
                button.Tag = swl;
                _filters.Add(button);
                Tools.Children.Add(button);
            }
            Tools.Children.Add(MakeButton(Loc.T("Aggiorna", "Refresh"), RefreshNow));
            SetBody(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _list });
        }

        protected override async void Refresh()
        {
            if (_busy) return;
            _busy = true;
            StatusText.Text = Loc.T("Leggo le notizie…", "Reading the news…");
            try
            {
                _items = await DxNews.FetchAsync();
                Draw();
                StatusText.Text = Loc.T("Aggiornato alle ", "Updated at ") + DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
            }
            catch (Exception e) { StatusText.Text = Loc.T("Notizie non disponibili: ", "News not available: ") + e.Message; }
            finally { _busy = false; }
        }

        private void Draw()
        {
            foreach (var b in _filters) b.SetResourceReference(StyleProperty, (bool?)b.Tag == _swl ? "PrimaryButton" : "GhostButton");
            _list.Children.Clear();
            foreach (var i in _items) if (_swl == null || i.Swl == _swl) _list.Children.Add(Card(i));
        }

        // one colour after the other, so that a piece of news is told apart from the next
        private static readonly Color[] Colours =
        {
            Color.FromRgb(34, 211, 238), Color.FromRgb(244, 114, 182), Color.FromRgb(251, 191, 36), Color.FromRgb(167, 139, 250),
            Color.FromRgb(52, 211, 153), Color.FromRgb(251, 146, 60), Color.FromRgb(96, 165, 250), Color.FromRgb(251, 113, 133),
        };

        private Border Card(NewsItem i)
        {
            var colour = Colours[_list.Children.Count % Colours.Length];
            SolidColorBrush Tint(byte alpha) => new(Color.FromArgb(alpha, colour.R, colour.G, colour.B));
            var panel = new StackPanel();
            var from = Muted(i.Source + (i.Utc == DateTime.MinValue ? "" : "  ·  " + i.Utc.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture) + " UTC"), 11);
            from.Foreground = Tint(255); from.FontWeight = FontWeights.SemiBold;
            panel.Children.Add(from);
            panel.Children.Add(new TextBlock { Text = i.Title, FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) });
            if (i.Summary.Length > 0) panel.Children.Add(Muted(i.Summary, 13));
            // the article's picture on the left; until it arrives (or if there is none) the name of the source
            var picture = new Image { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var name = Muted(i.Source, 13); name.HorizontalAlignment = HorizontalAlignment.Center; name.VerticalAlignment = VerticalAlignment.Center;
            var holder = new Grid();
            holder.Children.Add(name);
            holder.Children.Add(picture);
            var frame = new Border { Child = holder, Width = 160, Height = 104, Margin = new Thickness(0, 0, 14, 0), CornerRadius = new CornerRadius(10), VerticalAlignment = VerticalAlignment.Top };
            frame.Background = Tint(40);
            // the picture takes the rounded corners of its frame
            picture.Clip = null;
            holder.SizeChanged += (_, e) => holder.Clip = new RectangleGeometry(new Rect(e.NewSize), 10, 10);
            var row = new DockPanel();
            DockPanel.SetDock(frame, Dock.Left);
            row.Children.Add(frame);
            row.Children.Add(panel);
            _ = ShowPictureAsync(picture, name, i.Link);
            var card = new Border { Child = row, Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 12), CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1.2), Cursor = Cursors.Hand,
                BorderBrush = Tint(140), Background = new LinearGradientBrush(Color.FromArgb(70, colour.R, colour.G, colour.B), Color.FromArgb(22, colour.R, colour.G, colour.B), 0) };
            card.MouseLeftButtonUp += (_, __) => OpenLink(i.Link);
            card.MouseEnter += (_, __) => card.BorderBrush = Tint(255);
            card.MouseLeave += (_, __) => card.BorderBrush = Tint(140);
            return card;
        }

        private async Task ShowPictureAsync(Image target, TextBlock placeholder, string link)
        {
            if (!_pictures.TryGetValue(link, out var bitmap))
            {
                await _downloads.WaitAsync();   // a few at a time, not thirty pages at once
                try
                {
                    var bytes = await DxNews.FetchPictureAsync(link);
                    bitmap = bytes == null ? null : await Task.Run(() => Decode(bytes));
                    _pictures[link] = bitmap;
                }
                finally { _downloads.Release(); }
            }
            target.Source = bitmap;
            if (bitmap != null) placeholder.Visibility = Visibility.Collapsed;
        }

        private static BitmapSource? Decode(byte[] bytes)
        {
            try
            {
                var b = new BitmapImage();
                b.BeginInit();
                b.CacheOption = BitmapCacheOption.OnLoad;
                b.DecodePixelWidth = 320;
                b.StreamSource = new MemoryStream(bytes);
                b.EndInit();
                b.Freeze();
                return b;
            }
            catch (Exception) { return null; }   // a format Windows cannot read
        }
    }
}
