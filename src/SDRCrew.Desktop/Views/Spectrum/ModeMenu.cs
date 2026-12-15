using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using SDRCrew.Web;
using SDRCrew.Web.Services.Modes;

namespace SDRCrew.Desktop.Views.Spectrum
{
    /// <summary>
    /// The decoders' modes as a two-level menu (main menu -> optional family -> mode) instead of one list of 170 entries:
    /// RTTY / ASCII, maritime and aeronautical, utility stations, raw FSK and data, selective tones, MFSK and friends (DominoEX, MFSK, Olivia, Contestia,
    /// MT63, THOR...), PSK, fax and Hell, CW, analysis.
    /// </summary>
    public static class ModeMenu
    {
        private static readonly string[] MaritimeIds = { "navtex", "dsc", "dscvhf", "amtorarq", "ccir493", "ale" };
        private static readonly string[] UtilityIds = { "crowd36", "xpa10", "xpa20", "xpa2", "cis3650", "f01", "f06", "f06a", "f06abin", "stanag4285", "mil110a", "dgps", "mpt1327", "mdc1200", "smartnet" };
        private static readonly string[] DataIds = { "packet300", "ufsk1200", "fmssk", "clipfsk" };

        /// <summary>Order of the main menus and their names (Italian, English).</summary>
        private static readonly (string Key, string It, string En)[] Mains =
        {
            ("cw", "CW", "CW"),
            ("rtty", "RTTY / ASCII", "RTTY / ASCII"),
            ("sea", "Marittimo e aeronautico", "Maritime and aeronautical"),
            ("util", "Utility e «numbers»", "Utility and numbers stations"),
            ("data", "FSK grezzo e dati", "Raw FSK and data"),
            ("tones", "Toni selettivi", "Selective tones"),
            ("mfsk", "MFSK e simili", "MFSK and similar"),
            ("psk", "PSK / OFDM", "PSK / OFDM"),
            ("image", "Fax e Hell", "Fax and Hell"),
            ("analysis", "Analisi", "Analysis"),
        };

        private static string MainKey(ModeInfo m)
        {
            if (m.Id.StartsWith("rtty") || m.Id.StartsWith("ascii")) return "rtty";
            if (m.Id.StartsWith("ofdm")) return "psk";
            if (MaritimeIds.Contains(m.Id)) return "sea";
            if (UtilityIds.Contains(m.Id)) return "util";
            if (m.Id.StartsWith("fskraw") || DataIds.Contains(m.Id)) return "data";
            return m.Group switch
            {
                "SELCALL" => "tones",
                "MFSK" => "mfsk",
                "PSK" => "psk",
                "IMAGE" => "image",
                "CW" => "cw",
                "ANALYSIS" => "analysis",
                _ => "data",
            };
        }

        // "Olivia 8/250" -> "Olivia", "8PSK250F" -> "8PSK", "DominoEX 11" -> "DominoEX": the name up to the first number that follows a letter.
        private static string Family(string name)
        {
            if (name.StartsWith("MT63")) return "MT63";
            if (name.StartsWith("ThrobX")) return "Throb";
            return Regex.Replace(name, @"(?<=\D)\s*\d.*$", "").Trim();
        }

        /// <summary>Builds the menu; <paramref name="pick"/> is called with the mode the user chose.</summary>
        public static ContextMenu Build(IReadOnlyList<ModeInfo> all, ModeInfo? selected, Action<ModeInfo> pick)
        {
            var menu = new ContextMenu { MaxHeight = 640 };
            foreach (var (key, it, en) in Mains)
            {
                var modes = all.Where(m => MainKey(m) == key).ToList();
                if (modes.Count == 0) continue;
                var top = new MenuItem { Header = Loc.T(it, en) + (modes.Count > 1 ? $"  ({modes.Count})" : "") };
                if (modes.Count <= 14 || key is not ("mfsk" or "psk"))
                {
                    foreach (var m in modes) top.Items.Add(Leaf(m, selected, pick));
                }
                else
                {
                    // big menus: one submenu per family; families with a single mode go together under "Other"
                    var fam = modes.GroupBy(m => Family(m.Name)).ToList();
                    var other = new List<ModeInfo>();
                    foreach (var f in fam)
                    {
                        if (f.Count() < 2) { other.AddRange(f); continue; }
                        var sub = new MenuItem { Header = f.Key + $"  ({f.Count()})" };
                        foreach (var m in f) sub.Items.Add(Leaf(m, selected, pick));
                        top.Items.Add(sub);
                    }
                    if (other.Count > 0)
                    {
                        var sub = new MenuItem { Header = Loc.T("Altri", "Other") + $"  ({other.Count})" };
                        foreach (var m in other) sub.Items.Add(Leaf(m, selected, pick));
                        top.Items.Add(sub);
                    }
                }
                menu.Items.Add(top);
            }
            return menu;
        }

        /// <summary>A mode found by the search box: its name and the menu it lives in.</summary>
        public sealed record ModeHit(ModeInfo Mode, string Name, string Category);

        private static string Normalize(string s)
        {
            var d = s.Normalize(System.Text.NormalizationForm.FormD);
            var sb = new System.Text.StringBuilder(d.Length);
            foreach (var c in d) if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark) sb.Append(c);
            return sb.ToString().ToLowerInvariant();
        }

        private static string CategoryOf(ModeInfo m)
        {
            var key = MainKey(m);
            var main = Mains.First(x => x.Key == key);
            return Loc.T(main.It, main.En);
        }

        /// <summary>
        /// Modes matching every word of <paramref name="query"/> in their name, id, description or menu name, best matches first
        /// (names that start with the word, then names that contain it, then the rest).
        /// </summary>
        public static List<ModeHit> Search(IReadOnlyList<ModeInfo> all, string query)
        {
            var tokens = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) return new List<ModeHit>();
            var hits = new List<(int Rank, ModeHit Hit)>();
            foreach (var m in all)
            {
                var name = Normalize(m.Name);
                var cat = CategoryOf(m);
                var hay = name + " " + Normalize(m.Id) + " " + Normalize(m.Description ?? "") + " " + Normalize(cat);
                if (!tokens.All(t => hay.Contains(t))) continue;
                var rank = tokens.Sum(t => name.StartsWith(t) ? 0 : name.Contains(t) ? 1 : Normalize(m.Id).Contains(t) ? 2 : 3);
                hits.Add((rank, new ModeHit(m, m.Name, cat)));
            }
            return hits.OrderBy(h => h.Rank).ThenBy(h => h.Hit.Name, StringComparer.CurrentCultureIgnoreCase).Take(40).Select(h => h.Hit).ToList();
        }

        private static MenuItem Leaf(ModeInfo m, ModeInfo? selected, Action<ModeInfo> pick)
        {
            var item = new MenuItem { Header = m.Name, IsChecked = selected != null && selected.Id == m.Id };
            item.Click += (_, __) => pick(m);
            return item;
        }
    }
}
