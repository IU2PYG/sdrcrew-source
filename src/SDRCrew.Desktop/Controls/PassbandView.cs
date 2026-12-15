using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Controls
{
    // A close-up of the spectrum around the tuned frequency, with the receiver's passband marked: what lies outside it is darkened and
    // its two edges can be dragged to widen or narrow the band that is heard (to cut an interferer next to the signal).
    // Rows come from the same engine as the panadapter (PushRow); the control only draws and reports the dragged edge.
    public class PassbandView : FrameworkElement
    {
        private const double AxisHeight = 18;
        private const double GrabPx = 7;
        private const double MinHalfSpanHz = 8_000, MaxHalfSpanHz = 125_000;

        private static readonly Brush Back = Freeze(new SolidColorBrush(Color.FromRgb(0x05, 0x08, 0x12)));
        private static readonly Brush Mask = Freeze(new SolidColorBrush(Color.FromArgb(0xC8, 0x00, 0x00, 0x00)));
        private static readonly Pen TracePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xf5, 0xd0, 0x4a)), 1.3) { LineJoin = PenLineJoin.Round });
        private static readonly Brush TraceFill = Freeze(new SolidColorBrush(Color.FromArgb(0x30, 0xf5, 0xd0, 0x4a)));
        private static readonly Pen EdgePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xf5, 0xa6, 0x23)), 2));
        private static readonly Pen CenterPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0xff, 0xff, 0xff)), 1) { DashStyle = DashStyles.Dash });
        private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x18, 0x22, 0x34)), 1));
        private static readonly Brush AxisBack = Freeze(new SolidColorBrush(Color.FromRgb(0x0b, 0x10, 0x1c)));
        private static readonly Brush AxisText = Freeze(new SolidColorBrush(Color.FromRgb(0xc8, 0xd2, 0xe4)));
        private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xf5, 0xa6, 0x23)));
        private static readonly Typeface Face = new("Segoe UI");

        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public static readonly DependencyProperty PassbandLowHzProperty = DependencyProperty.Register(
            nameof(PassbandLowHz), typeof(double), typeof(PassbandView), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty PassbandHighHzProperty = DependencyProperty.Register(
            nameof(PassbandHighHz), typeof(double), typeof(PassbandView), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public double PassbandLowHz { get => (double)GetValue(PassbandLowHzProperty); set => SetValue(PassbandLowHzProperty, value); }
        public double PassbandHighHz { get => (double)GetValue(PassbandHighHzProperty); set => SetValue(PassbandHighHzProperty, value); }

        /// <summary>An edge was dragged: (true = the upper edge, its new offset from the tuned frequency in Hz).</summary>
        public event Action<bool, double>? EdgeDragged;

        private SpectrumRow? _last;
        private double _floor = double.NaN, _top = double.NaN;
        private int _drag;                       // 0 none, -1 lower edge, +1 upper edge
        private double _lockedHalf;              // the scale stays put while an edge is dragged (it would run away from the cursor otherwise)

        public PassbandView()
        {
            ClipToBounds = true;
            MinHeight = 120;
            Cursor = Cursors.Arrow;
        }

        public void PushRow(SpectrumRow row) { _last = row; InvalidateVisual(); }
        public void Reset() { _last = null; _floor = _top = double.NaN; InvalidateVisual(); }

        private double HalfSpanHz
        {
            get
            {
                if (_drag != 0) return _lockedHalf;
                var edge = Math.Max(Math.Abs(PassbandLowHz), Math.Abs(PassbandHighHz));
                var half = Math.Clamp(edge * 3.2, MinHalfSpanHz, MaxHalfSpanHz);
                if (_last != null) half = Math.Min(half, _last.SampleRateHz / 2.0 * 0.95);
                return half;
            }
        }

        private double XOf(double hz, double half) => ActualWidth / 2 + hz / half * (ActualWidth / 2);
        private double HzOf(double x, double half) => (x - ActualWidth / 2) / (ActualWidth / 2) * half;

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth; var h = ActualHeight;
            if (w < 20 || h < 40) return;
            var plotH = h - AxisHeight;
            var half = HalfSpanHz;
            dc.DrawRectangle(Back, null, new Rect(0, 0, w, plotH));

            // the spectrum inside +-half
            if (_last != null)
            {
                var src = _last.Smooth ?? _last.Bins;
                var n = src.Length;
                var rate = (double)_last.SampleRateHz;
                var cols = Math.Max(2, (int)w);
                var vals = new double[cols];
                for (var c = 0; c < cols; c++)
                {
                    var f0 = HzOf(c, half); var f1 = HzOf(c + 1, half);
                    var i0 = (int)Math.Floor((f0 / rate + 0.5) * n); var i1 = (int)Math.Ceiling((f1 / rate + 0.5) * n);
                    i0 = Math.Clamp(i0, 0, n - 1); i1 = Math.Clamp(Math.Max(i1, i0 + 1), i0 + 1, n);
                    var m = double.MinValue;
                    for (var i = i0; i < i1; i++) if (src[i] > m) m = src[i];
                    vals[c] = m;
                }
                var sorted = (double[])vals.Clone(); Array.Sort(sorted);
                var floor = sorted[sorted.Length / 5]; var top = sorted[^1];
                if (double.IsNaN(_floor)) { _floor = floor; _top = top; }
                else { _floor += (floor - _floor) * 0.1; _top += (top - _top) * (top > _top ? 0.5 : 0.05); }
                var range = Math.Max(_top - _floor, 15);
                double Y(double v) => plotH - 4 - Math.Clamp((v - _floor + 3) / (range + 6), 0, 1) * (plotH - 10);

                var fig = new PathFigure { StartPoint = new Point(0, plotH), IsClosed = true };
                var line = new PathFigure { StartPoint = new Point(0, Y(vals[0])) };
                for (var c = 0; c < cols; c++)
                {
                    var p = new Point(c, Y(vals[c]));
                    fig.Segments.Add(new LineSegment(p, false));
                    if (c > 0) line.Segments.Add(new LineSegment(p, true));
                }
                fig.Segments.Add(new LineSegment(new Point(cols - 1, plotH), false));
                dc.DrawGeometry(TraceFill, null, new PathGeometry(new[] { fig }));
                dc.DrawGeometry(null, TracePen, new PathGeometry(new[] { line }));
            }

            // frequency axis (kHz from the tuned frequency)
            dc.DrawRectangle(AxisBack, null, new Rect(0, plotH, w, AxisHeight));
            var stepHz = NiceStep(half * 2 / 6);
            for (var f = Math.Ceiling(-half / stepHz) * stepHz; f <= half; f += stepHz)
            {
                var x = XOf(f, half);
                dc.DrawLine(GridPen, new Point(x, 0), new Point(x, plotH));
                var txt = (f / 1000).ToString(stepHz < 1000 ? "0.0" : "0", CultureInfo.InvariantCulture);
                var ft = new FormattedText(txt, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 10, AxisText, 1.0);
                dc.DrawText(ft, new Point(Math.Clamp(x - ft.Width / 2, 0, w - ft.Width), plotH + 2));
            }
            dc.DrawLine(CenterPen, new Point(w / 2, 0), new Point(w / 2, plotH));

            // the passband: everything else darkened, edges drawn on top
            if (PassbandHighHz > PassbandLowHz)
            {
                var x0 = Math.Clamp(XOf(PassbandLowHz, half), 0, w);
                var x1 = Math.Clamp(XOf(PassbandHighHz, half), 0, w);
                if (x0 > 0) dc.DrawRectangle(Mask, null, new Rect(0, 0, x0, plotH));
                if (x1 < w) dc.DrawRectangle(Mask, null, new Rect(x1, 0, w - x1, plotH));
                if (PassbandLowHz > -half) dc.DrawLine(EdgePen, new Point(x0, 0), new Point(x0, plotH));
                if (PassbandHighHz < half) dc.DrawLine(EdgePen, new Point(x1, 0), new Point(x1, plotH));
                var bw = PassbandHighHz - PassbandLowHz;
                var label = bw >= 1000 ? (bw / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " kHz" : bw.ToString("0", CultureInfo.InvariantCulture) + " Hz";
                var lt = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 11, LabelBrush, 1.0);
                dc.DrawText(lt, new Point(Math.Clamp((x0 + x1) / 2 - lt.Width / 2, 2, w - lt.Width - 2), 3));
            }
        }

        private static double NiceStep(double raw)
        {
            var mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
            var r = raw / mag;
            return (r < 1.5 ? 1 : r < 3.5 ? 2 : r < 7.5 ? 5 : 10) * mag;
        }

        // ---- dragging the edges ----
        private int EdgeAt(double x)
        {
            var half = HalfSpanHz;
            var xl = XOf(PassbandLowHz, half); var xh = XOf(PassbandHighHz, half);
            var dl = Math.Abs(x - xl); var dh = Math.Abs(x - xh);
            if (Math.Min(dl, dh) > GrabPx) return 0;
            return dl <= dh ? -1 : 1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var x = e.GetPosition(this).X;
            if (_drag != 0)
            {
                EdgeDragged?.Invoke(_drag > 0, HzOf(x, HalfSpanHz));
                return;
            }
            Cursor = EdgeAt(x) != 0 ? Cursors.SizeWE : Cursors.Arrow;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            _lockedHalf = HalfSpanHz;
            _drag = EdgeAt(e.GetPosition(this).X);
            if (_drag != 0) { CaptureMouse(); e.Handled = true; }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (_drag != 0) { _drag = 0; ReleaseMouseCapture(); e.Handled = true; }
        }
    }
}
