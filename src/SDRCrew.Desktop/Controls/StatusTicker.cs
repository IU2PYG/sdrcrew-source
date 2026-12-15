using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>
    /// One line of text that slides from right to left across the space it is given, then starts again with the text asked
    /// from <see cref="Provider"/> at that moment (so the numbers in it are refreshed once per pass, never while being read).
    /// </summary>
    public class StatusTicker : Grid
    {
        private const double PixelsPerSecond = 70;
        private readonly Canvas _canvas = new() { ClipToBounds = true };
        private readonly TextBlock _text = new()
        {
            FontFamily = new FontFamily("Consolas"), FontSize = 16, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap,
        };
        private TimeSpan _last;
        private double _x;
        private bool _running;

        public Func<string>? Provider { get; set; }

        public StatusTicker()
        {
            ClipToBounds = true;
            Children.Add(_canvas);
            _canvas.Children.Add(_text);
            _text.SetResourceReference(TextBlock.ForegroundProperty, "OrangeBrush");
            Loaded += (_, __) => Start();
            Unloaded += (_, __) => Stop();
            SizeChanged += (_, __) => Place();
        }

        private void Start()
        {
            if (_running) return;
            _running = true;
            NewPass();
            _last = TimeSpan.Zero;
            CompositionTarget.Rendering += OnRender;
            _watch ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(500), System.Windows.Threading.DispatcherPriority.Background, (_, __) => CheckForChange(), Dispatcher);
            _watch.Start();
        }

        private System.Windows.Threading.DispatcherTimer? _watch;

        private void Stop()
        {
            if (!_running) return;
            _running = false;
            _watch?.Stop();
            CompositionTarget.Rendering -= OnRender;
        }

        // What the sentence says, without the numbers: counters and frequencies change all the time, a different activity is a different sentence
        private static string Shape(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"[\d.,:]+", "#");

        // Twice a second: if what the program is doing has changed (something started or stopped), show the new sentence right away
        // instead of letting the old one finish its pass.
        private void CheckForChange()
        {
            try
            {
                var now = Provider?.Invoke() ?? "";
                if (Shape(now) != Shape(_text.Text)) NewPass(now);
            }
            catch { }
        }

        private void NewPass(string? text = null)
        {
            try { _text.Text = text ?? Provider?.Invoke() ?? ""; } catch { _text.Text = ""; }
            _text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _x = ActualWidth;
            Place();
        }

        private void Place()
        {
            Canvas.SetLeft(_text, _x);
            Canvas.SetTop(_text, Math.Max(0, (ActualHeight - _text.DesiredSize.Height) / 2));
        }

        private void OnRender(object? sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (_last == TimeSpan.Zero) { _last = now; return; }
            var dt = (now - _last).TotalSeconds;
            _last = now;
            if (dt <= 0 || dt > 0.5) return;
            _x -= PixelsPerSecond * dt;
            if (_x + _text.DesiredSize.Width < 0) NewPass(); else Place();
        }
    }
}
