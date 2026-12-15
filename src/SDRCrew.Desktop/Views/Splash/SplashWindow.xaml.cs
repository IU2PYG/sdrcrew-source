using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SDRCrew.Desktop.Infrastructure;

namespace SDRCrew.Desktop.Views.Splash
{
    // The window shown while the program starts: logo, name and version, author, alpha tester and the thank-you line.
    // It stays at least MinShow so the text can be read, even when the program is ready sooner; a click closes it at once.
    public partial class SplashWindow : Window
    {
        public static readonly TimeSpan MinShow = TimeSpan.FromSeconds(3.5);
        private readonly DateTime _shownAt = DateTime.UtcNow;

        public SplashWindow()
        {
            InitializeComponent();
            VersionText.Text = AppInfo.Version.Length > 0 ? "v" + AppInfo.Version : "";
            PeopleHost.Content = Controls.PeopleGrid.Build(new SolidColorBrush(Color.FromRgb(0x8F, 0xA5, 0xBF)), new SolidColorBrush(Color.FromRgb(0xF2, 0xF6, 0xFB)));
            ThanksText.Text = AppInfo.Thanks;

            // dev aid: SDRCREW_SPLASHSHOT=<file.png> saves a picture of the splash screen once it is up
            if (Environment.GetEnvironmentVariable("SDRCREW_SPLASHSHOT") is { Length: > 0 } shot)
                ContentRendered += (_, __) =>
                {
                    try
                    {
                        var card = (FrameworkElement)Content;   // the outer grid: card plus the margin that holds its shadow
                        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(card.ActualWidth), (int)Math.Ceiling(card.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                        var dv = new DrawingVisual();
                        using (var dc = dv.RenderOpen())   // on a neutral backdrop, as the splash appears over the desktop
                        {
                            var rect = new Rect(0, 0, card.ActualWidth, card.ActualHeight);
                            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2B, 0x33, 0x40)), null, rect);
                            dc.DrawRectangle(new VisualBrush(card), null, rect);
                        }
                        rtb.Render(dv);
                        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                        using var f = System.IO.File.Create(shot); enc.Save(f);
                    }
                    catch { }
                };
        }

        private void Window_Click(object sender, MouseButtonEventArgs e) => Close();

        /// <summary>Waits until the splash has been up for MinShow, then fades out and closes it.</summary>
        public async Task CloseWhenReadyAsync()
        {
            var left = MinShow - (DateTime.UtcNow - _shownAt);
            if (left > TimeSpan.Zero) await Task.Delay(left);
            if (!IsLoaded) return;
            var done = new TaskCompletionSource();
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(350));
            fade.Completed += (_, __) => done.TrySetResult();
            BeginAnimation(OpacityProperty, fade);
            await Task.WhenAny(done.Task, Task.Delay(600));
            Close();
        }
    }
}
