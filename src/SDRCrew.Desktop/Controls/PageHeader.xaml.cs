using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace SDRCrew.Desktop.Controls
{
    // Empty/null string -> Collapsed, anything else -> Visible (Subtitle/StatusText are optional: a tab
    // with nothing to say there, e.g. Info, just omits the text and the row collapses on its own).
    internal sealed class EmptyStringToVisibilityConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
            string.IsNullOrEmpty(value as string) ? Visibility.Collapsed : Visibility.Visible;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    /// <summary>
    /// The header bar every tab shows at its top: icon/emoji, title, subtitle, an optional status pill
    /// (dot + text) and an optional slot for action buttons on the right. Replaces the near-identical
    /// Border/DockPanel markup each view used to hand-roll on its own (confirmed byte-for-byte identical
    /// in shape across Kiwi/TETRA/Scanner/Pager/Info, diverging only by accident - different emoji,
    /// inconsistent localization, a different number of action buttons).
    /// </summary>
    public partial class PageHeader : UserControl
    {
        public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
            nameof(Icon), typeof(string), typeof(PageHeader), new PropertyMetadata("📡"));
        public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
            nameof(Title), typeof(string), typeof(PageHeader), new PropertyMetadata(""));
        public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
            nameof(Subtitle), typeof(string), typeof(PageHeader), new PropertyMetadata(""));
        public static readonly DependencyProperty StatusTextProperty = DependencyProperty.Register(
            nameof(StatusText), typeof(string), typeof(PageHeader), new PropertyMetadata(""));
        public static readonly DependencyProperty StatusBrushProperty = DependencyProperty.Register(
            nameof(StatusBrush), typeof(Brush), typeof(PageHeader));
        public static readonly DependencyProperty ActionsProperty = DependencyProperty.Register(
            nameof(Actions), typeof(object), typeof(PageHeader));

        public string Icon { get => (string)GetValue(IconProperty); set => SetValue(IconProperty, value); }
        public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
        public string Subtitle { get => (string)GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }
        public string StatusText { get => (string)GetValue(StatusTextProperty); set => SetValue(StatusTextProperty, value); }
        public Brush? StatusBrush { get => (Brush?)GetValue(StatusBrushProperty); set => SetValue(StatusBrushProperty, value); }

        /// <summary>Anything to show on the right before the status pill - typically a StackPanel of buttons.</summary>
        public object? Actions { get => GetValue(ActionsProperty); set => SetValue(ActionsProperty, value); }

        private bool _stacked;

        /// <summary>Right part beside the title when it fits; under it (a second row) when the window is too narrow for both.</summary>
        private void ArrangeParts()
        {
            if (Layout.ActualWidth < 10) return;
            RightPart.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var needed = RightPart.DesiredSize.Width + RightPart.Margin.Left + 230;    // 230: the least the icon and the title want
            var stack = needed > Layout.ActualWidth;
            if (stack == _stacked) return;
            _stacked = stack;
            if (stack)
            {
                Grid.SetRow(RightPart, 1); Grid.SetColumn(RightPart, 0); Grid.SetColumnSpan(RightPart, 2);
                RightPart.HorizontalAlignment = HorizontalAlignment.Left; RightPart.Margin = new Thickness(0, 8, 0, 0);
            }
            else
            {
                Grid.SetRow(RightPart, 0); Grid.SetColumn(RightPart, 1); Grid.SetColumnSpan(RightPart, 1);
                RightPart.HorizontalAlignment = HorizontalAlignment.Stretch; RightPart.Margin = new Thickness(12, 0, 0, 0);
            }
        }

        public PageHeader()
        {
            InitializeComponent();
            Layout.SizeChanged += (_, __) => ArrangeParts();
            RightPart.SizeChanged += (_, __) => ArrangeParts();
            Loaded += (_, __) => ArrangeParts();
            if (StatusBrush == null) StatusBrush = (Brush)FindResource("MutedBrush");
        }
    }
}
