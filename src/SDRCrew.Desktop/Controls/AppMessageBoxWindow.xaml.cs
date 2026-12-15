using System.Windows;
using System.Windows.Media;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Controls
{
    public partial class AppMessageBoxWindow : Window
    {
        public MessageBoxResult Result { get; private set; } = MessageBoxResult.None;

        public AppMessageBoxWindow(string text, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            InitializeComponent();
            Title = caption;
            MessageText.Text = text;

            var (glyph, brush) = icon switch
            {
                MessageBoxImage.Error => ("✕", "RedBrush"),
                MessageBoxImage.Warning => ("!", "OrangeBrush"),
                MessageBoxImage.Question => ("?", "AccentBrush"),
                MessageBoxImage.Information => ("i", "AccentBrush"),
                _ => ("", "MutedBrush"),
            };
            IconGlyph.Text = glyph;
            IconBadge.Background = new SolidColorBrush(((SolidColorBrush)FindResource(brush)).Color) { Opacity = 0.18 };
            IconGlyph.Foreground = (Brush)FindResource(brush);
            IconBadge.Visibility = glyph.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            OkButton.Content = Res.Strings.Common_Ok;
            YesButton.Content = Res.Strings.Common_Yes;
            NoButton.Content = Res.Strings.Common_No;
            CancelButton.Content = Res.Strings.Common_Cancel;

            OkButton.Visibility = button is MessageBoxButton.OK or MessageBoxButton.OKCancel ? Visibility.Visible : Visibility.Collapsed;
            CancelButton.Visibility = button is MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel ? Visibility.Visible : Visibility.Collapsed;
            YesButton.Visibility = button is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel ? Visibility.Visible : Visibility.Collapsed;
            NoButton.Visibility = button is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel ? Visibility.Visible : Visibility.Collapsed;

            Loaded += (_, __) => (OkButton.Visibility == Visibility.Visible ? OkButton : YesButton).Focus();
        }

        private void Ok_Click(object sender, RoutedEventArgs e) { Result = MessageBoxResult.OK; Close(); }
        private void Yes_Click(object sender, RoutedEventArgs e) { Result = MessageBoxResult.Yes; Close(); }
        private void No_Click(object sender, RoutedEventArgs e) { Result = MessageBoxResult.No; Close(); }
        private void Cancel_Click(object sender, RoutedEventArgs e) { Result = MessageBoxResult.Cancel; Close(); }
    }
}
