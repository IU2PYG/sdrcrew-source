using System;
using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Controls
{
    // 16-band segmented spectrum analyser (log-spaced) for one channel of a PcmAudioPlayer.
    public class SpectrumBars : FrameworkElement
    {
        private const int Bands = 16;
        private const int FftSize = 512;
        // dBFS per band: a full-scale sine reads 0 dB, typical programme material sits around -40..-20 dB in its loud bands
        private const double DbFloor = -90, DbCeil = 3;

        private static readonly Brush Track = Freeze(new SolidColorBrush(Color.FromRgb(0x08, 0x08, 0x0a)));
        private static readonly Brush Green = Freeze(new SolidColorBrush(Color.FromRgb(0x3f, 0xcf, 0x6f)));
        private static readonly Brush Yellow = Freeze(new SolidColorBrush(Color.FromRgb(0xff, 0xd2, 0x3f)));
        private static readonly Brush Red = Freeze(new SolidColorBrush(Color.FromRgb(0xff, 0x4d, 0x3f)));
        private static readonly Brush Mask = Freeze(new SolidColorBrush(Color.FromArgb(0x8c, 0, 0, 0)));
        private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x9a, 0x98, 0x8f)));
        private static readonly (int Index, string Text)[] Labels = { (0, "60Hz"), (4, "250Hz"), (8, "1kHz"), (12, "4kHz"), (15, "16kHz") };

        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public static readonly DependencyProperty PlayerProperty = DependencyProperty.Register(
            nameof(Player), typeof(PcmAudioPlayer), typeof(SpectrumBars), new FrameworkPropertyMetadata(null));
        public static readonly DependencyProperty ChannelProperty = DependencyProperty.Register(
            nameof(Channel), typeof(int), typeof(SpectrumBars), new FrameworkPropertyMetadata(0));

        public PcmAudioPlayer? Player { get => (PcmAudioPlayer?)GetValue(PlayerProperty); set => SetValue(PlayerProperty, value); }
        public int Channel { get => (int)GetValue(ChannelProperty); set => SetValue(ChannelProperty, value); }

        private readonly DispatcherTimer _timer;
        private readonly float[] _samples = new float[FftSize];
        private readonly Complex[] _fft = new Complex[FftSize];
        private readonly double[] _window = new double[FftSize];
        private readonly double[] _levels = new double[Bands];

        public SpectrumBars()
        {
            SnapsToDevicePixels = true;
            for (var i = 0; i < FftSize; i++) _window[i] = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (FftSize - 1)));
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, __) => Step(), Dispatcher);
            Loaded += (_, __) => _timer.Start();
            Unloaded += (_, __) => _timer.Stop();
        }

        private void Step()
        {
            var player = Player;
            if (player != null && player.State == NAudio.Wave.PlaybackState.Playing)
            {
                player.CopyRecentChannel(Channel, _samples);
                for (var i = 0; i < FftSize; i++) _fft[i] = new Complex(_samples[i] * _window[i], 0);
                Fft.Forward(_fft);
                var bins = FftSize / 2;
                for (var b = 0; b < Bands; b++)
                {
                    var b0 = Math.Max(1, (int)Math.Floor(Math.Pow(bins, b / (double)Bands)));
                    var b1 = Math.Max(b0 + 1, (int)Math.Floor(Math.Pow(bins, (b + 1) / (double)Bands)));
                    // band level = RMS of its bins (the peak of a wide treble band is mostly noise and pinned the bars)
                    double sumSq = 0; var count = 0;
                    for (var k = b0; k < Math.Min(b1, bins); k++) { var m = _fft[k].Magnitude; sumSq += m * m; count++; }
                    var rms = count > 0 ? Math.Sqrt(sumSq / count) : 0;
                    var db = 20 * Math.Log10(rms / (FftSize / 4.0) + 1e-9);
                    var target = Math.Clamp((db - DbFloor) / (DbCeil - DbFloor), 0, 1);
                    _levels[b] = target > _levels[b] ? _levels[b] * 0.35 + target * 0.65 : _levels[b] * 0.8 + target * 0.2;
                }
            }
            else
            {
                for (var b = 0; b < Bands; b++) _levels[b] *= 0.85;
            }
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth;
            var h = ActualHeight;
            const double labelH = 14;
            var trackH = h - labelH;
            if (w < 40 || trackH < 20) return;

            var colW = w / Bands;
            var barW = Math.Min(24, colW - 4);
            for (var b = 0; b < Bands; b++)
            {
                var x = b * colW + (colW - barW) / 2;
                dc.DrawRoundedRectangle(Track, null, new Rect(x, 0, barW, trackH), 2, 2);

                var fillH = Math.Max(3, _levels[b] * trackH);
                var top = trackH - fillH;
                Segment(dc, Green, x, barW, trackH, top, 0, 0.55);
                Segment(dc, Yellow, x, barW, trackH, top, 0.55, 0.80);
                Segment(dc, Red, x, barW, trackH, top, 0.80, 1.0);
                for (var y = trackH - 9; y > top; y -= 9) dc.DrawRectangle(Mask, null, new Rect(x, y, barW, 1.5));

                foreach (var (index, text) in Labels)
                {
                    if (index != b) continue;
                    var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        new Typeface(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                        8, LabelBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                    dc.DrawText(ft, new Point(Math.Clamp(x + barW / 2 - ft.Width / 2, 0, w - ft.Width), trackH + 2));
                }
            }
        }

        // Draws the part of a colour band (fractions of the track height, from the bottom) that lies below the fill top.
        private static void Segment(DrawingContext dc, Brush brush, double x, double barW, double trackH, double fillTop, double fromFrac, double toFrac)
        {
            var segBottom = trackH - fromFrac * trackH;
            var segTop = Math.Max(trackH - toFrac * trackH, fillTop);
            if (segTop >= segBottom) return;
            dc.DrawRectangle(brush, null, new Rect(x, segTop, barW, segBottom - segTop));
        }
    }
}
