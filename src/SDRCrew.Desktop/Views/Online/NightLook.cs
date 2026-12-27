using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using ModernWpf.Controls.Primitives;
using SDRCrew.Web.Services.Online;

namespace SDRCrew.Desktop.Views.Online
{
    // the colour of a band, for its name in the tables
    public sealed class BandTint : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => new SolidColorBrush((value as string ?? "") switch
        {
            "160m" or "80m" or "60m" => Color.FromRgb(165, 180, 252), "40m" => Color.FromRgb(125, 211, 252), "30m" => Color.FromRgb(94, 234, 212),
            "20m" => Color.FromRgb(253, 211, 77), "17m" => Color.FromRgb(253, 186, 116), "15m" => Color.FromRgb(249, 168, 212),
            "12m" or "10m" => Color.FromRgb(253, 164, 175), "6m" or "4m" or "2m" or "70cm" => Color.FromRgb(190, 242, 100), _ => Color.FromRgb(203, 213, 245),
        });

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    // the colour of a mode, for its little badge
    public sealed class ModeTint : IValueConverter
    {
        public byte Alpha { get; set; } = 255;

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (string.IsNullOrEmpty(value as string)) return Brushes.Transparent;
            var c = (value as string ?? "") switch
            {
                "SSB" or "USB" or "LSB" => Color.FromRgb(249, 115, 22), "CW" => Color.FromRgb(34, 197, 94), "FT8" => Color.FromRgb(59, 130, 246),
                "FT4" => Color.FromRgb(99, 102, 241), "RTTY" or "PSK31" => Color.FromRgb(20, 184, 166), "FM" or "AM" => Color.FromRgb(168, 85, 247),
                _ => Color.FromRgb(100, 116, 180),
            };
            return new SolidColorBrush(Color.FromArgb(Alpha, c.R, c.G, c.B));
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    public static class NightControls
    {
        // text boxes, lists and check boxes with soft corners on a see-through blue
        public static T Soft<T>(this T control) where T : Control
        {
            ControlHelper.SetCornerRadius(control, new CornerRadius(9));
            if (control is not CheckBox)
            {
                control.Background = new SolidColorBrush(Color.FromArgb(150, 32, 40, 96));
                control.BorderBrush = new SolidColorBrush(Color.FromArgb(170, 99, 115, 200));
                control.BorderThickness = new Thickness(1);
            }
            return control;
        }

        // a rounded see-through card with a coloured edge
        public static Border Glass(UIElement child, Color edge, Thickness margin, Thickness padding) => new()
        {
            Child = child, Margin = margin, Padding = padding, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, edge.R, edge.G, edge.B)),
            Background = new LinearGradientBrush(Color.FromArgb(215, 26, 31, 78), Color.FromArgb(190, 15, 17, 48), 90),
        };

        public static DataGridTextColumn BandColumn(string header, string path, double width)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding(path) { Converter = new BandTint() }));
            style.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold));
            return new DataGridTextColumn { Header = header, Binding = new Binding(path), ElementStyle = style, Width = new DataGridLength(width) };
        }

        // six colours in turn, and no sideways scrolling
        public static void Stripes(this DataGrid grid)
        {
            grid.AlternationCount = 6;
            grid.RowHeight = 30;
            grid.Margin = new Thickness(8, 4, 8, 4);
            ScrollViewer.SetHorizontalScrollBarVisibility(grid, ScrollBarVisibility.Disabled);
        }

        // the column with the mode as a coloured badge
        public static DataGridTemplateColumn ModeColumn(string header, string path, double width)
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding(path));
            text.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            text.SetValue(TextBlock.FontSizeProperty, 12d);
            text.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            var badge = new FrameworkElementFactory(typeof(Border));
            badge.SetBinding(Border.BackgroundProperty, new Binding(path) { Converter = new ModeTint { Alpha = 110 } });
            badge.SetBinding(Border.BorderBrushProperty, new Binding(path) { Converter = new ModeTint() });
            badge.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            badge.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            badge.SetValue(Border.PaddingProperty, new Thickness(2, 1, 2, 1));
            badge.SetValue(FrameworkElement.MinWidthProperty, 44d);
            badge.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            badge.AppendChild(text);
            return new DataGridTemplateColumn { Header = header, CellTemplate = new DataTemplate { VisualTree = badge }, Width = new DataGridLength(width) };
        }
    }
}
