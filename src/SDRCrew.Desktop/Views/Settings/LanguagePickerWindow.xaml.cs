using System.Windows;
using System.Windows.Controls;
using SDRCrew.Desktop.Infrastructure;

namespace SDRCrew.Desktop.Views.Settings
{
    // First-run-only language picker (see LanguageSettings.HasChosen()) - shown before MainWindow
    // exists, so it can't reuse SettingsDialog's ownership chain and just closes itself once a
    // choice is saved. App.OnStartup awaits it via ShowDialog() before applying the culture.
    // One button per entry of AppLanguages.All.
    public partial class LanguagePickerWindow : Window
    {
        public LanguagePickerWindow()
        {
            InitializeComponent();
            foreach (var lang in AppLanguages.All)
            {
                var code = lang.Code;
                var button = new Button
                {
                    Style = (Style)FindResource("GhostButton"),
                    Padding = new Thickness(24, 16, 24, 16),
                    Margin = new Thickness(6),
                    MinWidth = 130,
                    Content = new StackPanel
                    {
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Children =
                        {
                            new Viewbox { Width = 42, Height = 28, Margin = new Thickness(0, 0, 0, 8), Child = AppLanguages.Flag(code) },
                            new TextBlock { Text = lang.NativeName, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center },
                        },
                    },
                };
                button.Click += (_, _) => Choose(code);
                LangPanel.Children.Add(button);
            }
        }

        private void Choose(string language)
        {
            LanguageSettings.Save(language);
            Close();
        }
    }
}
