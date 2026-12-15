using System;
using System.Windows;
using System.Windows.Controls;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>
    /// The page header of the tabs: two children, the title block (first) and the status + buttons (second). Side by side when they fit; when the window is too
    /// narrow for both, the second one goes under the first (it used to run off the right edge, hiding the Start/Stop buttons at 1440x900 with the display scaled).
    /// </summary>
    public sealed class ResponsiveHeaderPanel : Panel
    {
        private const double MinLeft = 230, Gap = 12, RowGap = 8;
        private bool _stacked;

        protected override Size MeasureOverride(Size available)
        {
            if (InternalChildren.Count < 2)
            {
                var one = new Size(0, 0);
                foreach (UIElement c in InternalChildren) { c.Measure(available); one = new Size(Math.Max(one.Width, c.DesiredSize.Width), Math.Max(one.Height, c.DesiredSize.Height)); }
                return one;
            }
            var left = InternalChildren[0]; var right = InternalChildren[1];
            left.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            right.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var width = double.IsInfinity(available.Width) ? left.DesiredSize.Width + Gap + right.DesiredSize.Width : available.Width;
            _stacked = right.DesiredSize.Width + Gap + Math.Min(MinLeft, left.DesiredSize.Width) > width;
            return _stacked
                ? new Size(width, left.DesiredSize.Height + RowGap + right.DesiredSize.Height)
                : new Size(width, Math.Max(left.DesiredSize.Height, right.DesiredSize.Height));
        }

        protected override Size ArrangeOverride(Size final)
        {
            if (InternalChildren.Count < 2)
            {
                foreach (UIElement c in InternalChildren) c.Arrange(new Rect(0, 0, final.Width, final.Height));
                return final;
            }
            var left = InternalChildren[0]; var right = InternalChildren[1];
            if (_stacked)
            {
                left.Arrange(new Rect(0, 0, final.Width, left.DesiredSize.Height));
                right.Arrange(new Rect(0, left.DesiredSize.Height + RowGap, Math.Min(right.DesiredSize.Width, final.Width), right.DesiredSize.Height));
            }
            else
            {
                var rw = Math.Min(right.DesiredSize.Width, final.Width);
                right.Arrange(new Rect(final.Width - rw, (final.Height - right.DesiredSize.Height) / 2, rw, right.DesiredSize.Height));
                left.Arrange(new Rect(0, (final.Height - left.DesiredSize.Height) / 2, Math.Max(0, final.Width - rw - Gap), left.DesiredSize.Height));
            }
            return final;
        }
    }
}
