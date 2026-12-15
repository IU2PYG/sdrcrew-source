using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace SDRCrew.Desktop.Controls
{
    // A small colour chooser: a swatch button that opens a palette of ready colours plus a box for any #RRGGBB value.
    public class ColorSwatchPicker : Button
    {
        private static readonly string[] Palette =
        {
            "#000000", "#14120E", "#3A3A3A", "#6B6B6B", "#A0A0A0", "#D8D8D8", "#FFFFFF", "#F3EAD2",
            "#E01010", "#B32A1E", "#FF6A00", "#FFB000", "#F5E050", "#9ACD32", "#2ECC71", "#00A86B",
            "#00C8C8", "#1E90FF", "#2B4BB5", "#6A3FD0", "#B040C0", "#FF69B4", "#8B5A2B", "#1B2A41",
        };

        public static readonly DependencyProperty ColorProperty = DependencyProperty.Register(
            nameof(Color), typeof(Color), typeof(ColorSwatchPicker),
            new FrameworkPropertyMetadata(Colors.Black, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((ColorSwatchPicker)d).Refresh()));

        public Color Color { get => (Color)GetValue(ColorProperty); set => SetValue(ColorProperty, value); }

        private readonly Border _swatch = new() { Width = 34, Height = 18, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1) };
        private readonly TextBlock _hex = new() { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
        private readonly Popup _popup = new() { StaysOpen = false, Placement = PlacementMode.Bottom, AllowsTransparency = true };
        private readonly TextBox _box = new() { Width = 90, FontFamily = new FontFamily("Consolas"), FontSize = 12, MaxLength = 9 };

        public ColorSwatchPicker()
        {
            Padding = new Thickness(6, 4, 6, 4);
            HorizontalContentAlignment = HorizontalAlignment.Left;
            _swatch.SetResourceReference(Border.BorderBrushProperty, "MutedBrush");
            _hex.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_swatch);
            row.Children.Add(_hex);
            Content = row;

            var wrap = new WrapPanel { Width = 8 * 30 };
            foreach (var hex in Palette)
            {
                var c = (Color)ColorConverter.ConvertFromString(hex);
                var cell = new Border { Width = 24, Height = 24, Margin = new Thickness(3), CornerRadius = new CornerRadius(3),
                    Background = new SolidColorBrush(c), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Cursor = Cursors.Hand, ToolTip = hex };
                cell.MouseLeftButtonUp += (_, __) => { Color = c; _popup.IsOpen = false; };
                wrap.Children.Add(cell);
            }
            var apply = new Button { Content = "OK", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2) };
            apply.Click += (_, __) => Commit();
            _box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
            var entry = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(3, 6, 3, 0) };
            entry.Children.Add(_box);
            entry.Children.Add(apply);

            var panel = new StackPanel { Margin = new Thickness(8) };
            panel.Children.Add(wrap);
            panel.Children.Add(entry);
            var frame = new Border { Child = panel, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 4, 0, 0) };
            frame.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
            frame.SetResourceReference(Border.BorderBrushProperty, "MutedBrush");
            _popup.Child = frame;
            _popup.PlacementTarget = this;

            Click += (_, __) => { _box.Text = ToHex(Color); _popup.IsOpen = true; };
            Refresh();
        }

        private void Commit()
        {
            var t = _box.Text.Trim();
            if (!t.StartsWith("#")) t = "#" + t;
            try { Color = (Color)ColorConverter.ConvertFromString(t); _popup.IsOpen = false; }
            catch { /* not a colour: leave the box open */ }
        }

        private void Refresh()
        {
            _swatch.Background = new SolidColorBrush(Color);
            _hex.Text = ToHex(Color);
        }

        public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        public static Color Parse(string? hex, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            try { var c = (Color)ColorConverter.ConvertFromString(hex); return Color.FromRgb(c.R, c.G, c.B); }
            catch { return fallback; }
        }
    }
}
