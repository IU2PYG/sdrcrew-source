using System;
using System.Windows;
using System.Windows.Media;

namespace SDRCrew.Desktop.Views.Dab
{
    /// <summary>The two signal pictures of the DAB tab: the constellation (I,Q pairs, one point each) or the channel impulse response
    /// (one magnitude per sample, 0..1: every peak is an echo, or another transmitter of the same network).</summary>
    public sealed class DabScope : FrameworkElement
    {
        public static readonly DependencyProperty DataProperty = DependencyProperty.Register(
            nameof(Data), typeof(float[]), typeof(DabScope), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public float[]? Data { get => (float[]?)GetValue(DataProperty); set => SetValue(DataProperty, value); }
        public bool IsConstellation { get; set; }
        /// <summary>For a history: how many points fill the width; fewer are drawn against the right edge. 0 = the data fill the width.</summary>
        public int Window { get; set; }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 4 || h < 4) return;
            var ink = TryFindResource("AccentBrush") as Brush ?? Brushes.DeepSkyBlue;
            var axis = new Pen(TryFindResource("PanelAltBrush") as Brush ?? Brushes.Gray, 1);
            dc.DrawRectangle(Brushes.Transparent, axis, new Rect(0, 0, w, h));
            var data = Data;
            if (IsConstellation)
            {
                dc.DrawLine(axis, new Point(w / 2, 0), new Point(w / 2, h));
                dc.DrawLine(axis, new Point(0, h / 2), new Point(w, h / 2));
                if (data == null) return;
                var scale = Math.Min(w, h) / 2 / 2.0; // the mean magnitude is 1: the clouds sit half way out
                for (var i = 0; i + 1 < data.Length; i += 2)
                    dc.DrawEllipse(ink, null, new Point(w / 2 + data[i] * scale, h / 2 - data[i + 1] * scale), 1.2, 1.2);
            }
            else if (data is { Length: > 1 })
            {
                var pen = new Pen(ink, 1);
                var slots = Math.Max(Window, data.Length);
                double X(int i) => (i + slots - data.Length) * (w - 1) / (slots - 1);
                var previous = new Point(X(0), h - 1 - data[0] * (h - 2));
                for (var i = 1; i < data.Length; i++)
                {
                    var point = new Point(X(i), h - 1 - data[i] * (h - 2));
                    dc.DrawLine(pen, previous, point);
                    previous = point;
                }
            }
        }
    }
}
