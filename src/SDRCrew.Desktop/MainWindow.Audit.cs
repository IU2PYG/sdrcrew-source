using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SDRCrew.Desktop
{
    // Dev aid, off unless SDRCREW_AUDIT=<width>x<height>:<folder> is set. Resizes the window to that size (in WPF units: 1440x900 at 125% is 1152x720),
    // walks through every tab, and for each one writes a picture and a list of the controls that cannot be reached or read: cut off by the edge
    // of the window or of a panel with no scrollbar to reach them, or squeezed smaller than their content needs. Then it closes the program.
    public partial class MainWindow
    {
        private void StartLayoutAudit(string spec)
        {
            var colon = spec.IndexOf(':');
            var size = (colon > 0 ? spec[..colon] : spec).Split('x');
            var folder = colon > 0 ? spec[(colon + 1)..] : Path.Combine(Path.GetTempPath(), "sdrcrew_audit");
            Directory.CreateDirectory(folder);
            MinWidth = 300; MinHeight = 300;
            Width = double.Parse(size[0]); Height = double.Parse(size[1]);
            WindowStartupLocation = WindowStartupLocation.Manual; Left = 0; Top = 0;
            var report = new StringBuilder();
            // SDRCREW_AUDIT_ONLY=<key>: only that tab (one process per tab, so a tab that hangs does not stop the others)
            var only = Environment.GetEnvironmentVariable("SDRCREW_AUDIT_ONLY");
            var keys = string.IsNullOrEmpty(only) ? Tabs.Select(t => t.Key).ToArray() : new[] { only };
            var step = -1;
            var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(6) };
            timer.Tick += (_, __) =>
            {
                try
                {
                    if (step >= 0)
                    {
                        var before = report.Length;
                        Audit(keys[step], folder, report);
                        File.WriteAllText(Path.Combine(folder, keys[step] + ".txt"), report.ToString(before, report.Length - before));
                    }
                    step++;
                    if (step >= keys.Length)
                    {
                        timer.Stop();
                        File.WriteAllText(Path.Combine(folder, "report.txt"), report.ToString());
                        Environment.Exit(0);
                        return;
                    }
                    var i = Array.FindIndex(Tabs, t => t.Key == keys[step]);
                    if (i >= 0) TabStrip.SelectedIndex = i;
                    timer.Interval = TimeSpan.FromSeconds(5);
                }
                catch (Exception ex) { report.AppendLine("ERROR " + ex.Message); }
            };
            timer.Start();
        }

        private static bool IsInteractive(DependencyObject d) => d is ButtonBase or TextBox or ComboBox or Slider or PasswordBox or TabItem or ListBoxItem or MenuItem;

        private static string Describe(FrameworkElement el)
        {
            var text = el switch
            {
                ContentControl cc when cc.Content is string s => s,
                TextBox tb => tb.Text,
                _ => ""
            };
            if (text.Length > 30) text = text[..30];
            var name = string.IsNullOrEmpty(el.Name) ? "" : "#" + el.Name;
            return $"{el.GetType().Name}{name} \"{text}\"";
        }

        private void Audit(string key, string folder, StringBuilder report)
        {
            if (NativeHost.Content is not FrameworkElement root) return;
            // a picture of the whole window
            try
            {
                var w = (int)ActualWidth; var h = (int)ActualHeight;
                var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                bmp.Render((Visual)Content);
                var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
                using var f = File.Create(Path.Combine(folder, key + ".png")); enc.Save(f);
            }
            catch { }

            var host = NativeHost;
            var problems = new List<string>();
            var seen = new HashSet<string>();
            void Walk(DependencyObject d)
            {
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
                {
                    var c = VisualTreeHelper.GetChild(d, i);
                    if (c is FrameworkElement fe && IsInteractive(fe) && fe.IsVisible && fe.ActualWidth > 2 && fe.ActualHeight > 2)
                    {
                        var p = Check(fe, host);
                        if (p != null && seen.Add(p)) problems.Add(p);
                    }
                    Walk(c);
                }
            }
            Walk(root);
            report.AppendLine($"=== {key} ({problems.Count})");
            foreach (var p in problems) report.AppendLine("   " + p);
        }

        // null if the control can be reached and read; otherwise what is wrong with it
        private static string? Check(FrameworkElement el, FrameworkElement host)
        {
            Rect r;
            try { r = el.TransformToAncestor(host).TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight)); }
            catch { return null; }
            if (el.Name.StartsWith("PART_") || el is System.Windows.Controls.Primitives.DataGridColumnHeader || el is GridViewColumnHeader || el is RepeatButton) return null;
            var what = Describe(el);
            const double tol = 2;
            // squeezed: smaller than its content wants (text cut)
            if (el is ButtonBase && (el.DesiredSize.Width - el.Margin.Left - el.Margin.Right > el.RenderSize.Width + tol)) return $"{what}: squeezed ({el.RenderSize.Width:0} of {el.DesiredSize.Width:0} px wide)";
            var scrolled = false;
            for (DependencyObject? a = VisualTreeHelper.GetParent(el); a != null && !ReferenceEquals(a, host); a = VisualTreeHelper.GetParent(a))
            {
                if (a is ScrollViewer sv)
                {
                    var vp = new Rect(sv.TransformToAncestor(host).Transform(new Point(0, 0)), new Size(sv.ViewportWidth, sv.ViewportHeight));
                    if (r.Bottom > vp.Bottom + tol || r.Top < vp.Top - tol)
                    {
                        if (sv.ComputedVerticalScrollBarVisibility != Visibility.Visible) return $"{what}: below the visible area, NO vertical scrollbar";
                        scrolled = true;
                    }
                    if (r.Right > vp.Right + tol || r.Left < vp.Left - tol)
                    {
                        if (sv.ComputedHorizontalScrollBarVisibility != Visibility.Visible) return $"{what}: beyond the right edge, NO horizontal scrollbar";
                        scrolled = true;
                    }
                }
                else if (a is FrameworkElement fa && (fa.ClipToBounds || fa.DesiredSize.Width > fa.RenderSize.Width + tol || fa.DesiredSize.Height > fa.RenderSize.Height + tol))
                {
                    var ar = fa.TransformToAncestor(host).TransformBounds(new Rect(0, 0, fa.ActualWidth, fa.ActualHeight));
                    if (r.Right > ar.Right + tol || r.Bottom > ar.Bottom + tol) return $"{what}: cut by {fa.GetType().Name}{(string.IsNullOrEmpty(fa.Name) ? "" : "#" + fa.Name)}";
                }
            }
            if (!scrolled && (r.Right > host.ActualWidth + tol || r.Bottom > host.ActualHeight + tol)) return $"{what}: outside the window ({r.Right:0}x{r.Bottom:0} in {host.ActualWidth:0}x{host.ActualHeight:0})";
            return null;
        }
    }
}
