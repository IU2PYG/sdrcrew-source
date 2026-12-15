using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>The spectrum around the carrier over time (newest line on top): an echo is a short bright streak.</summary>
    public sealed class MeteorWaterfall : FrameworkElement
    {
        private const int Rows = 360;
        private WriteableBitmap? _bmp;
        private int[] _pixels = Array.Empty<int>();
        private int _width;
        private static readonly int[] Palette = BuildPalette();

        public double MinDb { get; set; } = 0;
        public double MaxDb { get; set; } = 24;

        /// <summary>Adds the newest spectrum line (dB above the noise of each frequency).</summary>
        public void AddRow(float[] db)
        {
            if (_bmp == null || _width != db.Length)
            {
                _width = db.Length;
                _bmp = new WriteableBitmap(_width, Rows, 96, 96, PixelFormats.Bgra32, null);
                _pixels = new int[_width * Rows];
                for (var i = 0; i < _pixels.Length; i++) _pixels[i] = Palette[0];
            }
            Array.Copy(_pixels, 0, _pixels, _width, _pixels.Length - _width);      // everything one line down
            for (var x = 0; x < _width; x++)
            {
                var v = (db[x] - MinDb) / (MaxDb - MinDb);
                _pixels[x] = Palette[(int)Math.Clamp(v * (Palette.Length - 1), 0, Palette.Length - 1)];
            }
            _bmp.WritePixels(new Int32Rect(0, 0, _width, Rows), _pixels, _width * 4, 0);
            InvalidateVisual();
        }

        public void Clear()
        {
            if (_bmp == null) return;
            for (var i = 0; i < _pixels.Length; i++) _pixels[i] = Palette[0];
            _bmp.WritePixels(new Int32Rect(0, 0, _width, Rows), _pixels, _width * 4, 0);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, ActualWidth, ActualHeight));
            if (_bmp == null) return;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
            dc.DrawImage(_bmp, new Rect(0, 0, ActualWidth, ActualHeight));
            // the carrier in the middle
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), 1), new Point(ActualWidth / 2, 0), new Point(ActualWidth / 2, ActualHeight));
        }

        private static int[] BuildPalette()
        {
            // black -> blue -> cyan -> yellow -> red -> white
            var stops = new (double T, Color C)[]
            {
                (0.00, Color.FromRgb(6, 8, 20)), (0.25, Color.FromRgb(20, 40, 160)), (0.50, Color.FromRgb(0, 200, 220)),
                (0.75, Color.FromRgb(250, 220, 40)), (0.90, Color.FromRgb(240, 60, 30)), (1.00, Color.FromRgb(255, 255, 255)),
            };
            var p = new int[256];
            for (var i = 0; i < p.Length; i++)
            {
                var t = i / 255.0;
                var k = 0; while (k < stops.Length - 2 && t > stops[k + 1].T) k++;
                var f = Math.Clamp((t - stops[k].T) / (stops[k + 1].T - stops[k].T), 0, 1);
                byte L(byte a, byte b) => (byte)(a + (b - a) * f);
                p[i] = (255 << 24) | (L(stops[k].C.R, stops[k + 1].C.R) << 16) | (L(stops[k].C.G, stops[k + 1].C.G) << 8) | L(stops[k].C.B, stops[k + 1].C.B);
            }
            return p;
        }
    }

    /// <summary>Bars for the echoes of each of the last 24 hours (the last bar is the hour in progress).</summary>
    public sealed class HourBars : FrameworkElement
    {
        public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(nameof(Values), typeof(int[]), typeof(HourBars),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public int[]? Values { get => (int[]?)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }

        protected override void OnRender(DrawingContext dc)
        {
            var v = Values;
            var w = ActualWidth; var h = ActualHeight;
            var line = TryFindResource("BorderBrush2") as Brush ?? Brushes.Gray;
            var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.DeepSkyBlue;
            var muted = TryFindResource("MutedBrush") as Brush ?? Brushes.Gray;
            dc.DrawLine(new Pen(line, 1), new Point(0, h - 16), new Point(w, h - 16));
            if (v == null || v.Length == 0) return;
            var max = Math.Max(1, System.Linq.Enumerable.Max(v));
            var slot = w / v.Length;
            for (var i = 0; i < v.Length; i++)
            {
                var bh = (h - 30) * v[i] / max;
                dc.DrawRectangle(i == v.Length - 1 ? accent : muted, null, new Rect(i * slot + 2, h - 16 - bh, Math.Max(1, slot - 4), bh));
            }
            var t = new FormattedText(max.ToString(System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 11, muted, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(t, new Point(2, 0));
            var l1 = new FormattedText("-24 h", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, muted, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            var l2 = new FormattedText(SDRCrew.Web.Loc.T("ora", "now"), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, muted, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(l1, new Point(2, h - 14));
            dc.DrawText(l2, new Point(w - l2.Width - 2, h - 14));
        }
    }
}
