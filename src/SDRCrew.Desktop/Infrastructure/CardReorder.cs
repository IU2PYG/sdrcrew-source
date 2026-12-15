using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SDRCrew.Web;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    // Lets the user move the cards of a tab's right-hand column up and down: every card gets a small "three dots" grip at its top-right
    // corner, dragged with the mouse. The order is remembered per tab (card_order.json) and "Ripristina ordine" (right-click on a grip) undoes it.
    //
    // Nothing in the views has to know about it: PanelState calls Apply() when a tab's view is shown. Each card is wrapped in a Grid that
    // also holds the grip, so the card itself (its bindings, its names) is untouched. PanelState keeps finding the open/closed state of a card by its
    // original position - OrderedChildren() hands it the children in that original order.
    public static class CardReorder
    {
        private static readonly string FilePath = Path.Combine(Rtl433SettingsStore.AppDataDir, "card_order.json");
        private static Dictionary<string, int[]>? _saved;

        private static readonly DependencyProperty OriginalIndexProperty = DependencyProperty.RegisterAttached("OriginalIndex", typeof(int), typeof(CardReorder), new PropertyMetadata(-1));
        private static readonly DependencyProperty PanelKeyProperty = DependencyProperty.RegisterAttached("PanelKey", typeof(string), typeof(CardReorder), new PropertyMetadata(null));

        private static Dictionary<string, int[]> Saved
        {
            get
            {
                if (_saved != null) return _saved;
                try { _saved = File.Exists(FilePath) ? JsonSerializer.Deserialize<Dictionary<string, int[]>>(File.ReadAllText(FilePath)) ?? new() : new(); }
                catch { _saved = new(); }
                return _saved;
            }
        }

        private static void Persist()
        {
            try { Directory.CreateDirectory(Rtl433SettingsStore.AppDataDir); File.WriteAllText(FilePath, JsonSerializer.Serialize(Saved)); } catch { /* best effort */ }
        }

        /// <summary>The visual children of <paramref name="parent"/> as PanelState must count them: a reordered column in its original order.</summary>
        public static IReadOnlyList<DependencyObject> OrderedChildren(DependencyObject parent)
        {
            var n = VisualTreeHelper.GetChildrenCount(parent);
            var list = new List<DependencyObject>(n);
            for (var i = 0; i < n; i++) list.Add(VisualTreeHelper.GetChild(parent, i));
            if (parent is not StackPanel || parent.GetValue(PanelKeyProperty) == null) return list;
            var slots = Enumerable.Range(0, list.Count).Where(i => (int)list[i].GetValue(OriginalIndexProperty) >= 0).ToList();
            var sorted = slots.Select(i => list[i]).OrderBy(c => (int)c.GetValue(OriginalIndexProperty)).ToList();
            for (var k = 0; k < slots.Count; k++) list[slots[k]] = sorted[k];
            return list;
        }

        /// <summary>Called once when a tab's view is shown.</summary>
        public static void Apply(FrameworkElement root)
        {
            if (root is not UserControl) return;
            foreach (var panel in FindPanels(root))
            {
                var key = root.GetType().FullName!;
                var cards = new List<(int Index, FrameworkElement Child)>();
                for (var i = 0; i < panel.Children.Count; i++)
                    if (panel.Children[i] is FrameworkElement fe && IsCard(fe)) cards.Add((i, fe));
                if (cards.Count < 2) continue;

                panel.SetValue(PanelKeyProperty, key);
                var wrappers = new List<Grid>();
                var original = 0;
                foreach (var (index, child) in cards)
                {
                    var wrapper = Wrap(panel, child, original++);
                    panel.Children.RemoveAt(index);           // the card leaves the panel first ...
                    panel.Children.Insert(index, wrapper);
                    wrapper.Children.Insert(0, child);        // ... and only then joins the wrapper (an element has one parent)
                    wrappers.Add(wrapper);
                }
                if (Saved.TryGetValue(key, out var order) && order.Length == wrappers.Count && order.OrderBy(x => x).SequenceEqual(Enumerable.Range(0, order.Length)))
                    Rearrange(panel, order.Select(o => wrappers[o]).ToList());
            }
        }

        private static IEnumerable<StackPanel> FindPanels(DependencyObject parent)
        {
            var n = VisualTreeHelper.GetChildrenCount(parent);
            for (var i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is ScrollViewer { Content: StackPanel sp } sv && Grid.GetColumn(sv) == 1 && sv.Parent is Grid) { yield return sp; continue; }
                if (child is UserControl) continue;   // a nested control is not part of this column
                foreach (var p in FindPanels(child)) yield return p;
            }
        }

        private static bool IsCard(FrameworkElement fe)
        {
            if (fe is Controls.MemoriesCard) return true;
            return fe is Border b && ReferenceEquals(b.Style, Application.Current.TryFindResource("Card"));
        }

        private static Grid Wrap(StackPanel panel, FrameworkElement card, int originalIndex)
        {
            var wrapper = new Grid { Margin = card.Margin };
            wrapper.SetValue(OriginalIndexProperty, originalIndex);
            card.Margin = new Thickness(0);
            // the card collapses itself when it has nothing to show: the wrapper (and its grip) must follow
            wrapper.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding(nameof(UIElement.Visibility)) { Source = card, Mode = System.Windows.Data.BindingMode.OneWay });

            var dots = new TextBlock { Text = "⋮", FontSize = 18, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            dots.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            var grip = new Border
            {
                Width = 22, Height = 28, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 6, 40, 0), Cursor = Cursors.SizeAll, Child = dots,
                ToolTip = Loc.T("Trascina per spostare questa scheda", "Drag to move this card"),
            };
            Panel.SetZIndex(grip, 10);
            var menu = new ContextMenu();
            var reset = new MenuItem { Header = Loc.T("Ripristina l'ordine originale", "Restore the original order") };
            reset.Click += (_, __) => ResetOrder(panel);
            menu.Items.Add(reset);
            grip.ContextMenu = menu;
            grip.MouseEnter += (_, __) => dots.SetResourceReference(TextBlock.ForegroundProperty, "OrangeBrush");
            grip.MouseLeave += (_, __) => dots.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            grip.MouseLeftButtonDown += (_, e) => { BeginDrag(panel, wrapper); e.Handled = true; };
            wrapper.Children.Add(grip);
            return wrapper;
        }

        private static List<Grid> Wrappers(StackPanel panel) => panel.Children.OfType<Grid>().Where(g => (int)g.GetValue(OriginalIndexProperty) >= 0).ToList();

        // puts the wrappers, in this order, into the places the wrappers already occupy (anything else in the panel stays where it is)
        private static void Rearrange(StackPanel panel, List<Grid> order)
        {
            var slots = new List<int>();
            for (var i = 0; i < panel.Children.Count; i++) if (panel.Children[i] is Grid g && order.Contains(g)) slots.Add(i);
            if (slots.Count != order.Count) return;
            var current = slots.Select(i => (Grid)panel.Children[i]).ToList();
            if (current.SequenceEqual(order)) return;
            foreach (var g in current) panel.Children.Remove(g);       // the slots (ascending) are free again: put the wrappers back in the new order
            for (var k = 0; k < slots.Count; k++) panel.Children.Insert(slots[k], order[k]);
        }

        private static void Save(StackPanel panel)
        {
            if (panel.GetValue(PanelKeyProperty) is not string key) return;
            Saved[key] = Wrappers(panel).Select(w => (int)w.GetValue(OriginalIndexProperty)).ToArray();
            Persist();
        }

        private static void ResetOrder(StackPanel panel)
        {
            Rearrange(panel, Wrappers(panel).OrderBy(w => (int)w.GetValue(OriginalIndexProperty)).ToList());
            if (panel.GetValue(PanelKeyProperty) is string key) { Saved.Remove(key); Persist(); }
        }

        // ---- dragging: the panel itself holds the mouse capture (it survives the grip being moved in the tree) ----
        private static void BeginDrag(StackPanel panel, Grid dragged)
        {
            if (!panel.CaptureMouse()) return;
            dragged.Opacity = 0.65;
            MouseEventHandler move = (_, e) => Move(panel, dragged, e.GetPosition(panel));
            MouseButtonEventHandler? up = null;
            MouseEventHandler? lost = null;
            void End()
            {
                panel.MouseMove -= move; panel.MouseLeftButtonUp -= up; panel.LostMouseCapture -= lost;
                dragged.Opacity = 1;
                if (panel.IsMouseCaptured) panel.ReleaseMouseCapture();
                Save(panel);
            }
            up = (_, __) => End();
            lost = (_, __) => End();
            panel.MouseMove += move; panel.MouseLeftButtonUp += up; panel.LostMouseCapture += lost;
        }

        private static void Move(StackPanel panel, Grid dragged, Point mouse)
        {
            // scroll the column when the card is dragged to its upper or lower edge
            if (panel.Parent is ScrollViewer sv)
            {
                var y = panel.TranslatePoint(mouse, sv).Y;
                if (y < 36) sv.ScrollToVerticalOffset(sv.VerticalOffset - 18);
                else if (y > sv.ViewportHeight - 36) sv.ScrollToVerticalOffset(sv.VerticalOffset + 18);
            }
            var order = Wrappers(panel).Where(w => w.Visibility == Visibility.Visible || ReferenceEquals(w, dragged)).ToList();
            var from = order.IndexOf(dragged);
            if (from < 0) return;
            var to = from;
            // move past a neighbour once the mouse is beyond the middle of it
            while (to > 0 && mouse.Y < Mid(panel, order[to - 1])) to--;
            while (to < order.Count - 1 && mouse.Y > Mid(panel, order[to + 1])) to++;
            if (to == from) return;
            order.RemoveAt(from); order.Insert(to, dragged);
            // hidden wrappers keep their relative place: rebuild the whole order from the visible one
            var all = Wrappers(panel);
            var hidden = all.Where(w => !order.Contains(w)).ToList();
            var full = new List<Grid>(order);
            foreach (var h in hidden)
            {
                var pos = all.IndexOf(h);
                full.Insert(Math.Min(pos, full.Count), h);
            }
            Rearrange(panel, full);
        }

        private static double Mid(StackPanel panel, Grid g) => g.TranslatePoint(new Point(0, g.ActualHeight / 2), panel).Y;
    }
}
