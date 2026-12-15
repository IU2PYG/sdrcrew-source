using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;

namespace SDRCrew.Desktop.Controls
{
    // Analogue-style VU meter for one channel (0 = left, 1 = right) of a PcmAudioPlayer, drawn in the same
    // 200x150 design space as the web Hi-Fi tab. The needle shows the RMS level in dBFS (0 VU = -18 dBFS);
    // the PEAK lamp lights when a sample gets within 0.5 dB of full scale.
    public class VuMeter : FrameworkElement
    {
        private const double RestAngle = -60;

        private static readonly Brush Face = Freeze(new SolidColorBrush(Color.FromRgb(0xf4, 0xe7, 0xc4)));
        private static readonly Brush Ink = Freeze(new SolidColorBrush(Color.FromRgb(0x3a, 0x2f, 0x18)));
        private static readonly Brush RedInk = Freeze(new SolidColorBrush(Color.FromRgb(0x8a, 0x2b, 0x1f)));
        private static readonly Pen InkPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x2a, 0x24, 0x18)), 1.5));
        private static readonly Pen RedZone = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xc0, 0x39, 0x2b)), 6));
        private static readonly Pen NeedlePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x8a, 0x1f, 0x1f)), 2.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        private static readonly Brush Hub = Freeze(new SolidColorBrush(Color.FromRgb(0x3a, 0x3a, 0x3c)));
        private static readonly Brush HubCap = Freeze(new SolidColorBrush(Color.FromRgb(0x8a, 0x8a, 0x8e)));
        private static readonly Pen HubRing = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11)), 1));
        private static readonly Pen Bezel1 = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x58, 0x59, 0x5d)), 2));
        private static readonly Pen Bezel2 = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x05, 0x05, 0x05)), 2));
        private static readonly Brush PeakOn = Freeze(new SolidColorBrush(Color.FromRgb(0xff, 0x4d, 0x3f)));
        private static readonly Brush PeakOff = Freeze(new SolidColorBrush(Color.FromRgb(0x3a, 0x14, 0x14)));
        private static readonly Brush Glass = Freeze(new LinearGradientBrush(
            Color.FromArgb(0x38, 0xff, 0xff, 0xff), Color.FromArgb(0x00, 0xff, 0xff, 0xff), 90));

        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public static readonly DependencyProperty PlayerProperty = DependencyProperty.Register(
            nameof(Player), typeof(PcmAudioPlayer), typeof(VuMeter), new FrameworkPropertyMetadata(null));
        public static readonly DependencyProperty ChannelProperty = DependencyProperty.Register(
            nameof(Channel), typeof(int), typeof(VuMeter), new FrameworkPropertyMetadata(0));

        public PcmAudioPlayer? Player { get => (PcmAudioPlayer?)GetValue(PlayerProperty); set => SetValue(PlayerProperty, value); }
        public int Channel { get => (int)GetValue(ChannelProperty); set => SetValue(ChannelProperty, value); }

        // true for ~1.2 s after a sample reached (almost) full scale
        public bool Clipping => DateTime.UtcNow < _peakUntil;

        private readonly DispatcherTimer _timer;
        private readonly float[] _samples = new float[1024];
        private double _angle = RestAngle;
        private DateTime _peakUntil;

        public VuMeter()
        {
            Width = 200;
            Height = 168;
            SnapsToDevicePixels = true;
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
                double sum = 0;
                float peak = 0;
                foreach (var v in _samples) { sum += v * v; var a = Math.Abs(v); if (a > peak) peak = a; }
                var rms = Math.Sqrt(sum / _samples.Length);
                // dBFS of the RMS: -48 dB rests, -18 dB reads 0 VU (top tick), -6 dB is the end of the red zone
                var db = 20 * Math.Log10(rms + 1e-9);
                var target = db <= -18 ? Math.Max(RestAngle, (db + 18) * 2) : Math.Min(45, (db + 18) * 3.75);
                _angle += (target - _angle) * 0.3;
                if (peak >= 0.95f) _peakUntil = DateTime.UtcNow.AddMilliseconds(1200);
            }
            else
            {
                _angle += (RestAngle - _angle) * 0.12;
            }
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Face, null, new Rect(0, 0, 200, 168));

            // scale arc + red zone
            dc.DrawGeometry(null, InkPen, Arc(17, 101, 180, 94));
            dc.DrawGeometry(null, RedZone, Arc(153, 65, 180, 94));

            // ticks: (x1,y1,x2,y2,width,red?)
            void Tick(double x1, double y1, double x2, double y2, double w, bool red = false) =>
                dc.DrawLine(new Pen(red ? RedInk : Ink, w), new Point(x1, y1), new Point(x2, y2));
            Tick(20, 94, 39, 105, 2); Tick(35, 75, 51, 91, 1.5); Tick(54, 60, 65, 79, 2); Tick(76, 51, 82, 72, 1.5);
            Tick(100, 48, 100, 70, 2); Tick(124, 51, 118, 72, 1.5); Tick(146, 60, 135, 79, 1.5); Tick(165, 75, 150, 91, 2, true);

            Label(dc, "-20", 6, 112, 9, Ink); Label(dc, "-10", 42, 62, 9, Ink); Label(dc, "-5", 68, 42, 9, Ink);
            Label(dc, "0", 94, 34, 9, Ink); Label(dc, "+3", 165, 60, 9, RedInk, true); Label(dc, "VU", 89, 128, 11, Ink, true, 2);

            // needle
            var rad = _angle * Math.PI / 180;
            var hub = new Point(100, 140);
            dc.DrawLine(NeedlePen, hub, new Point(100 + 80 * Math.Sin(rad), 140 - 80 * Math.Cos(rad)));
            dc.DrawLine(NeedlePen, hub, new Point(100 - 14.4 * Math.Sin(rad), 140 + 14.4 * Math.Cos(rad)));
            dc.DrawEllipse(Hub, HubRing, hub, 6, 6);
            dc.DrawEllipse(HubCap, null, hub, 2.5, 2.5);

            // PEAK lamp
            Label(dc, "PEAK", 143, 155, 8, Ink, true, 1);
            dc.DrawEllipse(Clipping ? PeakOn : PeakOff, null, new Point(184, 160), 4, 4);

            // glass + window frame
            dc.DrawRectangle(Glass, null, new Rect(0, 0, 200, 60));
            dc.DrawRectangle(null, Bezel1, new Rect(1, 1, 198, 166));
            dc.DrawRectangle(null, Bezel2, new Rect(3, 3, 194, 162));
        }

        private static Geometry Arc(double x1, double y1, double x2, double y2)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(x1, y1), false, false);
                c.ArcTo(new Point(x2, y2), new Size(92, 92), 0, false, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            return g;
        }

        private void Label(DrawingContext dc, string text, double x, double baselineY, double size, Brush brush, bool bold = false, double spacing = 0)
        {
            var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
                size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft, new Point(x, baselineY - size * 0.95));
        }
    }
}
