using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Controls
{
    // Spectrum graph (top) + scrolling waterfall (bottom) + frequency axis, like the web panadapter: the tuned
    // frequency is always in the middle, click/drag tunes, the wheel zooms (crops the visible bins).
    // "dB" here is raw normalised-ADC FFT power, not calibrated: the colour/graph BLACK POINT auto-levels to a
    // smoothed low-percentile estimate of the current spectrum (see RobustFloor/PushRow) - i.e. it tracks the
    // noise floor, and DbRange is how many dB above that floor saturates to the hottest colour. Earlier this
    // anchored the opposite way (ceiling tracked the PEAK, DbRange extended downward from it), which turned out
    // to be the wrong end to anchor: on a real band the gap between noise floor and genuine signal peaks is
    // often only 20-25 dB in this raw FFT-power scale, so anchoring at the peak always left the floor sitting
    // uncomfortably close to the hot end of the palette, no matter how DbRange or the tracking algorithm itself
    // was tuned - confirmed by comparing against a reference SDR app (QIRX) showing a properly dark floor on the
    // same signal. Anchoring at the floor instead - the standard approach - means the floor reads near-black by
    // construction, and only content that rises meaningfully above it lights up.
    public class Panadapter : FrameworkElement
    {
        private const double FloorMarginDb = -1; // a hair below the measured floor, so it doesn't clip right at 0
        private const double AxisHeight = 22;
        private const double WaterfallBlackDb = 2;       // the waterfall's black point above the tracked noise floor
        private float[] _wfLine = Array.Empty<float>(), _wfPrev = Array.Empty<float>();

        private static readonly Brush Back = Freeze(new SolidColorBrush(Colors.Black));
        private static readonly Brush Muted = Freeze(new SolidColorBrush(Color.FromRgb(0x84, 0x94, 0xac)));
        private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x16, 0x20, 0x30)), 1));
        private static readonly Pen TracePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x22, 0xd3, 0xee)), 1.5) { LineJoin = PenLineJoin.Round });
        private static readonly Brush TraceFill = Freeze(new SolidColorBrush(Color.FromArgb(0x22, 0x22, 0xd3, 0xee)));
        private static readonly Pen CenterPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xcc, 0xf5, 0xa6, 0x23)), 1));
        private static readonly Brush PassbandBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x30, 0xf5, 0xa6, 0x23)));
        private static readonly Brush TunedLabelFill = Freeze(new SolidColorBrush(Color.FromRgb(0xf5, 0xa6, 0x23)));
        private static readonly Pen HoverPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x66, 0xff, 0xff, 0xff)), 1) { DashStyle = DashStyles.Dash });
        private static readonly Brush MarkPlan = Freeze(new SolidColorBrush(Color.FromArgb(0xa0, 0x84, 0x94, 0xac)));
        private static readonly Brush MarkReported = Freeze(new SolidColorBrush(Color.FromRgb(0xf5, 0xa6, 0x23)));
        private static readonly Brush MarkNote = Freeze(new SolidColorBrush(Color.FromRgb(0x2e, 0xcc, 0x71)));
        private uint[] _palette = PanPalettes.Build(0);
        private Brush _traceFill = Freeze(new SolidColorBrush(Color.FromArgb(0x22, 0x22, 0xd3, 0xee)));
        private Pen _tracePen = TracePen;
        private Pen _peakPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0xff, 0xff, 0xff)), 1));
        private Pen[][] _pens3d = Array.Empty<Pen[]>();                  // [fade][level bucket] for the 3D view
        private static readonly Brush Occluder = Freeze(new SolidColorBrush(Color.FromArgb(0xEE, 0x05, 0x08, 0x14)));
        private static readonly Pen Grid3dPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0x30, 0x50, 0x90)), 1));
        private static readonly Brush AxisBack = Freeze(new SolidColorBrush(Color.FromRgb(0x0b, 0x10, 0x1c)));
        private static readonly Pen TickPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x9a, 0xa8, 0xc0)), 1));
        private static readonly Brush AxisText = Freeze(new SolidColorBrush(Color.FromRgb(0xe0, 0xe8, 0xf4)));
        private static readonly Brush DbLabel = Freeze(new SolidColorBrush(Color.FromRgb(0x5a, 0x6a, 0x84)));

        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public static readonly DependencyProperty DbRangeProperty = DependencyProperty.Register(
            nameof(DbRange), typeof(double), typeof(Panadapter),
            new FrameworkPropertyMetadata(55.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ZoomFactorProperty = DependencyProperty.Register(
            nameof(ZoomFactor), typeof(double), typeof(Panadapter),
            new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((Panadapter)d).ClearWaterfall()));

        /// <summary>Which of the 16 palettes colours the waterfall, the spectrum fill and the 3D view.</summary>
        public static readonly DependencyProperty PaletteIndexProperty = DependencyProperty.Register(
            nameof(PaletteIndex), typeof(int), typeof(Panadapter),
            new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((Panadapter)d).RebuildPalette()));
        public int PaletteIndex { get => (int)GetValue(PaletteIndexProperty); set => SetValue(PaletteIndexProperty, value); }

        /// <summary>The 3D waterfall (rows of spectrum receding in perspective, like the Yaesu 3DSS) instead of the spectrum + flat waterfall.</summary>
        public static readonly DependencyProperty View3DProperty = DependencyProperty.Register(
            nameof(View3D), typeof(bool), typeof(Panadapter), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
        public bool View3D { get => (bool)GetValue(View3DProperty); set => SetValue(View3DProperty, value); }

        public static readonly DependencyProperty MeterLevelProperty = DependencyProperty.Register(
            nameof(MeterLevel), typeof(double), typeof(Panadapter), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

        public static readonly DependencyProperty PassbandLowHzProperty = DependencyProperty.Register(
            nameof(PassbandLowHz), typeof(double), typeof(Panadapter), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty PassbandHighHzProperty = DependencyProperty.Register(
            nameof(PassbandHighHz), typeof(double), typeof(Panadapter), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty StepHzProperty = DependencyProperty.Register(
            nameof(StepHz), typeof(long), typeof(Panadapter), new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty TunedLabelProperty = DependencyProperty.Register(
            nameof(TunedLabel), typeof(string), typeof(Panadapter), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

        // Floating "MODE FREQ" tag drawn above the tuned-frequency marker (e.g. "USB 7074"), mirroring the mockup.
        public string TunedLabel { get => (string)GetValue(TunedLabelProperty); set => SetValue(TunedLabelProperty, value); }

        // The demodulator's passband relative to the tuned frequency (Hz), drawn as a translucent band.
        public double PassbandLowHz { get => (double)GetValue(PassbandLowHzProperty); set => SetValue(PassbandLowHzProperty, value); }
        public double PassbandHighHz { get => (double)GetValue(PassbandHighHzProperty); set => SetValue(PassbandHighHzProperty, value); }

        // The VFO's tuning step - FrequencyAt() snaps to it, so the hover label always shows exactly
        // what a click there will tune to (0 = no snapping).
        public long StepHz { get => (long)GetValue(StepHzProperty); set => SetValue(StepHzProperty, value); }

        public double DbRange { get => (double)GetValue(DbRangeProperty); set => SetValue(DbRangeProperty, value); }
        public double ZoomFactor { get => (double)GetValue(ZoomFactorProperty); set => SetValue(ZoomFactorProperty, value); }
        // Level (0..1) at the tuned frequency, for an S-meter next to the display.
        public double MeterLevel { get => (double)GetValue(MeterLevelProperty); set => SetValue(MeterLevelProperty, value); }

        // The user clicked/dragged on the display: tune to this frequency (throttled while dragging).
        public event Action<long>? TuneRequested;

        private IReadOnlyList<PanMarker>? _markers;
        /// <summary>Known frequencies to mark on the spectrum (a click near one tunes exactly to it).</summary>
        public IReadOnlyList<PanMarker>? Markers { get => _markers; set { _markers = value; InvalidateVisual(); } }

        private SpectrumRow? _last;
        private double _floor = double.NaN;
        private WriteableBitmap? _waterfall;
        private uint[] _pixels = Array.Empty<uint>();
        private int _wfWidth, _wfRows;
        private bool _dragging;
        private DateTime _lastTune = DateTime.MinValue;
        private double _hoverX = -1;
        private long _lastHoverDraw;
        private double _lastTuneX = -1; // screen X we last actually tuned from, -1 = none yet this gesture
        private double[] _peakScratch = Array.Empty<double>();
        private double[] _peakHold = Array.Empty<double>();                // peak-hold line of the spectrum (dB, decays slowly)
        private const int HistRows = 48, HistCols = 160;
        private readonly List<float[]> _hist = new();                      // newest first: level 0..1 per column, for the 3D view

        private void RebuildPalette()
        {
            _palette = PanPalettes.Build(PaletteIndex);
            Color C(int i, byte a = 255) { var v = _palette[Math.Clamp(i, 0, 255)]; return Color.FromArgb(a, (byte)(v >> 16), (byte)(v >> 8), (byte)v); }
            var fill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            fill.GradientStops.Add(new GradientStop(C(200, 0x70), 0)); fill.GradientStops.Add(new GradientStop(C(110, 0x50), 0.5)); fill.GradientStops.Add(new GradientStop(C(30, 0x40), 1));
            fill.Freeze(); _traceFill = fill;
            _tracePen = Freeze(new Pen(new SolidColorBrush(C(225)), 1) { LineJoin = PenLineJoin.Round });
            _peakPen = Freeze(new Pen(new SolidColorBrush(C(255, 0x80)), 1));
            // 3D: 4 fade levels (older rows sink into the background) x 8 level buckets
            var bg = (R: 5, G: 8, B: 20);
            _pens3d = new Pen[4][];
            for (var f = 0; f < 4; f++)
            {
                _pens3d[f] = new Pen[8];
                var keep = 1.0 - f * 0.2;
                for (var b = 0; b < 8; b++)
                {
                    var c = C(30 + b * 32);
                    var col = Color.FromRgb((byte)(bg.R + (c.R - bg.R) * keep), (byte)(bg.G + (c.G - bg.G) * keep), (byte)(bg.B + (c.B - bg.B) * keep));
                    _pens3d[f][b] = Freeze(new Pen(new SolidColorBrush(col), 1.3 - f * 0.15));
                }
            }
            ClearWaterfall(keepHistory: true);
            InvalidateVisual();
        }

        public Panadapter()
        {
            ClipToBounds = true;
            Focusable = false;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
            RebuildPalette();
        }

        public bool HasData => _last != null;

        public void PushRow(SpectrumRow row)
        {
            _last = row;
            var smooth = row.Smooth ?? row.Bins;
            var floor = RobustFloor(smooth) + FloorMarginDb;
            if (double.IsNaN(_floor)) _floor = floor;
            else _floor += (floor - _floor) * 0.1; // symmetric EMA - see comment on RobustFloor

            // S-meter: the 7 bins around the tuned frequency
            var mid = smooth.Length / 2;
            double sum = 0; var n = 0;
            var half = Math.Max(3, smooth.Length / 146);              // about +-3 kHz-wide window whatever the number of bins
            for (var i = Math.Max(0, mid - half); i <= Math.Min(smooth.Length - 1, mid + half); i++) { sum += smooth[i]; n++; }
            MeterLevel = ToUnit(sum / n);

            if (View3D) PushHistory(row);                  // the history only feeds the 3D view
            ScrollWaterfall(row);
            InvalidateVisual();
        }

        private void UpdatePeakHold(SpectrumRow row)
        {
            var b = row.Bins;
            if (_peakHold.Length != b.Length) { _peakHold = (double[])b.Clone(); return; }
            for (var i = 0; i < b.Length; i++) _peakHold[i] = Math.Max(b[i], _peakHold[i] - 0.35);
        }

        // one 160-column row of levels (the maximum of the bins of each column, so narrow signals stay visible) for the 3D view
        private void PushHistory(SpectrumRow row)
        {
            var src = row.Smooth ?? row.Bins;
            var (start, count) = Visible(src.Length);
            var cols = new float[HistCols];
            for (var c = 0; c < HistCols; c++)
            {
                var a = start + c * count / HistCols; var z = Math.Max(a + 1, start + (c + 1) * count / HistCols);
                var m = double.MinValue;
                for (var i = a; i < z && i < src.Length; i++) if (src[i] > m) m = src[i];
                cols[c] = (float)ToUnit(m);
            }
            _hist.Insert(0, cols);
            if (_hist.Count > HistRows) _hist.RemoveAt(_hist.Count - 1);
        }

        public void Reset()
        {
            _last = null;
            _floor = double.NaN;
            _peakHold = Array.Empty<double>(); _hist.Clear();
            MeterLevel = 0;
            ClearWaterfall();
            InvalidateVisual();
        }

        // The true min over ~512 noisy bins is extreme-value-biased low, same problem RobustPeak (the old
        // peak-tracking version of this method) had at the other end - a low percentile is a robust stand-in
        // for "the noise floor" without being thrown off by one unusually quiet bin.
        private double RobustFloor(double[] bins)
        {
            var n = bins.Length;
            if (_peakScratch.Length != n) _peakScratch = new double[n];
            Array.Copy(bins, _peakScratch, n);
            Array.Sort(_peakScratch);
            return _peakScratch[Math.Clamp((int)(n * 0.10), 0, n - 1)];
        }

        private double ToUnit(double db)
        {
            var floor = double.IsNaN(_floor) ? db - DbRange : _floor;
            return Math.Clamp((db - floor) / DbRange, 0, 1);
        }

        // Crop to a centred window: audio always comes from the capture's centre bin.
        private (int Start, int Count) Visible(int total)
        {
            if (ZoomFactor <= 1) return (0, total);
            var span = Math.Max(8, (int)Math.Round(total / ZoomFactor));
            return ((total - span) / 2, span);
        }

        private void ClearWaterfall(bool keepHistory = false)
        {
            if (!keepHistory) _hist.Clear();
            if (_pixels.Length > 0) Array.Fill(_pixels, 0xFF000000u);
            _waterfall = null; // rebuilt at the next row
            InvalidateVisual();
        }

        private void ScrollWaterfall(SpectrumRow row)
        {
            var (start, count) = Visible(row.Bins.Length);
            // one bitmap pixel per visible bin, but never wider than the display (the rows have thousands of bins)
            var width = Math.Max(64, Math.Min(count, (int)Math.Ceiling(Math.Max(64, ActualWidth))));
            // one bitmap row per DIP of waterfall height: history fills the whole area over time, never stretched
            var rows = Math.Max(50, (int)Layout().Waterfall.Height);
            if (_waterfall == null || _wfWidth != width || _wfRows != rows)
            {
                _wfWidth = width;
                _wfRows = rows;
                _pixels = new uint[width * rows];
                Array.Fill(_pixels, 0xFF000000u);
                _waterfall = new WriteableBitmap(width, rows, 96, 96, PixelFormats.Bgra32, null);
            }

            Array.Copy(_pixels, 0, _pixels, width, width * (rows - 1));
            // Sharp: one pixel per bin, no smoothing; the black point sits a little above the noise floor so the floor is
            // dark navy with a few specks and only real signals go bright.
            for (var x = 0; x < width; x++)
            {
                var a = start + x * count / width;
                var z = Math.Max(a + 1, start + (x + 1) * count / width);
                double db;
                if (z - a == 1) db = row.Bins[a];
                else
                {
                    // several bins in one pixel: their mean power (keeps the noise level, and a strong narrow signal still shows)
                    double sum = 0;
                    for (var i = a; i < z; i++) sum += Math.Pow(10, row.Bins[i] / 10);
                    db = 10 * Math.Log10(sum / (z - a));
                }
                var u = Math.Clamp((db - (_floor + WaterfallBlackDb)) / Math.Max(10, DbRange - WaterfallBlackDb), 0, 1);
                _pixels[x] = _palette[(int)(u * 255)];
            }
            _waterfall.WritePixels(new Int32Rect(0, 0, width, rows), _pixels, width * 4, 0);
        }

        // ----- geometry -----
        private (Rect Graph, Rect Axis, Rect Waterfall) Layout()
        {
            var w = ActualWidth;
            var h = ActualHeight;
            if (View3D) return (new Rect(0, 0, w, 0), new Rect(0, h - AxisHeight, w, AxisHeight), new Rect(0, 0, w, Math.Max(1, h - AxisHeight)));
            var graphH = Math.Max(60, h * 0.36);
            return (new Rect(0, 0, w, graphH), new Rect(0, graphH, w, AxisHeight), new Rect(0, graphH + AxisHeight, w, Math.Max(1, h - graphH - AxisHeight)));
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth;
            var h = ActualHeight;
            dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));
            if (w < 60 || h < 100) return;

            var (graph, axis, wf) = Layout();
            var fullH = View3D ? axis.Top : h;
            var row = _last;

            // frequency grid + axis labels
            if (row != null)
            {
                var span = row.SampleRateHz / ZoomFactor;
                var low = row.CenterFrequencyHz - span / 2;
                var step = NiceStep(span / 8);
                var first = Math.Ceiling(low / step) * step;
                dc.DrawRectangle(AxisBack, null, axis);
                for (var f = first - step; f < low + span + step; f += step)
                {
                    for (var m = 0; m < 5; m++)                                    // minor ticks
                    {
                        var xm = (f + m * step / 5 - low) / span * w;
                        if (xm >= 0 && xm <= w) dc.DrawLine(TickPen, new Point(xm, axis.Top), new Point(xm, axis.Top + (m == 0 ? 7 : 3)));
                    }
                    var x = (f - low) / span * w;
                    if (x < 0 || x > w) continue;
                    var label = FormatMhz(f, step);
                    if (x + 3 + label.Length * 6.5 < w) Text(dc, label, x + 3, axis.Top + 5, 10.5, AxisText);
                }
                if (!View3D)
                {
                    // level scale on both sides: a line every 10 dB above the noise floor (relative, the display is not calibrated)
                    for (var db = 10; db < DbRange; db += 10)
                    {
                        var y = graph.Height - db / DbRange * graph.Height;
                        dc.DrawLine(GridPen, new Point(0, y), new Point(w, y));
                        Text(dc, "+" + db + " dB", 4, y - 12, 9.5, DbLabel);
                        var rl = "+" + db + " dB";
                        Text(dc, rl, w - rl.Length * 5.4 - 6, y - 12, 9.5, DbLabel);
                    }
                    DrawTrace(dc, row, graph);
                }
                else Draw3D(dc, wf);

                // marks of known channels: a thin line, and a label only where it fits. Labels go in the first of three rows whose
                // previous label has ended; a mark with no room keeps just its (dimmer) line, and its name shows when the mouse is near it.
                if (_markers != null && !View3D)
                {
                    const int lanes = 3;
                    var laneEnd = new double[lanes];
                    var lastLabel = "";
                    var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                    foreach (var m in _markers.Where(m => m.Hz >= low && m.Hz <= low + span).OrderBy(m => m.Hz))
                    {
                        var x = (m.Hz - low) / span * w;
                        var brush = m.Kind == 2 ? MarkNote : m.Kind == 1 ? MarkReported : MarkPlan;
                        var lane = -1;
                        if (m.Label.Length > 0 && m.Label != lastLabel)   // the same name again right after is shown once
                        {
                            var width = SDRCrew.Desktop.Infrastructure.TextCache.Get(m.Label, CultureInfo.CurrentUICulture, "Segoe UI", 9.5, brush, dpi).Width;
                            for (var i = 0; i < lanes; i++)
                                if (laneEnd[i] + 4 <= x && x + 2 + width < w) { lane = i; laneEnd[i] = x + 2 + width; break; }
                        }
                        lastLabel = m.Label;
                        var pen = new Pen(lane >= 0 ? brush : DimMark(brush), lane >= 0 ? (m.Kind == 0 ? 1 : 1.5) : 0.75);
                        dc.DrawLine(pen, new Point(x, graph.Top + 14), new Point(x, graph.Bottom));
                        if (lane >= 0) Text(dc, m.Label, x + 2, graph.Top + 14 + lane * 11, 9.5, brush);
                    }

                    // mouse near a mark: its full name(s) in a box, so nothing has to be read from the crowd
                    if (_hoverX >= 0)
                    {
                        var near = _markers.Where(m => m.Label.Length > 0 && m.Hz >= low && m.Hz <= low + span && Math.Abs((m.Hz - low) / span * w - _hoverX) <= 5)
                                           .Select(m => m.Label).Distinct().Take(6).ToList();
                        if (near.Count > 0)
                        {
                            var ft = new FormattedText(string.Join("\n", near), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, Brushes.White, dpi);
                            var bx = Math.Clamp(_hoverX + 10, 0, Math.Max(0, w - ft.Width - 12));
                            dc.DrawRoundedRectangle(TunedLabelFill, null, new Rect(bx, graph.Top + 18, ft.Width + 10, ft.Height + 6), 3, 3);
                            dc.DrawText(ft, new Point(bx + 5, graph.Top + 21));
                        }
                    }
                }
            }
            else
            {
                Text(dc, Res.Strings.Spectrum_StartHint, 16, 14, 13, Muted);
            }

            if (_waterfall != null && !View3D) dc.DrawImage(_waterfall, new Rect(wf.Left, wf.Top, wf.Width, Math.Min(wf.Height, _wfRows)));

            // demodulator passband
            if (row != null && PassbandHighHz > PassbandLowHz)
            {
                var span = row.SampleRateHz / ZoomFactor;
                var x0 = Math.Clamp(w / 2 + PassbandLowHz / span * w, 0, w);
                var x1 = Math.Clamp(w / 2 + PassbandHighHz / span * w, 0, w);
                dc.DrawRectangle(PassbandBrush, null, new Rect(x0, 0, Math.Max(1.5, x1 - x0), fullH));
            }

            // tuned-frequency marker + hover cursor
            dc.DrawLine(CenterPen, new Point(w / 2, 0), new Point(w / 2, fullH));
            if (row != null && TunedLabel.Length > 0)
            {
                var ft = SDRCrew.Desktop.Infrastructure.TextCache.Get(TunedLabel, CultureInfo.InvariantCulture, "Segoe UI Semibold", 11, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                var boxW = ft.Width + 12; var boxH = ft.Height + 6;
                var bx = Math.Clamp(w / 2 - boxW / 2, 0, w - boxW);
                dc.DrawRoundedRectangle(TunedLabelFill, null, new Rect(bx, 3, boxW, boxH), 3, 3);
                dc.DrawText(ft, new Point(bx + 6, 6));
            }
            if (_hoverX >= 0 && row != null)
            {
                dc.DrawLine(HoverPen, new Point(_hoverX, 0), new Point(_hoverX, fullH));
                var f = FrequencyAt(_hoverX);
                var label = (f / 1e6).ToString("0.0000", CultureInfo.InvariantCulture) + " MHz";
                // the hover readout changes with every mouse move: not worth caching
                dc.DrawText(new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip),
                    new Point(Math.Min(_hoverX + 8, w - 90), 4));
            }
        }

        private void DrawTrace(DrawingContext dc, SpectrumRow row, Rect graph)
        {
            var src = row.Smooth ?? row.Bins;
            var (start, count) = Visible(src.Length);
            // at most ~1.5 points per pixel: the highest bin of each group
            var points = Math.Max(2, Math.Min(count, (int)(graph.Width * 1.5)));
            var ys = new double[points];
            for (var i = 0; i < points; i++)
            {
                var a = start + i * count / points; var z = Math.Max(a + 1, start + (i + 1) * count / points);
                var m = double.MinValue;
                for (var k = a; k < z; k++) if (src[k] > m) m = src[k];
                ys[i] = graph.Height - ToUnit(m) * graph.Height;
            }
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                for (var i = 0; i < points; i++)
                {
                    var x = i / (double)(points - 1) * graph.Width;
                    if (i == 0) ctx.BeginFigure(new Point(x, ys[i]), true, true); else ctx.LineTo(new Point(x, ys[i]), true, false);
                }
                ctx.LineTo(new Point(graph.Width, graph.Height), false, false);
                ctx.LineTo(new Point(0, graph.Height), false, false);
            }
            g.Freeze();
            dc.DrawGeometry(_traceFill, null, g);

            var line = new StreamGeometry();
            using (var ctx = line.Open())
            {
                for (var i = 0; i < points; i++)
                {
                    var x = i / (double)(points - 1) * graph.Width;
                    if (i == 0) ctx.BeginFigure(new Point(x, ys[i]), false, false); else ctx.LineTo(new Point(x, ys[i]), true, true);
                }
            }
            line.Freeze();
            dc.DrawGeometry(null, _tracePen, line);
        }

        // 3D waterfall: the newest spectrum in front, older ones receding towards a horizon (narrower, lower, dimmer). Every row is a filled
        // silhouette (so the mountains hide what is behind them) with an outline coloured by the level, over a perspective floor grid.
        private void Draw3D(DrawingContext dc, Rect a)
        {
            if (_hist.Count == 0) return;
            const double depth = 0.50, shrink = 0.42, ampFall = 0.45;       // fraction of the height used by the depth, width lost at the back, height lost at the back
            var w = a.Width;
            var yFront = a.Bottom - 4;
            var yBack = a.Top + 10;
            var depthPx = (yFront - yBack) * depth;
            var ampMax = (yFront - yBack) * (1 - depth) * 0.95;

            // floor grid: lines to the horizon, and a line every 8 rows
            for (var k = 0; k <= 8; k++)
            {
                var fx = k / 8.0 - 0.5;
                dc.DrawLine(Grid3dPen, new Point(w / 2 + fx * w, yFront), new Point(w / 2 + fx * w * (1 - shrink), yFront - depthPx));
            }
            for (var r = 0; r <= HistRows; r += 8)
            {
                var pp = r / (double)(HistRows - 1); var sc = 1 - shrink * pp; var y = yFront - pp * depthPx;
                dc.DrawLine(Grid3dPen, new Point(w / 2 - w * sc / 2, y), new Point(w / 2 + w * sc / 2, y));
            }

            var pts = new Point[HistCols];
            for (var age = _hist.Count - 1; age >= 0; age--)                // oldest (back) first
            {
                var pp = age / (double)(HistRows - 1);
                var sc = 1 - shrink * pp;
                var baseY = yFront - pp * depthPx;
                var amp = ampMax * (1 - ampFall * pp);
                var row = _hist[age];
                for (var c = 0; c < HistCols; c++)
                    pts[c] = new Point(w / 2 + (c / (double)(HistCols - 1) - 0.5) * w * sc, baseY - row[c] * amp);

                var fillG = new StreamGeometry();
                using (var ctx = fillG.Open())
                {
                    ctx.BeginFigure(new Point(pts[0].X, baseY), true, true);
                    for (var c = 0; c < HistCols; c++) ctx.LineTo(pts[c], false, false);
                    ctx.LineTo(new Point(pts[HistCols - 1].X, baseY), false, false);
                }
                fillG.Freeze();
                dc.DrawGeometry(Occluder, null, fillG);

                var fade = Math.Min(3, (int)(pp * 4));
                var geos = new StreamGeometry?[8]; var ctxs = new StreamGeometryContext?[8];
                for (var c = 0; c < HistCols - 1; c++)
                {
                    var lv = Math.Clamp((int)((row[c] + row[c + 1]) * 0.5f * 8), 0, 7);
                    if (geos[lv] == null) { geos[lv] = new StreamGeometry(); ctxs[lv] = geos[lv]!.Open(); }
                    ctxs[lv]!.BeginFigure(pts[c], false, false);
                    ctxs[lv]!.LineTo(pts[c + 1], true, false);
                }
                for (var b = 0; b < 8; b++)
                    if (geos[b] != null) { ctxs[b]!.Close(); geos[b]!.Freeze(); dc.DrawGeometry(null, _pens3d[fade][b], geos[b]!); }
            }
        }

        private static double NiceStep(double raw)
        {
            var pow = Math.Pow(10, Math.Floor(Math.Log10(raw)));
            var f = raw / pow;
            return (f < 1.5 ? 1 : f < 3.5 ? 2 : f < 7.5 ? 5 : 10) * pow;
        }

        private static string FormatMhz(double hz, double step) =>
            (hz / 1e6).ToString(step >= 1e6 ? "0" : step >= 1e5 ? "0.0" : step >= 1e4 ? "0.00" : "0.000", CultureInfo.InvariantCulture);

        private static Brush DimMark(Brush b)
        {
            if (b is not SolidColorBrush s) return b;
            var d = new SolidColorBrush(Color.FromArgb(90, s.Color.R, s.Color.G, s.Color.B)); d.Freeze(); return d;
        }

        private void Text(DrawingContext dc, string s, double x, double y, double size, Brush brush)
        {
            var ft = SDRCrew.Desktop.Infrastructure.TextCache.Get(s, CultureInfo.CurrentUICulture, "Segoe UI", size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft, new Point(x, y));
        }

        // ----- interaction -----
        private long FrequencyAt(double x)
        {
            var row = _last!;
            var span = row.SampleRateHz / ZoomFactor;
            var hz = row.CenterFrequencyHz - span / 2 + Math.Clamp(x / ActualWidth, 0, 1) * span;
            if (_markers != null)
            {
                var near = _markers.OrderBy(m => Math.Abs(m.Hz - hz)).FirstOrDefault();
                if (near != null && Math.Abs(near.Hz - hz) / span * ActualWidth <= 5) return near.Hz;      // within 5 px of a known channel
            }
            var step = StepHz;
            if (step <= 0) return (long)Math.Round(hz);

            // Cap the snap grid at 1/20th of the currently visible span. At low/no zoom this never
            // kicks in (Step is normally far narrower than the whole visible band, so Math.Min just
            // keeps Step). Zoomed in a lot, though, Step itself can end up wider than the entire
            // visible width - every pixel then rounds to the very same frequency, making the display
            // look completely dead to the mouse (a real bug reported live: "non rispetta lo zoom").
            // Falling back to a finer grid only when needed keeps at least ~20 distinct positions
            // reachable across the width no matter how far zoomed in.
            // Zoomed in, the grid is much finer (1/200 of the visible span): dragging then follows the mouse almost freely
            // instead of jumping by whole steps ("si sposta di quanto vuole lui").
            var effectiveStep = Math.Max(1.0, Math.Min(step, span / (ZoomFactor > 1.05 ? 200 : 20)));
            return (long)Math.Round(Math.Round(hz / effectiveStep) * effectiveStep);
        }

        private void TuneFrom(MouseEventArgs e, bool force)
        {
            if (_last == null) return;
            var x = e.GetPosition(this).X;
            // Skip re-tuning from a screen position we already tuned from in this gesture. The
            // panadapter recentres on the tuned frequency after every retune, so calling this again
            // for the *same* pixel (mouse hasn't actually moved) would compute a *different*
            // frequency purely because the axis shifted underneath it - and would keep doing so for
            // as long as the button stayed down and new spectrum rows kept arriving. That real bug
            // made a single click that happened to straddle a row update (rows publish every ~100ms,
            // easily within a click's down-to-up time) look like several clicks' worth of frequency
            // advance: MouseDown tuned once, then MouseUp's forced final tune re-evaluated the exact
            // same pixel against the now-shifted centre and jumped again in the same direction.
            if (_lastTuneX >= 0 && Math.Abs(x - _lastTuneX) < 1) return;
            var now = DateTime.UtcNow;
            if (!force && (now - _lastTune).TotalMilliseconds < 150) return;
            _lastTune = now;
            _lastTuneX = x;
            TuneRequested?.Invoke(FrequencyAt(x));
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            _dragging = true;
            _lastTuneX = -1; // new gesture: always tune from a fresh click, wherever it lands
            CaptureMouse();
            TuneFrom(e, true);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            _hoverX = e.GetPosition(this).X;
            if (_dragging) TuneFrom(e, false);
            // a fast mouse sends 125+ moves a second: redraw at most about 60 times
            var now = Environment.TickCount64;
            if (now - _lastHoverDraw < 16) return;
            _lastHoverDraw = now;
            InvalidateVisual();
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            ReleaseMouseCapture();
            TuneFrom(e, true);
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            _hoverX = -1;
            InvalidateVisual();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            ZoomFactor = Math.Clamp(ZoomFactor * (e.Delta > 0 ? 1.4 : 1 / 1.4), 1, 16);
            e.Handled = true;
        }
    }
}
