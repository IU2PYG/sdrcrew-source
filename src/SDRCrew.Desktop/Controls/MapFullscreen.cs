using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SDRCrew.Web;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>
    /// The full screen button of every map (top left corner). It shows the map on the whole screen: the panel that holds it (map, buttons, card of the selection) is moved into a borderless maximised window and put back
    /// where it was when that window closes (the button again, Esc or F11).
    /// </summary>
    internal static class MapFullscreen
    {
        private static Window? _window;
        private static FrameworkElement? _hover;

        // the button, in the map's own coordinates: the other corners hold zoom, fit, the card of the selection and the attribution
        private static readonly Rect Button = new(8, 8, 30, 30);

        private static bool IsOpen(FrameworkElement map) => _window != null && Window.GetWindow(map) == _window;

        /// <summary>Takes the clicks and the pointer on the button before the map sees them. The map also calls <see cref="Draw"/> at the end of its OnRender.</summary>
        public static void Attach(FrameworkElement map)
        {
            map.PreviewMouseLeftButtonDown += (_, e) => { if (Button.Contains(e.GetPosition(map))) { e.Handled = true; _hover = null; map.ToolTip = null; Toggle(map); } };
            map.PreviewMouseLeftButtonUp += (_, e) => { if (!map.IsMouseCaptured && Button.Contains(e.GetPosition(map))) e.Handled = true; };
            map.PreviewMouseMove += (_, e) =>
            {
                var over = !map.IsMouseCaptured && Button.Contains(e.GetPosition(map));
                if (over) { e.Handled = true; map.Cursor = Cursors.Hand; }
                if (over == (_hover == map)) return;
                _hover = over ? map : null;
                map.ToolTip = over ? Hint(IsOpen(map)) : null;
                if (!over) map.ClearValue(FrameworkElement.CursorProperty);
                map.InvalidateVisual();
            };
            map.MouseLeave += (_, __) => { if (_hover == map) { _hover = null; map.ToolTip = null; map.ClearValue(FrameworkElement.CursorProperty); map.InvalidateVisual(); } };
        }

        public static void Draw(FrameworkElement map, DrawingContext dc)
        {
            var hover = _hover == map;
            var accent = new SolidColorBrush(Color.FromRgb(0x3b, 0x9e, 0xff));
            var light = new SolidColorBrush(Color.FromRgb(0xf1, 0xf5, 0xf9));
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0xd0, 0x0b, 0x12, 0x20)), new Pen(hover ? accent : new SolidColorBrush(Color.FromRgb(0x9c, 0xa8, 0xbb)), 1.2), Button, 6, 6);
            var open = IsOpen(map);
            // four corners: pointing out to enlarge, pointing in to go back
            var pen = new Pen(hover ? accent : light, 2);
            var c = new Point(Button.X + Button.Width / 2, Button.Y + Button.Height / 2);
            foreach (var (sx, sy) in new[] { (-1, -1), (1, -1), (-1, 1), (1, 1) })
            {
                var d = open ? 3 : 8; var arm = open ? 5 : -5;
                var k = new Point(c.X + d * sx, c.Y + d * sy);
                dc.DrawLine(pen, k, new Point(k.X + arm * sx, k.Y));
                dc.DrawLine(pen, k, new Point(k.X, k.Y + arm * sy));
            }
        }

        private static void Toggle(FrameworkElement map)
        {
            if (_window != null) { _window.Close(); return; }
            if (map.Parent is not FrameworkElement panel) return;
            var owner = Window.GetWindow(map);
            var parent = panel.Parent;
            var index = 0;
            if (parent is Panel p) index = p.Children.IndexOf(panel);
            else if (parent is not Decorator) return;

            var window = new Window
            {
                Title = "SDRCrew", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
                DataContext = panel.DataContext,
            };
            window.SetResourceReference(Control.BackgroundProperty, "BgBrush");
            window.SetResourceReference(Control.ForegroundProperty, "TextBrush");
            if (owner != null)
            {
                window.Owner = owner;
                window.Icon = owner.Icon;
                // open it on the screen where the program is, then maximise
                var at = owner.PointToScreen(new Point(0, 0));
                if (PresentationSource.FromVisual(owner)?.CompositionTarget is { } target) at = target.TransformFromDevice.Transform(at);
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = at.X; window.Top = at.Y; window.Width = 800; window.Height = 600;
            }

            var height = map.Height; var maxHeight = map.MaxHeight;
            if (parent is Panel from) from.Children.RemoveAt(index); else ((Decorator)parent).Child = null;
            window.Content = panel;
            map.Height = double.NaN; map.MaxHeight = double.PositiveInfinity;
            window.PreviewKeyDown += (_, e) => { if (e.Key is Key.Escape or Key.F11) { e.Handled = true; window.Close(); } };
            window.Closed += (_, __) =>
            {
                window.Content = null;
                map.Height = height; map.MaxHeight = maxHeight;
                if (parent is Panel back) back.Children.Insert(index, panel); else ((Decorator)parent).Child = panel;
                _window = null;
                map.InvalidateVisual();
                owner?.Activate();
            };
            _window = window;
            window.Show();
            window.WindowState = WindowState.Maximized;
            map.Focus();
        }

        private static string Hint(bool open) => open
            ? Loc.T("Torna alla finestra (Esc)", "Back to the window (Esc)")
            : Loc.T("Mappa a schermo intero", "Map full screen");
    }
}
