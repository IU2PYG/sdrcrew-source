using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    // Persists and applies the user's chosen UI language (see Resources/Strings.resx +
    // Strings.en.resx for the actual translated text). Deliberately simple: a language change only
    // takes effect after restarting the app. Every native view is created once, the first time its
    // tab is shown, and stays alive for the rest of the session (see MainWindow._views) - its XAML
    // already evaluated any {x:Static res:Strings.*} lookups against whatever culture was active at
    // that moment, so flipping CurrentUICulture later would not retroactively re-translate an
    // already-built visual tree. A restart is simple, predictable, and needs no dynamic-binding
    // machinery for a setting nobody changes more than once in a while.
    public static class LanguageSettings
    {
        private static readonly string Path = System.IO.Path.Combine(Rtl433SettingsStore.AppDataDir, "language.json");

        // True once the user has picked a language (first-run picker, or the settings dialog) -
        // false only on a brand new install/profile, before language.json exists at all. App.OnStartup
        // uses this to decide whether to show the first-run picker.
        public static bool HasChosen() => File.Exists(Path);

        // "it" (default) or "en" - kept as plain 2-letter codes, matching the Strings.en.resx satellite.
        public static string Load()
        {
            try
            {
                if (File.Exists(Path))
                {
                    var saved = JsonSerializer.Deserialize<Data>(File.ReadAllText(Path));
                    if (AppLanguages.IsKnown(saved?.Language)) return saved!.Language;
                }
            }
            catch { /* corrupt file - default */ }
            return "it";
        }

        public static void Save(string language)
        {
            try { File.WriteAllText(Path, JsonSerializer.Serialize(new Data { Language = language })); }
            catch { /* best effort */ }
        }

        // Call once, at the very start of App.OnStartup - before any window/view is constructed, so
        // every {x:Static res:Strings.*} lookup and every ResourceManager.GetString call in this
        // session resolves against the right culture from the first frame.
        public static void ApplyAtStartup()
        {
            var culture = CultureInfo.GetCultureInfo(Load());
            CultureInfo.CurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            SDRCrew.Web.Loc.Chosen = culture;
        }

        private sealed class Data
        {
            public string Language { get; set; } = "it";
        }
    }
}
