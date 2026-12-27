using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace SDRCrew.Desktop.Views.Online
{
    // What the four pages of the "Other" group share (all built in code): the title bar, the status line, the dark table and a
    // refresh timer that runs only while the page is on screen.
    public abstract class OnlinePage : UserControl
    {
        protected readonly Grid Root = new();
        protected readonly StackPanel Tools = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        protected readonly TextBlock StatusText = new() { Margin = new Thickness(20, 6, 20, 8), FontSize = 12, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _title = new() { FontSize = 17, FontWeight = FontWeights.SemiBold };
        private readonly Border _underline = new() { Height = 3, Width = 56, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 1, 0, 2), Visibility = Visibility.Collapsed };
        private DateTime _lastRefresh = DateTime.MinValue;

        protected OnlinePage(string title, string subtitle, TimeSpan refreshEvery)
        {
            SetResourceReference(BackgroundProperty, "BgBrush");
            SetResourceReference(ForegroundProperty, "TextBrush");
            FontFamily = new FontFamily("Segoe UI"); FontSize = 14;
            Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var bar = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(20, 10, 20, 10) };
            bar.SetResourceReference(Border.BackgroundProperty, "BgAltBrush");
            bar.SetResourceReference(Border.BorderBrushProperty, "BorderBrush2");
            var head = new DockPanel();
            DockPanel.SetDock(Tools, Dock.Right);
            head.Children.Add(Tools);
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            _title.Text = title;
            titles.Children.Add(_title);
            titles.Children.Add(_underline);
            titles.Children.Add(Muted(subtitle));
            head.Children.Add(titles);
            bar.Child = head;
            Root.Children.Add(bar);
            StatusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            Grid.SetRow(StatusText, 2);
            Root.Children.Add(StatusText);
            Content = Root;

            var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(5) };
            timer.Tick += (_, __) => { if (DateTime.UtcNow - _lastRefresh >= refreshEvery) RefreshNow(); };
            IsVisibleChanged += (_, e) =>
            {
                if ((bool)e.NewValue) { timer.Start(); if (DateTime.UtcNow - _lastRefresh >= refreshEvery) RefreshNow(); }
                else timer.Stop();
            };
        }

        // the night-blue look with soft corners (NightLook.xaml), whatever the theme of the program
        protected void NightLook()
        {
            Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(new Uri("/SDRCrew;component/Views/Online/NightLook.xaml", UriKind.Relative)));
            Background = new LinearGradientBrush(Color.FromRgb(9, 11, 36), Color.FromRgb(24, 12, 58), 65);
            Foreground = (Brush)Resources["TextBrush"];
            _title.FontSize = 22;
            _underline.Background = new LinearGradientBrush(Color.FromRgb(103, 232, 249), Color.FromRgb(244, 114, 182), 0);
            _underline.Visibility = Visibility.Visible;
        }

        protected void RefreshNow() { _lastRefresh = DateTime.UtcNow; Refresh(); }

        protected virtual void Refresh() { }

        protected void SetBody(UIElement body) { Grid.SetRow(body, 1); Root.Children.Add(body); }

        protected static TextBlock Muted(string text, double size = 12)
        {
            var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
            t.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            return t;
        }

        protected static Button MakeButton(string text, Action click, bool primary = false)
        {
            var b = new Button { Content = text, Margin = new Thickness(8, 0, 0, 0) };
            b.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "GhostButton");
            b.Click += (_, __) => click();
            return b;
        }

        protected static DataGrid MakeTable()
        {
            var g = new DataGrid
            {
                AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false, CanUserResizeRows = false,
                HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.None,
                SelectionMode = DataGridSelectionMode.Single, Background = Brushes.Transparent, RowBackground = Brushes.Transparent,
                BorderThickness = new Thickness(0), Margin = new Thickness(12, 8, 12, 0), RowHeight = 28,
            };
            g.SetResourceReference(DataGrid.ColumnHeaderStyleProperty, "DgColumnHeader");
            g.SetResourceReference(DataGrid.RowStyleProperty, "DgRow");
            g.SetResourceReference(DataGrid.CellStyleProperty, "DgCell");
            return g;
        }

        protected static void Column(DataGrid g, string header, string path, double width, string? format = null)
        {
            var binding = new Binding(path);
            if (format != null) { binding.StringFormat = format; binding.ConverterCulture = System.Globalization.CultureInfo.InvariantCulture; }
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(path)));
            g.Columns.Add(new DataGridTextColumn
            {
                Header = header, Binding = binding, ElementStyle = style,
                Width = width > 0 ? new DataGridLength(width) : new DataGridLength(1, DataGridLengthUnitType.Star),
            });
        }

        protected static void OpenLink(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }
    }
}
