using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>
    /// Spectrum and waterfall of an audio signal (0 Hz to <see cref="MaxHz"/>): the top part is the spectrum of the latest block, the bottom part the waterfall scrolling down.
    /// The colour scale follows the noise floor by itself (a slow low-percentile estimate), so a weak signal in a quiet input and a strong one in a loud input both show.
    /// </summary>
    public class AudioWaterfall : FrameworkElement
    {
        private const int Rows = 180;
        private WriteableBitmap? _bmp;
        private byte[] _pix = Array.Empty<byte>();
        private double[] _line = Array.Empty<double>();
        private int _cols;
        private double _floor = -90, _top = -40;
        private bool _seeded;
        private readonly Pen _gridPen = new(new SolidColorBrush(Color.FromArgb(60, 120, 140, 170)), 1);
        private static readonly uint[] Palette = BuildPalette();

        public static readonly DependencyProperty MaxHzProperty = DependencyProperty.Register(
            nameof(MaxHz), typeof(double), typeof(AudioWaterfall), new FrameworkPropertyMetadata(4000.0, FrameworkPropertyMetadataOptions.AffectsRender));
        /// <summary>The highest frequency shown (the bins pushed cover 0 to this value).</summary>
        public double MaxHz { get => (double)GetValue(MaxHzProperty); set => SetValue(MaxHzProperty, value); }

        public AudioWaterfall() { _gridPen.Freeze(); SnapsToDevicePixels = true; }

        private static uint[] BuildPalette()
        {
            // black - deep blue - cyan - yellow - red - white
            var stops = new (double t, byte r, byte g, byte b)[] { (0, 0, 0, 20), (0.22, 10, 30, 140), (0.45, 0, 170, 210), (0.7, 240, 220, 40), (0.88, 240, 70, 30), (1, 255, 255, 255) };
            var p = new uint[256];
            for (var i = 0; i < 256; i++)
            {
                var t = i / 255.0; var k = 1;
                while (k < stops.Length - 1 && t > stops[k].t) k++;
                var a = stops[k - 1]; var b = stops[k]; var f = (t - a.t) / (b.t - a.t);
                byte L(byte x, byte y) => (byte)(x + (y - x) * f);
                p[i] = 0xFF000000u | ((uint)L(a.r, b.r) << 16) | ((uint)L(a.g, b.g) << 8) | L(a.b, b.b);
            }
            return p;
        }

        /// <summary>One spectrum (dB per bin, 0 Hz to <see cref="MaxHz"/>).</summary>
        public void Push(double[] db)
        {
            if (db.Length == 0) return;
            if (_bmp == null || _cols != db.Length)
            {
                _cols = db.Length;
                _bmp = new WriteableBitmap(_cols, Rows, 96, 96, PixelFormats.Bgra32, null);
                _pix = new byte[_cols * Rows * 4]; _line = new double[_cols]; _seeded = false;
            }
            // noise floor: the 25th percentile, followed slowly; the top of the scale is the floor plus 40 dB
            var sorted = (double[])db.Clone(); Array.Sort(sorted);
            var p25 = sorted[sorted.Length / 4]; var p99 = sorted[(int)(sorted.Length * 0.99)];
            if (!_seeded) { _floor = p25; _top = Math.Max(p25 + 25, p99); _seeded = true; }
            _floor += (p25 - _floor) * 0.03; _top += (Math.Max(_floor + 25, p99) - _top) * 0.03;
            var span = Math.Max(15, _top - _floor);
            Buffer.BlockCopy(_pix, 0, _pix, _cols * 4, _cols * 4 * (Rows - 1));          // scroll down by one row
            for (var x = 0; x < _cols; x++)
            {
                var v = Math.Clamp((db[x] - _floor) / span, 0, 1);
                var c = Palette[(int)(v * 255)];
                var o = x * 4; _pix[o] = (byte)c; _pix[o + 1] = (byte)(c >> 8); _pix[o + 2] = (byte)(c >> 16); _pix[o + 3] = 0xFF;
                _line[x] = v;
            }
            _bmp.WritePixels(new Int32Rect(0, 0, _cols, Rows), _pix, _cols * 4, 0);
            InvalidateVisual();
        }

        public void Clear() { _bmp = null; _seeded = false; InvalidateVisual(); }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth; var h = ActualHeight;
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(8, 12, 22)), null, new Rect(0, 0, w, h));
            const double axis = 18;
            var graphH = Math.Max(40, (h - axis) * 0.38);
            var wfTop = graphH + axis;
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var label = (Brush)(TryFindResource("MutedBrush") ?? Brushes.Gray);
            var max = Math.Max(500, MaxHz);
            // frequency grid and labels: a step that leaves about 8 marks
            var step = max <= 2000 ? 250 : max <= 5000 ? 500 : max <= 12000 ? 1000 : 2000;
            for (var f = 0.0; f <= max + 1; f += step)
            {
                var x = f / max * w;
                dc.DrawLine(_gridPen, new Point(x, 0), new Point(x, h));
                var text = f >= 1000 ? (f / 1000).ToString("0.#", CultureInfo.InvariantCulture) + " kHz" : f.ToString("0", CultureInfo.InvariantCulture) + " Hz";
                var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, label, dpi);
                dc.DrawText(ft, new Point(Math.Min(Math.Max(0, x - ft.Width / 2), w - ft.Width), graphH + 2));
            }
            if (_bmp == null)
            {
                var ft = new FormattedText(SDRCrew.Web.Loc.T("Nessun segnale audio: scegli un ingresso e premi ▶", "No audio: choose an input and press ▶"), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 13, label, dpi);
                dc.DrawText(ft, new Point((w - ft.Width) / 2, h / 2 - 8));
                return;
            }
            // spectrum of the latest block
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(new Point(0, graphH), true, true);
                for (var x = 0; x < _cols; x++) g.LineTo(new Point(x * w / Math.Max(1, _cols - 1), graphH - _line[x] * (graphH - 4)), true, false);
                g.LineTo(new Point(w, graphH), true, false);
            }
            geo.Freeze();
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(90, 0, 170, 230)), new Pen(new SolidColorBrush(Color.FromRgb(80, 200, 255)), 1), geo);
            dc.DrawImage(_bmp, new Rect(0, wfTop, w, Math.Max(0, h - wfTop)));
        }
    }
}
