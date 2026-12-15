using System;
using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Controls
{
    // Live view of what a PcmAudioPlayer is playing: waveform on top, FFT spectrum bars below, a peak level
    // bar at the bottom. Redraws itself ~30 times a second while it has a player.
    public class AudioScope : FrameworkElement
    {
        private const int FftSize = 1024;
        private const int BarCount = 96;
        private const double DbFloor = -90, DbCeil = -15;

        private static readonly Brush Back = Freeze(new SolidColorBrush(Color.FromRgb(0x00, 0x00, 0x00)));
        private static readonly Brush Muted = Freeze(new SolidColorBrush(Color.FromRgb(0x84, 0x94, 0xac)));
        private static readonly Pen Grid = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x16, 0x20, 0x30)), 1));
        private static readonly Pen WavePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x22, 0xd3, 0xee)), 1.5) { LineJoin = PenLineJoin.Round });

        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public static readonly DependencyProperty PlayerProperty = DependencyProperty.Register(
            nameof(Player), typeof(PcmAudioPlayer), typeof(AudioScope),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public PcmAudioPlayer? Player { get => (PcmAudioPlayer?)GetValue(PlayerProperty); set => SetValue(PlayerProperty, value); }

        private readonly DispatcherTimer _timer;
        private readonly float[] _samples = new float[FftSize];
        private readonly Complex[] _fft = new Complex[FftSize];
        private readonly double[] _window = new double[FftSize];
        private readonly double[] _bars = new double[BarCount];
        private float _peakHold;
        private DateTime _peakHoldAt;

        public AudioScope()
        {
            ClipToBounds = true;
            for (var i = 0; i < FftSize; i++) _window[i] = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (FftSize - 1)));
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, __) => InvalidateVisual(), Dispatcher);
            Loaded += (_, __) => _timer.Start();
            Unloaded += (_, __) => _timer.Stop();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth;
            var h = ActualHeight;
            dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));
            if (w < 80 || h < 80) return;

            var player = Player;
            const double meterH = 22;
            var waveH = (h - meterH) * 0.42;
            var specTop = waveH + 6;
            var specH = h - meterH - specTop - 16;

            // ---- waveform ----
            dc.DrawLine(Grid, new Point(0, waveH / 2), new Point(w, waveH / 2));
            if (player == null)
            {
                Text(dc, Res.Strings.Common_NoAudioPlaying, 14, 12, 13, Muted);
                return;
            }

            player.CopyRecent(_samples);

            var wave = new StreamGeometry();
            using (var ctx = wave.Open())
            {
                const int points = 512;
                var step = _samples.Length / (double)points;
                for (var i = 0; i < points; i++)
                {
                    var s = _samples[(int)(i * step)];
                    var pt = new Point(i / (double)(points - 1) * w, waveH / 2 - Math.Clamp(s, -1f, 1f) * waveH / 2 * 0.95);
                    if (i == 0) ctx.BeginFigure(pt, false, false); else ctx.LineTo(pt, true, true);
                }
            }
            wave.Freeze();
            dc.DrawGeometry(null, WavePen, wave);

            // ---- spectrum ----
            for (var i = 0; i < FftSize; i++) _fft[i] = new Complex(_samples[i] * _window[i], 0);
            Fft.Forward(_fft);

            var binsPerBar = (FftSize / 2) / (double)BarCount;
            for (var b = 0; b < BarCount; b++)
            {
                double max = 0;
                var from = (int)(b * binsPerBar);
                var to = Math.Max(from + 1, (int)((b + 1) * binsPerBar));
                for (var k = from; k < to; k++) max = Math.Max(max, _fft[k].Magnitude);
                var db = 20 * Math.Log10(max / (FftSize / 4.0) + 1e-9);
                var target = Math.Clamp((db - DbFloor) / (DbCeil - DbFloor), 0, 1);
                _bars[b] = target > _bars[b] ? target : _bars[b] * 0.82 + target * 0.18; // fast attack, slow decay
            }

            var barW = w / BarCount;
            var fill = new LinearGradientBrush(Color.FromRgb(0x22, 0xd3, 0xee), Color.FromRgb(0x3b, 0x9e, 0xff), 90);
            fill.Freeze();
            for (var b = 0; b < BarCount; b++)
            {
                var bh = _bars[b] * specH;
                if (bh < 1) continue;
                dc.DrawRectangle(fill, null, new Rect(b * barW + 1, specTop + specH - bh, Math.Max(barW - 2, 1), bh));
            }
            var nyquist = player.SampleRate / 2.0;
            for (var i = 0; i <= 4; i++)
            {
                var hz = nyquist * i / 4;
                var label = hz >= 1000 ? (hz / 1000).ToString("0.#", CultureInfo.InvariantCulture) + " kHz" : hz.ToString("0", CultureInfo.InvariantCulture) + " Hz";
                var x = Math.Clamp(w * i / 4 - (i == 4 ? 44 : i == 0 ? 0 : 20), 0, w - 50);
                Text(dc, label, x, specTop + specH + 2, 10, Muted);
            }

            // ---- level meter ----
            var peak = player.Peak;
            if (peak >= _peakHold || (DateTime.UtcNow - _peakHoldAt).TotalMilliseconds > 900) { _peakHold = peak; _peakHoldAt = DateTime.UtcNow; }
            var meterY = h - meterH + 4;
            dc.DrawRectangle(Freeze(new SolidColorBrush(Color.FromRgb(0x0c, 0x14, 0x20))), null, new Rect(0, meterY, w, 10));
            var level = new SolidColorBrush(peak > 0.9 ? Color.FromRgb(0xef, 0x44, 0x44) : peak > 0.6 ? Color.FromRgb(0xf5, 0xa6, 0x23) : Color.FromRgb(0x2e, 0xcc, 0x71));
            dc.DrawRectangle(level, null, new Rect(0, meterY, Math.Min(peak, 1) * w, 10));
            dc.DrawRectangle(Muted, null, new Rect(Math.Min(_peakHold, 1) * w - 1, meterY, 2, 10));
        }

        private void Text(DrawingContext dc, string s, double x, double y, double size, Brush brush)
        {
            var ft = new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft, new Point(x, y));
        }
    }
}
