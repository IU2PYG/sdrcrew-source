using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;

namespace SDRCrew.Desktop.Controls
{
    // A thin handle under a panel: dragging it up or down changes the height of Target (Height, or MaxHeight when
    // UseMaxHeight is set - for panels that are normally as tall as their content and only need a larger or smaller cap).
    public class HeightGrip : Thumb
    {
        public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(nameof(Target), typeof(FrameworkElement), typeof(HeightGrip));

        private const string TemplateXaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='{x:Type Thumb}' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>" +
            "<Border Background='Transparent' Height='14'>" +
            "<Border Width='44' Height='4' CornerRadius='2' HorizontalAlignment='Center' VerticalAlignment='Center' Background='{DynamicResource BorderBrush2}' />" +
            "</Border></ControlTemplate>";

        public HeightGrip()
        {
            Template = (ControlTemplate)XamlReader.Parse(TemplateXaml);
            Cursor = Cursors.SizeNS;
            ToolTip = SDRCrew.Web.Loc.T("Trascina per ridimensionare", "Drag to resize");
            DragDelta += OnDrag;
        }

        public FrameworkElement? Target { get => (FrameworkElement?)GetValue(TargetProperty); set => SetValue(TargetProperty, value); }
        public bool UseMaxHeight { get; set; }
        public double MinSize { get; set; } = 100;
        public double MaxSize { get; set; } = 900;

        private void OnDrag(object sender, DragDeltaEventArgs e)
        {
            if (Target is not { } t) return;
            var current = UseMaxHeight
                ? (double.IsInfinity(t.MaxHeight) ? t.ActualHeight : Math.Min(t.MaxHeight, Math.Max(t.ActualHeight, 1)))
                : (double.IsNaN(t.Height) ? t.ActualHeight : t.Height);
            // when the content is shorter than its cap, start from what is on screen so the handle follows the mouse
            if (UseMaxHeight && t.ActualHeight > 0 && t.ActualHeight < current) current = Math.Max(t.ActualHeight, MinSize);
            var next = Math.Clamp(current + e.VerticalChange, MinSize, MaxSize);
            if (UseMaxHeight) t.MaxHeight = next; else t.Height = next;
        }
    }
}
