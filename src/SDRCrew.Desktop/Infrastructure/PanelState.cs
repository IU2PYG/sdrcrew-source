using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    // Remembers which collapsible panels (the cards with the arrow, and the menu groups) the user left open. On a brand-new profile every
    // panel starts collapsed; from then on each one comes back exactly as it was left. The state is saved at every change.
    //
    // Nothing in the views has to know about it: one class handler on Expander restores/saves them all. A panel is identified by the
    // tab (or dialog) it belongs to plus its position among that tab's expanders - not by its title, which changes with the language.
    public static class PanelState
    {
        private static readonly string FilePath = Path.Combine(Rtl433SettingsStore.AppDataDir, "panels.json");
        private static Dictionary<string, bool> _state = new();
        private static bool _installed;
        private static bool _applying;

        private static readonly DependencyProperty RestoredProperty =
            DependencyProperty.RegisterAttached("Restored", typeof(bool), typeof(PanelState), new PropertyMetadata(false));

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            try { if (File.Exists(FilePath)) _state = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(FilePath)) ?? new(); }
            catch { _state = new(); }
            MigrateAudioCardOrder();
            MigratePassbandCards();
            EventManager.RegisterClassHandler(typeof(UserControl), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnRootLoaded));
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnRootLoaded));
            EventManager.RegisterClassHandler(typeof(Expander), Expander.ExpandedEvent, new RoutedEventHandler(OnChanged));
            EventManager.RegisterClassHandler(typeof(Expander), Expander.CollapsedEvent, new RoutedEventHandler(OnChanged));
        }

        private static void MigrateAudioCardOrder()
        {
            if (_state.ContainsKey(PanelLayoutMigration.AudioOrderMarker)) return;
            if (_state.Count > 0) _state = PanelLayoutMigration.RemapAudioCardOrder(_state);   // a brand-new profile has nothing to convert
            _state[PanelLayoutMigration.AudioOrderMarker] = true;
            try { Directory.CreateDirectory(Rtl433SettingsStore.AppDataDir); File.WriteAllText(FilePath, JsonSerializer.Serialize(_state)); } catch { /* best effort */ }
        }

        private static void MigratePassbandCards()
        {
            if (_state.ContainsKey(PanelLayoutMigration.PassbandCardsMarker)) return;
            if (_state.Count > 1) _state = PanelLayoutMigration.RemapPassbandCards(_state);   // a brand-new profile (only the audio marker) has nothing to convert
            _state[PanelLayoutMigration.PassbandCardsMarker] = true;
            try { Directory.CreateDirectory(Rtl433SettingsStore.AppDataDir); File.WriteAllText(FilePath, JsonSerializer.Serialize(_state)); } catch { /* best effort */ }
        }

        /// <summary>Saved state of a panel, or null when the user never touched it (a first run).</summary>
        public static bool? Get(string key) => _state.TryGetValue(key, out var v) ? v : null;

        public static void Set(string key, bool open)
        {
            if (_state.TryGetValue(key, out var old) && old == open) return;
            _state[key] = open;
            try
            {
                Directory.CreateDirectory(Rtl433SettingsStore.AppDataDir);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(_state));
            }
            catch { /* best effort */ }
        }

        // A tab's view (or a dialog) was shown: restore all of its panels at once. Done from the view, not from each Expander's own Loaded:
        // cards below the fold of a ScrollViewer never raise Loaded until they are scrolled to.
        private static void OnRootLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement root || !ReferenceEquals(e.OriginalSource, sender) || (bool)root.GetValue(RestoredProperty)) return;
            // only the outermost view of a tab: nested UserControls (MemoriesCard, ...) are covered by it
            for (DependencyObject? d = VisualTreeHelper.GetParent(root) ?? LogicalTreeHelper.GetParent(root); d != null; d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d))
                if (d is UserControl) return;
            root.SetValue(RestoredProperty, true);
            var index = 0;
            Restore(root, root.GetType().FullName!, ref index, root is Window);
        }

        private static void Restore(DependencyObject parent, string rootName, ref int index, bool stopAtViews)
        {
            var n = VisualTreeHelper.GetChildrenCount(parent);
            for (var i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is Expander ex)
                {
                    var key = rootName + "#" + index++;
                    ex.SetValue(RestoredProperty, true);
                    _applying = true;
                    try { ex.IsExpanded = Get(key) ?? false; }
                    finally { _applying = false; }
                }
                if (stopAtViews && child is UserControl) continue;   // a window's tab views restore themselves when they are shown
                Restore(child, rootName, ref index, stopAtViews);
            }
        }

        private static void OnChanged(object sender, RoutedEventArgs e)
        {
            if (_applying || sender is not Expander ex || !(bool)ex.GetValue(RestoredProperty)) return;
            if (KeyOf(ex) is { } key) Set(key, ex.IsExpanded);
        }

        // "<outermost view type>#<index among the expanders of that view>"
        private static string? KeyOf(Expander ex)
        {
            // the outermost UserControl below the window (the tab's own view), or the window itself for a dialog
            FrameworkElement? root = null;
            for (DependencyObject? d = ex; d != null; d = (VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d)))
            {
                if (d is Window w) { root ??= w; break; }
                if (d is UserControl u) root = u;
            }
            if (root == null) return null;
            var index = 0;
            if (!Find(root, ex, ref index, root is Window)) return null;
            return root.GetType().FullName + "#" + index;
        }

        private static bool Find(DependencyObject parent, Expander target, ref int index, bool stopAtViews)
        {
            var n = VisualTreeHelper.GetChildrenCount(parent);
            for (var i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is Expander e)
                {
                    if (ReferenceEquals(e, target)) return true;
                    index++;
                }
                if (stopAtViews && child is UserControl) continue;
                if (Find(child, target, ref index, stopAtViews)) return true;
            }
            return false;
        }
    }
}
