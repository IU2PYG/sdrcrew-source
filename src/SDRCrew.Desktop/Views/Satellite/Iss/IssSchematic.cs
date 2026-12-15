using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SDRCrew.Web.Services.Satellite.Iss;

namespace SDRCrew.Desktop.Views.Satellite.Iss
{
    /// <summary>
    /// A simplified, not-to-scale drawing of the station made of boxes (one per module or component, from the data file): click a box to select it, hover to see its name. The drawing is our own, so it
    /// carries no licence question; positions of the ports are indicative. Modules that are no longer on the station are not drawn.
    /// </summary>
    public sealed class IssSchematic : FrameworkElement
    {
        public static readonly DependencyProperty ModulesProperty = DependencyProperty.Register(nameof(Modules), typeof(IReadOnlyList<IssModule>), typeof(IssSchematic), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty SelectedIdProperty = DependencyProperty.Register(nameof(SelectedId), typeof(string), typeof(IssSchematic), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
        public IReadOnlyList<IssModule>? Modules { get => (IReadOnlyList<IssModule>?)GetValue(ModulesProperty); set => SetValue(ModulesProperty, value); }
        public string SelectedId { get => (string)GetValue(SelectedIdProperty); set => SetValue(SelectedIdProperty, value); }
        private const double SheetW = 1000, SheetH = 560; private string _hover = "";

        public IssSchematic() { Cursor = Cursors.Arrow; MinHeight = 200; }

        private (double Scale, double Ox, double Oy) Fit() { var s = Math.Min(ActualWidth / SheetW, ActualHeight / SheetH); return (s, (ActualWidth - SheetW * s) / 2, (ActualHeight - SheetH * s) / 2); }
        protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? SheetW : available.Width, Math.Min(double.IsInfinity(available.Width) ? SheetH : available.Width * SheetH / SheetW, 520));

        private static Color KindColor(string kind) => kind switch
        {
            "us" => Color.FromRgb(0x5B, 0x8D, 0xB8), "russian" => Color.FromRgb(0xB8, 0x7A, 0x5B), "esa" => Color.FromRgb(0x5B, 0xA8, 0x8D), "jaxa" => Color.FromRgb(0xB8, 0x5B, 0x8A),
            "node" => Color.FromRgb(0x7F, 0x9B, 0xB5), "truss" => Color.FromRgb(0x9A, 0xA4, 0xB2), "solar" => Color.FromRgb(0x3A, 0x45, 0x66), "radiator" => Color.FromRgb(0xD9, 0xDE, 0xE6),
            "robot" => Color.FromRgb(0xE0, 0xC0, 0x5A), "commercial" => Color.FromRgb(0x8F, 0x7F, 0xD0), _ => Color.FromRgb(0x80, 0x8A, 0x99),
        };

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth; var h = ActualHeight; if (w < 50 || h < 50) return;
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(70, 6, 12, 28)), null, new Rect(0, 0, w, h), 6, 6);
            var mods = Modules; if (mods == null) return; var (sc, ox, oy) = Fit();
            foreach (var m in mods.Where(m => m.Status != "removed" && m.W > 0))
            {
                var r = new Rect(ox + m.X * sc, oy + m.Y * sc, m.W * sc, m.H * sc); var c = KindColor(m.Kind); var sel = m.Id == SelectedId; var hov = m.Id == _hover;
                var fill = new SolidColorBrush(Color.FromArgb((byte)(m.Kind == "solar" ? 235 : 215), c.R, c.G, c.B));
                dc.DrawRoundedRectangle(fill, new Pen(sel ? Brushes.White : hov ? new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)) : new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), sel ? 2.5 : hov ? 2 : 0.7), r, 2, 2);
                if (m.Kind == "solar") { var lp = new Pen(new SolidColorBrush(Color.FromArgb(90, 240, 190, 80)), 0.8); for (var k = 1; k < 4; k++) dc.DrawLine(lp, new Point(r.X + r.Width * k / 4, r.Y), new Point(r.X + r.Width * k / 4, r.Bottom)); }
                if (m.Label.Length > 0 && r.Width > 22 && r.Height > 12)
                {
                    var ft = new FormattedText(m.Label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Semibold"), Math.Clamp(r.Height * 0.38, 8, 12), m.Kind == "radiator" ? Brushes.Black : Brushes.White, 1.0) { MaxTextWidth = Math.Max(10, r.Width - 2), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
                    dc.DrawText(ft, new Point(r.X + (r.Width - Math.Min(ft.Width, r.Width)) / 2, r.Y + (r.Height - ft.Height) / 2));
                }
            }
        }

        private IssModule? HitTest(Point p)
        {
            var mods = Modules; if (mods == null) return null; var (sc, ox, oy) = Fit();
            for (var i = mods.Count - 1; i >= 0; i--) { var m = mods[i]; if (m.Status == "removed" || m.W <= 0) continue; if (new Rect(ox + m.X * sc, oy + m.Y * sc, m.W * sc, m.H * sc).Contains(p)) return m; }
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var m = HitTest(e.GetPosition(this)); var id = m?.Id ?? ""; if (id == _hover) return; _hover = id; Cursor = m != null ? Cursors.Hand : Cursors.Arrow; ToolTip = m?.Name; InvalidateVisual();
        }
        protected override void OnMouseLeave(MouseEventArgs e) { _hover = ""; Cursor = Cursors.Arrow; InvalidateVisual(); }
        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { var m = HitTest(e.GetPosition(this)); if (m != null) SelectedId = m.Id; e.Handled = m != null; }
    }
}
