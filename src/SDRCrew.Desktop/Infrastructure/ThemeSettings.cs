using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    // Dark / light / follow-Windows appearance. Unlike the language this applies live: the whole app paints with the named brushes of
    // Theme.xaml (StaticResource), so recolouring those brush objects in place repaints every window, and ModernWpf's ThemeManager
    // restyles the stock controls (combo boxes, check boxes, scroll bars...). The instruments - VFO and channel displays, S-meter tiles,
    // waterfall, maps, the Hi-Fi deck - are dark on purpose in both themes, like the display of a real radio.
    public static class ThemeSettings
    {
        private static readonly string FilePath = Path.Combine(Rtl433SettingsStore.AppDataDir, "theme.json");

        // "dark" (the default and the original look), "light" or "system"
        public static string Load()
        {
            // dev aid: SDRCREW_THEME=light|dark|system forces the choice for this run (screenshots of the other look)
            var forced = Environment.GetEnvironmentVariable("SDRCREW_THEME");
            if (forced is "dark" or "light" or "system") return forced;
            try
            {
                if (File.Exists(FilePath))
                {
                    var t = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath))?.Theme;
                    if (t is "dark" or "light" or "system") return t;
                }
            }
            catch { /* corrupt file - default */ }
            return "dark";
        }

        public static void Save(string theme)
        {
            try { File.WriteAllText(FilePath, JsonSerializer.Serialize(new Data { Theme = theme })); }
            catch { /* best effort */ }
        }

        public static bool IsLight(string theme) => theme == "light" || (theme == "system" && WindowsUsesLightApps());

        private static bool WindowsUsesLightApps()
        {
            try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0) is int v && v != 0; }
            catch { return false; }
        }

        // name (without "Color"/"Brush") -> dark colour, light colour
        private static readonly (string Name, string Dark, string Light)[] Palette =
        {
            ("Bg", "#0d1420", "#eef2f7"), ("BgAlt", "#0a0f18", "#e1e8f1"), ("Panel", "#151d2c", "#ffffff"), ("PanelAlt", "#1b2434", "#f0f4fa"),
            ("Border", "#263349", "#c3cedd"), ("Text", "#e6ecf5", "#172033"), ("Muted", "#8494ac", "#566378"),
            ("Accent", "#f5a623", "#d17f00"), ("Accent2", "#22d3ee", "#0b8ca8"), ("Orange", "#f5a623", "#d17f00"), ("Blue", "#4da6ff", "#1c6fd0"),
            ("Green", "#2ecc71", "#1a9b50"), ("Red", "#ef4444", "#d33a3a"), ("Purple", "#a78bfa", "#7255d8"), ("Readout", "#9cff00", "#3d7a00"),
        };

        private static readonly (string Brush, string Dark, string Light) SelectionBrush = ("SelectionBrush", "#263b59", "#cde0f6");

        private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

        // Call once at startup (before any window exists) and again whenever the user changes the choice.
        public static void Apply(string theme)
        {
            var light = IsLight(theme);
            var app = Application.Current;
            if (app == null) return;
            foreach (var (name, dark, lightHex) in Palette)
            {
                var c = C(light ? lightHex : dark);
                SetColor(app, name + "Color", c);
                SetBrush(app, name == "Border" ? "BorderBrush2" : name + "Brush", c);
            }
            SetBrush(app, SelectionBrush.Brush, C(light ? SelectionBrush.Light : SelectionBrush.Dark));
            try { ModernWpf.ThemeManager.Current.ApplicationTheme = light ? ModernWpf.ApplicationTheme.Light : ModernWpf.ApplicationTheme.Dark; }
            catch { /* the stock controls keep whatever they had */ }
        }

        public static void ApplyAtStartup() => Apply(Load());

        private static void SetColor(Application app, string key, Color c)
        {
            foreach (var d in app.Resources.MergedDictionaries)
                if (d.Contains(key)) { d[key] = c; return; }
            app.Resources[key] = c;
        }

        // The views reference these brushes with DynamicResource, so putting a NEW brush under the same key in the application's own
        // dictionary (which is searched before the merged Theme.xaml) repaints everything. The brushes that come out of the XAML are frozen
        // and cannot be recoloured in place, hence new objects.
        private static void SetBrush(Application app, string key, Color c) => app.Resources[key] = new SolidColorBrush(c);

        private sealed class Data { public string Theme { get; set; } = "dark"; }
    }
}
