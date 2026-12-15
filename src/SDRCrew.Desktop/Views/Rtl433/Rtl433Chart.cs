using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using SDRCrew.Web.Services.Rtl433;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Rtl433
{
    // "Andamento" chart: the same design as the earlier web dashboard - the chosen time range is cut
    // into 24 buckets, the first series with data (temperature, else humidity, rain, RSSI) is drawn as
    // bars, a second series is overlaid as a line on its own right-hand scale.
    public class Rtl433Chart : FrameworkElement
    {
        private const int BucketCount = 24;

        private sealed record Field(string Label, string Unit, Func<HistoryPoint, double?> Get, Color Color, string Format);

        private static readonly Field[] Fields =
        {
            new(SDRCrew.Web.Loc.T("Temperatura", "Temperature"), "°C", p => p.TemperatureC, Color.FromRgb(0xf5, 0xa6, 0x23), "0.0"),
            new(SDRCrew.Web.Loc.T("Umidità", "Humidity"), "%", p => p.Humidity, Color.FromRgb(0x4d, 0xa6, 0xff), "0"),
            new(SDRCrew.Web.Loc.T("Pioggia", "Rain"), "mm", p => p.RainMm, Color.FromRgb(0x4d, 0xa6, 0xff), "0.0"),
            new("RSSI", "dB", p => p.Rssi, Color.FromRgb(0x22, 0xd3, 0xee), "0.0"),
        };

        private static readonly Brush MutedBrush = new SolidColorBrush(Color.FromRgb(0x84, 0x94, 0xac));
        private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(0x26, 0x33, 0x49)), 1);

        public static readonly DependencyProperty HistoryProperty = DependencyProperty.Register(
            nameof(History), typeof(IReadOnlyList<HistoryPoint>), typeof(Rtl433Chart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty RangeHoursProperty = DependencyProperty.Register(
            nameof(RangeHours), typeof(double), typeof(Rtl433Chart),
            new FrameworkPropertyMetadata(24d, FrameworkPropertyMetadataOptions.AffectsRender));

        public IReadOnlyList<HistoryPoint>? History
        {
            get => (IReadOnlyList<HistoryPoint>?)GetValue(HistoryProperty);
            set => SetValue(HistoryProperty, value);
        }

        public double RangeHours
        {
            get => (double)GetValue(RangeHoursProperty);
            set => SetValue(RangeHoursProperty, value);
        }

        protected override Size MeasureOverride(Size availableSize) =>
            new(double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width, 240);

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth;
            var h = ActualHeight;
            if (w < 80 || h < 60) return;

            var now = DateTime.Now;
            var t1 = now;
            var t0 = now - TimeSpan.FromHours(RangeHours);
            var points = (History ?? Array.Empty<HistoryPoint>()).Where(p => p.Time >= t0).ToList();

            if (points.Count < 2)
            {
                Center(dc, Res.Strings.Rtl433_ChartNotEnoughData, w, h);
                return;
            }

            var primary = Fields.FirstOrDefault(f => points.Any(p => f.Get(p) != null));
            if (primary == null)
            {
                Center(dc, Res.Strings.Rtl433_ChartEmptyText, w, h);
                return;
            }
            var secondary = Fields.FirstOrDefault(f => f != primary && points.Any(p => f.Get(p) != null));

            const double padT = 12, padB = 44;
            const double padL = 46;
            var padR = secondary != null ? 46d : 16d;
            var plotW = w - padL - padR;
            var plotH = h - padT - padB;
            var plotBottom = padT + plotH;

            var bucketSpan = (t1 - t0).TotalMilliseconds / BucketCount;
            var buckets = Enumerable.Range(0, BucketCount).Select(_ => (P: new List<double>(), S: new List<double>())).ToArray();
            foreach (var p in points)
            {
                var idx = (int)Math.Floor((p.Time - t0).TotalMilliseconds / bucketSpan);
                idx = Math.Clamp(idx, 0, BucketCount - 1);
                var pv = primary.Get(p);
                if (pv != null) buckets[idx].P.Add(pv.Value);
                var sv = secondary?.Get(p);
                if (sv != null) buckets[idx].S.Add(sv.Value);
            }
            double? Avg(List<double> l) => l.Count == 0 ? null : l.Average();
            var bucketed = buckets.Select(b => (P: Avg(b.P), S: Avg(b.S))).ToArray();

            var pVals = bucketed.Where(b => b.P != null).Select(b => b.P!.Value).ToList();
            var pMin = pVals.Min();
            var pMax = pVals.Max();
            if (pMin == pMax) { pMin -= 1; pMax += 1; }
            double YOf(double v, double min, double max) => padT + (1 - (v - min) / (max - min)) * plotH;

            // gridlines + primary axis labels (max / min)
            for (var i = 0; i <= 4; i++)
            {
                var y = padT + i / 4d * plotH;
                dc.DrawLine(GridPen, new Point(padL, y), new Point(w - padR, y));
            }
            Label(dc, Fmt(primary, pMax), padL - 6, padT - 6, TextAlignment.Right);
            Label(dc, Fmt(primary, pMin), padL - 6, plotBottom - 6, TextAlignment.Right);

            // bars
            const double gap = 3;
            var slot = plotW / BucketCount;
            var barW = Math.Max(slot - gap, 1);
            var barBrush = new SolidColorBrush(primary.Color) { Opacity = 0.85 };
            for (var i = 0; i < BucketCount; i++)
            {
                if (bucketed[i].P is not double v) continue;
                var x = padL + i * slot + gap / 2;
                var y = YOf(v, pMin, pMax);
                var bh = Math.Max(plotBottom - y, 2);
                dc.DrawRoundedRectangle(barBrush, null, new Rect(x, y, barW, bh), 2, 2);
            }

            // secondary series as an overlaid line on its own scale
            if (secondary != null)
            {
                var sVals = bucketed.Where(b => b.S != null).Select(b => b.S!.Value).ToList();
                if (sVals.Count >= 2)
                {
                    var sMin = sVals.Min();
                    var sMax = sVals.Max();
                    if (sMin == sMax) { sMin -= 1; sMax += 1; }
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        var started = false;
                        for (var i = 0; i < BucketCount; i++)
                        {
                            if (bucketed[i].S is not double sv) continue;
                            var pt = new Point(padL + (i + 0.5) * slot, YOf(sv, sMin, sMax));
                            if (!started) { ctx.BeginFigure(pt, false, false); started = true; }
                            else ctx.LineTo(pt, true, true);
                        }
                    }
                    geo.Freeze();
                    dc.DrawGeometry(null, new Pen(new SolidColorBrush(secondary.Color), 2)
                    {
                        StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round,
                    }, geo);
                    Label(dc, Fmt(secondary, sMax), w - padR + 6, padT - 6, TextAlignment.Left);
                    Label(dc, Fmt(secondary, sMin), w - padR + 6, plotBottom - 6, TextAlignment.Left);
                }
            }

            // x-axis time labels (start / mid / end)
            string T(DateTime t) => t.ToString("dd/MM HH:mm", CultureInfo.GetCultureInfo("it-IT"));
            Label(dc, T(t0), padL, plotBottom + 6, TextAlignment.Left);
            Label(dc, T(t0 + (t1 - t0) / 2), padL + plotW / 2, plotBottom + 6, TextAlignment.Center);
            Label(dc, T(t1), w - padR, plotBottom + 6, TextAlignment.Right);

            // legend
            var legend = $"■ {primary.Label}" + (secondary != null ? $"     ━ {secondary.Label}" : "");
            var lf = Text(legend, 12, MutedBrush);
            dc.DrawText(lf, new Point((w - lf.Width) / 2, h - 18));
        }

        private static string Fmt(Field f, double v) =>
            v.ToString(f.Format, CultureInfo.InvariantCulture) + f.Unit;

        private void Center(DrawingContext dc, string message, double w, double h)
        {
            var ft = Text(message, 13, MutedBrush);
            dc.DrawText(ft, new Point((w - ft.Width) / 2, (h - ft.Height) / 2));
        }

        private void Label(DrawingContext dc, string text, double x, double y, TextAlignment align)
        {
            var ft = Text(text, 10.5, MutedBrush);
            var left = align switch
            {
                TextAlignment.Right => x - ft.Width,
                TextAlignment.Center => x - ft.Width / 2,
                _ => x,
            };
            dc.DrawText(ft, new Point(left, y));
        }

        private FormattedText Text(string s, double size, Brush brush) =>
            new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }
}
