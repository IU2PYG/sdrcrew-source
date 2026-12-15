using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SDRCrew.Desktop.Views.Milsat;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>A mark on a frequency axis: a known channel, one reported by listeners, one the user annotated.</summary>
    public sealed record PanMarker(long Hz, string Label, int Kind);   // Kind: 0 plan, 1 reported, 2 annotated

    /// <summary>
    /// The whole UHF military band on one screen: the spectrum of the sweep (filled curve, noise floor, the signals found), with
    /// the known channels over it as flags with their frequency. A click tunes there, hovering says
    /// what a frequency is (known channel, note) and how strong it is.
    /// </summary>
    public class MilsatPanorama : FrameworkElement
    {
        public static readonly DependencyProperty TunedHzProperty = DependencyProperty.Register(nameof(TunedHz), typeof(long), typeof(MilsatPanorama), new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ScanCenterHzProperty = DependencyProperty.Register(nameof(ScanCenterHz), typeof(long), typeof(MilsatPanorama), new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ScanningProperty = DependencyProperty.Register(nameof(Scanning), typeof(bool), typeof(MilsatPanorama), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty MarkersProperty = DependencyProperty.Register(nameof(Markers), typeof(IReadOnlyList<PanMarker>), typeof(MilsatPanorama), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty DetectionsProperty = DependencyProperty.Register(nameof(Detections), typeof(IReadOnlyList<MilsatDetection>), typeof(MilsatPanorama), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public long TunedHz { get => (long)GetValue(TunedHzProperty); set => SetValue(TunedHzProperty, value); }
        public long ScanCenterHz { get => (long)GetValue(ScanCenterHzProperty); set => SetValue(ScanCenterHzProperty, value); }
        public bool Scanning { get => (bool)GetValue(ScanningProperty); set => SetValue(ScanningProperty, value); }
        public IReadOnlyList<PanMarker>? Markers { get => (IReadOnlyList<PanMarker>?)GetValue(MarkersProperty); set => SetValue(MarkersProperty, value); }
        public IReadOnlyList<MilsatDetection>? Detections { get => (IReadOnlyList<MilsatDetection>?)GetValue(DetectionsProperty); set => SetValue(DetectionsProperty, value); }

        /// <summary>The width of the window the dongle sees, drawn as a box around the tuned frequency.</summary>
        public static readonly DependencyProperty WindowHzProperty = DependencyProperty.Register(nameof(WindowHz), typeof(double), typeof(MilsatPanorama), new FrameworkPropertyMetadata(2_048_000.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public double WindowHz { get => (double)GetValue(WindowHzProperty); set => SetValue(WindowHzProperty, value); }
        public BandSpectrum? Band { get; set; }
        /// <summary>What a frequency is (known channel, note), shown while the mouse is over it.</summary>
        public Func<long, string>? Describe { get; set; }
        public event Action<long>? TuneRequested;

        private readonly DispatcherTimer _timer;
        private int _seenVersion = -1;
        private long _hoverHz;
        private Point _hoverPt;
        private double _lo = -90, _hi = -40;

        private static readonly Brush Back = Freeze(new LinearGradientBrush(Color.FromRgb(0x0e, 0x15, 0x22), Color.FromRgb(0x08, 0x0c, 0x14), 90));
        private static readonly Brush Muted = Freeze(new SolidColorBrush(Color.FromRgb(0x84, 0x94, 0xac)));
        private static readonly Brush Orange = Freeze(new SolidColorBrush(Color.FromRgb(0xf5, 0xa6, 0x23)));
        private static readonly Brush Green = Freeze(new SolidColorBrush(Color.FromRgb(0x2e, 0xcc, 0x71)));
        private static readonly Brush Red = Freeze(new SolidColorBrush(Color.FromRgb(0xff, 0x54, 0x70)));
        private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x38, 0x84, 0x94, 0xac)), 1));
        private static readonly Pen GridPenFaint = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x16, 0x84, 0x94, 0xac)), 1));
        private static readonly Pen CurvePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x6c, 0xc4, 0xff)), 1.3));
        private static readonly Pen FloorPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0x84, 0x94, 0xac)), 1) { DashStyle = new DashStyle(new double[] { 2, 4 }, 0) });
        private static readonly Pen PlanTick = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x80, 0x9a, 0xaa, 0xc4)), 1));
        private static readonly Pen ReportedTick = Freeze(new Pen(Orange, 1.6));
        private static readonly Pen ReportedLine = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0xf5, 0xa6, 0x23)), 1));
        private static readonly Pen NoteLine = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0x2e, 0xcc, 0x71)), 1));
        private static readonly Pen NoteTick = Freeze(new Pen(Green, 1.6));
        private static readonly Pen TunedPen = Freeze(new Pen(Brushes.White, 1.5));
        private static readonly Brush WindowBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x26, 0x4d, 0xa3, 0xff)));
        private static readonly Pen WindowPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xa0, 0x4d, 0xa3, 0xff)), 1));
        private static readonly Brush SweepBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x30, 0xf5, 0xa6, 0x23)));
        private static readonly Pen SweepPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xd0, 0xf5, 0xa6, 0x23)), 1.4));
        private static readonly Brush FillBrush = Freeze(new LinearGradientBrush(new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(0x90, 0x3a, 0x8d, 0xff), 0), new GradientStop(Color.FromArgb(0x10, 0x3a, 0x8d, 0xff), 1),
        }, 90));
        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public MilsatPanorama()
        {
            Height = 215; Cursor = Cursors.Cross; ClipToBounds = true; SnapsToDevicePixels = true;
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Render, (_, __) =>
            {
                var v = Band?.Version ?? -1;
                if (v != _seenVersion) { _seenVersion = v; InvalidateVisual(); }
            }, Dispatcher);
            Loaded += (_, __) => _timer.Start();
            Unloaded += (_, __) => _timer.Stop();
        }

        // ---------------------------------------------------------------------------------------------- drawing
        private FormattedText Text(string s, double size, Brush b, FontWeight? w = null) =>
            new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, w ?? FontWeights.Normal, FontStretches.Normal), size, b, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        private double X(long hz, double w) => (hz - (double)Band!.LowHz) / (Band.HighHz - Band.LowHz) * w;

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            dc.DrawRoundedRectangle(Back, null, new Rect(0, 0, w, h), 8, 8);
            if (w < 200 || Band == null || Band.Count == 0) return;
            var lowHz = Band.LowHz; var highHz = Band.HighHz; var span = (double)(highHz - lowHz);

            const double flagH = 46, axisH = 20;
            var specTop = flagH; var specH = h - flagH - axisH - 2;
            var axisTop = specTop + specH;

            // --- grid + MHz axis
            var firstMHz = (int)Math.Ceiling(lowHz / 1e6);
            for (var m = firstMHz; m * 1e6 <= highHz; m++)
            {
                var x = X(m * 1_000_000L, w);
                dc.DrawLine(m % 3 == 0 ? GridPen : GridPenFaint, new Point(x, specTop), new Point(x, axisTop));
                if (m % 3 == 0)
                {
                    var ft = Text(m.ToString(CultureInfo.InvariantCulture), 10.5, Muted);
                    dc.DrawText(ft, new Point(x - ft.Width / 2, axisTop + 3));
                }
            }
            for (var i = 1; i < 4; i++) dc.DrawLine(GridPenFaint, new Point(0, specTop + specH * i / 4), new Point(w, specTop + specH * i / 4));

            // --- spectrum
            var cols = Math.Max(2, (int)w);
            var spec = Band.Resample(cols);
            var floor = Band.Floor(); var max = Band.Max();
            if (!double.IsNaN(floor) && !double.IsNaN(max))
            {
                var wantLo = floor - 5; var wantHi = Math.Max(floor + 28, max + 4);
                _lo += (wantLo - _lo) * 0.25; _hi += (wantHi - _hi) * 0.25;
                double Y(double db) => specTop + specH - Math.Clamp((db - _lo) / (_hi - _lo), 0, 1) * specH;

                var fill = new StreamGeometry();
                using (var g = fill.Open())
                {
                    var started = false; double lastX = 0;
                    for (var x = 0; x < cols; x++)
                    {
                        if (double.IsNaN(spec[x])) { if (started) { g.LineTo(new Point(lastX, specTop + specH), false, false); started = false; } continue; }
                        var pt = new Point(x * w / cols, Y(spec[x]));
                        if (!started) { g.BeginFigure(new Point(pt.X, specTop + specH), true, true); g.LineTo(pt, true, false); started = true; }
                        else g.LineTo(pt, true, false);
                        lastX = pt.X;
                    }
                    if (started) g.LineTo(new Point(lastX, specTop + specH), false, false);
                }
                fill.Freeze();
                dc.DrawGeometry(FillBrush, null, fill);
                var line = new StreamGeometry();
                using (var g = line.Open())
                {
                    var started = false;
                    for (var x = 0; x < cols; x++)
                    {
                        if (double.IsNaN(spec[x])) { started = false; continue; }
                        var pt = new Point(x * w / cols, Y(spec[x]));
                        if (!started) { g.BeginFigure(pt, false, false); started = true; } else g.LineTo(pt, true, true);
                    }
                }
                line.Freeze();
                dc.DrawGeometry(null, CurvePen, line);
                dc.DrawLine(FloorPen, new Point(0, Y(floor)), new Point(w, Y(floor)));
                var fl = Text(string.Format(CultureInfo.InvariantCulture, "{0:0} dB", floor), 9.5, Muted);
                dc.DrawText(fl, new Point(w - fl.Width - 6, Y(floor) - fl.Height - 1));

                // signals found
                if (Detections != null)
                    foreach (var d in Detections.Take(12))
                    {
                        if (d.FrequencyHz < lowHz || d.FrequencyHz > highHz) continue;
                        var x = X(d.FrequencyHz, w); var y = Y(Math.Max(d.LevelDb, floor)) - 3;
                        var tri = new StreamGeometry();
                        using (var g = tri.Open()) { g.BeginFigure(new Point(x - 4, y - 8), true, true); g.LineTo(new Point(x + 4, y - 8), true, false); g.LineTo(new Point(x, y), true, false); }
                        tri.Freeze();
                        dc.DrawGeometry(Red, null, tri);
                    }
            }

            // --- the window the dongle sees now and the sweep position
            if (TunedHz >= lowHz && TunedHz <= highHz)
            {
                var x0 = Math.Max(0, X(TunedHz - (long)(WindowHz / 2), w)); var x1 = Math.Min(w, X(TunedHz + (long)(WindowHz / 2), w));
                dc.DrawRectangle(WindowBrush, WindowPen, new Rect(x0, specTop, Math.Max(2, x1 - x0), specH));
                var xt = X(TunedHz, w);
                dc.DrawLine(TunedPen, new Point(xt, specTop), new Point(xt, axisTop));
            }
            if (Scanning && ScanCenterHz >= lowHz && ScanCenterHz <= highHz)
            {
                var x0 = Math.Max(0, X(ScanCenterHz - (long)(WindowHz / 2), w)); var x1 = Math.Min(w, X(ScanCenterHz + (long)(WindowHz / 2), w));
                dc.DrawRectangle(SweepBrush, SweepPen, new Rect(x0, specTop, Math.Max(2, x1 - x0), specH));
            }

            // --- known channels: ticks along the top, with a flag and the frequency for the ones listeners reported
            if (Markers != null)
            {
                var flagRows = new double[3];
                foreach (var m in Markers.OrderBy(m => m.Hz))
                {
                    if (m.Hz < lowHz || m.Hz > highHz) continue;
                    var x = X(m.Hz, w);
                    if (m.Kind == 0) { dc.DrawLine(PlanTick, new Point(x, flagH - 9), new Point(x, flagH - 1)); continue; }
                    var pen = m.Kind == 1 ? ReportedTick : NoteTick;
                    var brush = m.Kind == 1 ? Orange : Green;
                    dc.DrawLine(m.Kind == 1 ? ReportedLine : NoteLine, new Point(x, flagH - 1), new Point(x, specTop + specH));
                    var label = m.Kind == 1 && m.Label.Length > 0 ? m.Label : m.Label;
                    if (label.Length == 0) continue;
                    var ft = Text(label, 10.5, brush, FontWeights.SemiBold);
                    // three lines of flags so that neighbouring labels do not overwrite each other
                    var row = 0; for (; row < 3; row++) if (x - 3 > flagRows[row]) break;
                    if (row == 3) row = 2;
                    var y = 3 + row * 13;
                    flagRows[row] = x + ft.Width + 8;
                    dc.DrawLine(pen, new Point(x, y + 1), new Point(x, flagH - 1));
                    dc.DrawText(ft, new Point(x + 3, y));
                }
            }

            // --- hover readout
            if (_hoverHz > 0 && _hoverHz >= lowHz && _hoverHz <= highHz && _hoverPt.Y < axisTop)
            {
                var hx = X(_hoverHz, w);
                dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(0x90, 255, 255, 255)), 1), new Point(hx, specTop), new Point(hx, axisTop));
                var level = Band.At(_hoverHz);
                var head = (_hoverHz / 1e6).ToString("0.000", CultureInfo.InvariantCulture) + " MHz" + (double.IsNaN(level) ? "" : $"   {level:0} dB");
                var desc = Describe?.Invoke(_hoverHz) ?? "";
                var t1 = Text(head, 12, Brushes.White, FontWeights.SemiBold);
                var t2 = desc.Length > 0 ? Text(desc, 11, Orange) : null;
                var bw = Math.Max(t1.Width, t2?.Width ?? 0) + 16; var bh = t1.Height + (t2 != null ? t2.Height + 2 : 0) + 10;
                var bx = Math.Clamp(hx + 12, 4, w - bw - 4); var by = specTop + 6;
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0xe6, 0x10, 0x18, 0x28)), new Pen(new SolidColorBrush(Color.FromArgb(0xa0, 0x4d, 0xa3, 0xff)), 1), new Rect(bx, by, bw, bh), 6, 6);
                dc.DrawText(t1, new Point(bx + 8, by + 5));
                if (t2 != null) dc.DrawText(t2, new Point(bx + 8, by + 5 + t1.Height + 2));
            }
        }

        // ---------------------------------------------------------------------------------------------- mouse
        private long HzAt(double x) => Band == null || ActualWidth <= 0 ? 0 : Band.LowHz + (long)(Math.Clamp(x / ActualWidth, 0, 1) * (Band.HighHz - Band.LowHz));

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _hoverPt = e.GetPosition(this); _hoverHz = HzAt(_hoverPt.X);
            InvalidateVisual();
        }

        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); _hoverHz = 0; InvalidateVisual(); }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (Band == null || Band.Count == 0) return;
            var p = e.GetPosition(this);
            var hz = HzAt(p.X);
            // snap to a known channel within 5 px, else to 5 kHz
            var near = Markers?.OrderBy(m => Math.Abs(X(m.Hz, ActualWidth) - p.X)).FirstOrDefault();
            if (near != null && Math.Abs(X(near.Hz, ActualWidth) - p.X) <= 5) hz = near.Hz; else hz = (long)Math.Round(hz / 5000.0) * 5000;
            TuneRequested?.Invoke(hz);
        }
    }
}
