using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SDRCrew.Web
{
    /// <summary>
    /// Texts produced by the engines (errors, status lines) in the language the user picked.
    /// Italian and English are written in the code itself (<c>Loc.T(it, en)</c>); every other language is a table
    /// <c>Translations/&lt;code&gt;.json</c> (embedded) that maps the ENGLISH text to the translated one, so adding a
    /// language never touches the call sites. A text missing from the table is shown in English.
    /// A key containing "{}" is a pattern for a text built with C# interpolation ($"... {value} ..."): each "{}" is a
    /// value taken from the English text, and the translation puts it back with {0}, {1}...
    /// </summary>
    public static class Loc
    {
        /// <summary>The language chosen in the app, set once at start-up. The thread's UI culture is not trusted: on the UI
        /// thread it drifts back to the OS locale after start-up, which made some texts fall back to Italian.</summary>
        public static CultureInfo? Chosen { get; set; }

        /// <summary>Two-letter code of the chosen language: "it", "en", "fr", "de", "es", "pt"...</summary>
        public static string Code => (Chosen ?? CultureInfo.CurrentUICulture).TwoLetterISOLanguageName;

        public static bool Italian => Code == "it";

        public static string T(string it, string en)
        {
            var c = Code;
            if (c == "it") return it;
            if (c == "en") return en;
            return Translate(c, en);
        }

        /// <summary>A country or territory name (written in English in the data tables) in the chosen language.
        /// Italian and English keep the English name; any other language uses its table.</summary>
        public static string Country(string english)
        {
            var c = Code;
            return c == "it" || c == "en" ? english : Translate(c, english);
        }

        /// <summary>The text for the chosen language when it is neither Italian nor English; the English text if not translated.</summary>
        public static string Translate(string code, string en)
        {
            var table = Table(code);
            if (table == null || en.Length == 0) return en;
            if (table.Exact.TryGetValue(en, out var t) && t.Length > 0) return t;
            foreach (var p in table.Patterns)
            {
                if (!en.Contains(p.Anchor, StringComparison.Ordinal)) continue;
                var m = p.Rx.Match(en);
                if (!m.Success) continue;
                return HoleRef.Replace(p.Template, h =>
                {
                    int i = int.Parse(h.Groups[1].Value, CultureInfo.InvariantCulture) + 1;
                    if (i >= m.Groups.Count) return h.Value;
                    // a value that is itself a known text (a band name, a mode...) is translated too
                    var v = m.Groups[i].Value;
                    return table.Exact.TryGetValue(v, out var tv) && tv.Length > 0 ? tv : v;
                });
            }
            return en;
        }

        private static readonly Regex HoleRef = new(@"\{(\d+)\}", RegexOptions.Compiled);

        private sealed record Pattern(Regex Rx, string Template, string Anchor);

        private sealed class LangTable
        {
            public readonly Dictionary<string, string> Exact = new();
            public readonly List<Pattern> Patterns = new();
        }

        private static readonly Dictionary<string, LangTable?> Tables = new();
        private static readonly object Gate = new();

        private static LangTable? Table(string code)
        {
            lock (Gate)
            {
                if (Tables.TryGetValue(code, out var cached)) return cached;
                LangTable? table = null;
                try
                {
                    var asm = typeof(Loc).Assembly;
                    using var s = asm.GetManifestResourceStream("SDRCrew.Web.Translations." + code + ".json");
                    if (s != null)
                    {
                        using var r = new StreamReader(s);
                        var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(r.ReadToEnd());
                        if (raw != null)
                        {
                            table = new LangTable();
                            foreach (var (k, v) in raw)
                            {
                                if (!k.Contains("{}", StringComparison.Ordinal)) { table.Exact[k] = v; continue; }
                                var parts = k.Split("{}");
                                var rx = new Regex("^" + string.Join("(.+?)", parts.Select(Regex.Escape)) + "$",
                                    RegexOptions.Singleline | RegexOptions.CultureInvariant);
                                table.Patterns.Add(new Pattern(rx, v, parts.OrderByDescending(x => x.Length).First()));
                            }
                            // the most specific patterns (longest fixed text) first
                            table.Patterns.Sort((a, b) => b.Anchor.Length.CompareTo(a.Anchor.Length));
                        }
                    }
                }
                catch { /* missing or corrupt table: English */ }
                Tables[code] = table;
                return table;
            }
        }
    }
}
