using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// The user's own names for TETRA radios and groups (ISSI / GSSI) and for networks (MCC + MNC), kept in a plain text file that
    /// survives every update, in the same spirit as the DMR personal list (<see cref="DmrUserDirectory"/>):
    ///   ssi,&lt;number&gt;,&lt;name&gt;
    ///   network,&lt;MCC&gt;,&lt;MNC&gt;,&lt;name&gt;
    /// '#' starts a comment. Names are shown next to the numbers in the TETRA tab; the recorded file names keep the numbers.
    /// </summary>
    public static class TetraPersonalList
    {
        private static readonly string FilePath = Path.Combine(AppPaths.UserDataDir, "tetra_personal.csv");
        private static readonly object Lock = new();
        private static volatile Dictionary<long, string> _ssi = new();   // ISSI (radios); the old "ssi" lines count as radios too
        private static volatile Dictionary<long, string> _gssi = new();
        private static volatile Dictionary<string, string> _icons = new();
        private static volatile Dictionary<(int, int), string> _networks = new();
        private static bool _loaded;

        public static string FileLocation => FilePath;
        public static event Action? Changed;

        /// <summary>Kind "issi" / "gssi" (A = number), "network" (A = MCC, B = MNC), "icon" (Extra = number prefix, Name = the picture).</summary>
        public sealed record Entry(string Kind, long A, long B, string Name, string Extra = "");

        /// <summary>The pictures offered for the map: (picture, Italian, English). Any other emoji typed by hand works too.</summary>
        public static readonly (string Glyph, string It, string En)[] IconCatalog =
        {
            ("🚑", "Ambulanza", "Ambulance"), ("🚓", "Auto polizia", "Police car"), ("🚔", "Auto polizia (frontale)", "Police car (front)"),
            ("🚒", "Autopompa vigili del fuoco", "Fire engine"), ("🚁", "Elicottero", "Helicopter"), ("✈", "Aereo", "Aeroplane"),
            ("🚕", "Taxi", "Taxi"), ("🚌", "Autobus", "Bus"), ("🚎", "Filobus / tram", "Trolleybus / tram"),
            ("🚆", "Treno", "Train"), ("🚇", "Metropolitana", "Metro"), ("🚚", "Furgone", "Van"),
            ("🚛", "Camion", "Lorry"), ("🚜", "Trattore / mezzo agricolo", "Tractor"), ("🛻", "Pick-up", "Pick-up"),
            ("🚐", "Minibus", "Minibus"), ("🏍", "Moto", "Motorbike"), ("🚲", "Bicicletta", "Bicycle"),
            ("⛴", "Traghetto", "Ferry"), ("🚤", "Motoscafo", "Speedboat"), ("🚨", "Lampeggiante", "Emergency light"),
            ("🏥", "Ospedale", "Hospital"), ("🏢", "Sede / ufficio", "Office"), ("🏭", "Impianto / fabbrica", "Plant / factory"),
            ("⚡", "Energia elettrica", "Electricity"), ("💧", "Acqua", "Water"), ("⛽", "Carburante", "Fuel"),
            ("🔧", "Manutenzione", "Maintenance"), ("🚧", "Cantiere", "Roadworks"), ("🧯", "Antincendio", "Fire extinguisher"),
            ("🛡", "Sicurezza / vigilanza", "Security"), ("👮", "Agente", "Officer"), ("🧑‍🚒", "Vigile del fuoco", "Firefighter"),
            ("🚦", "Traffico / semafori", "Traffic"), ("🌲", "Forestale / parchi", "Forestry"), ("🗑", "Rifiuti / pulizia", "Waste"),
            ("📡", "Ripetitore / base", "Base station"), ("⚓", "Porto / capitaneria", "Harbour"), ("🛂", "Dogana / frontiera", "Customs"),
        };

        /// <summary>The picture for a radio: the rule with the longest number prefix that matches (a whole number is a prefix too); null if none.</summary>
        public static string? IconFor(long ssi)
        {
            EnsureLoaded();
            var rules = _icons;
            if (rules.Count == 0) return null;
            var digits = ssi.ToString(CultureInfo.InvariantCulture);
            for (var len = digits.Length; len >= 1; len--)
                if (rules.TryGetValue(digits[..len], out var g)) return g;
            return null;
        }

        /// <summary>The name of a radio (ISSI) or, when <paramref name="preferGroup"/>, of a group (GSSI); the other list is the fallback.</summary>
        public static string NameOf(long ssi, bool preferGroup = false)
        {
            EnsureLoaded();
            var (first, second) = preferGroup ? (_gssi, _ssi) : (_ssi, _gssi);
            return first.TryGetValue(ssi, out var n) || second.TryGetValue(ssi, out n) ? n : "";
        }

        public static string NetworkName(int mcc, int mnc)
        {
            EnsureLoaded();
            return _networks.TryGetValue((mcc, mnc), out var n) ? n : "";
        }

        /// <summary>"12345 (Name)" when the radio has a name, else just the number.</summary>
        public static string Label(long ssi, bool preferGroup = false)
        {
            var n = NameOf(ssi, preferGroup);
            return n.Length > 0 ? ssi.ToString(CultureInfo.InvariantCulture) + " (" + n + ")" : ssi.ToString(CultureInfo.InvariantCulture);
        }

        private static void EnsureLoaded()
        {
            if (_loaded) return;
            Reload();
        }

        /// <summary>Reads the file again; returns how many entries it holds.</summary>
        public static int Reload()
        {
            int n;
            lock (Lock)
            {
                var entries = File.Exists(FilePath) ? SafeRead() : new List<Entry>();
                _ssi = entries.Where(e => e.Kind == "ssi" || e.Kind == "issi").GroupBy(e => e.A).ToDictionary(g => g.Key, g => g.Last().Name);
                _gssi = entries.Where(e => e.Kind == "gssi").GroupBy(e => e.A).ToDictionary(g => g.Key, g => g.Last().Name);
                _icons = entries.Where(e => e.Kind == "icon").GroupBy(e => e.Extra).ToDictionary(g => g.Key, g => g.Last().Name);
                _networks = entries.Where(e => e.Kind == "network").GroupBy(e => ((int)e.A, (int)e.B)).ToDictionary(g => g.Key, g => g.Last().Name);
                _loaded = true;
                n = entries.Count;
            }
            Changed?.Invoke();
            return n;
        }

        private static List<Entry> SafeRead()
        {
            try { return Parse(File.ReadAllLines(FilePath)); }
            catch { return new List<Entry>(); }
        }

        public static List<Entry> Parse(IEnumerable<string> lines)
        {
            var list = new List<Entry>();
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var f = line.Split(',').Select(x => x.Trim()).ToArray();
                if (f.Length < 3) continue;
                switch (f[0].ToLowerInvariant())
                {
                    case "ssi": case "issi": case "gssi":
                        if (long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ssi))
                            list.Add(new Entry(f[0].ToLowerInvariant() == "gssi" ? "gssi" : "issi", ssi, 0, string.Join(", ", f.Skip(2))));
                        break;
                    case "icon": case "icona":
                        if (f[1].Length > 0 && f[1].All(char.IsDigit) && f[2].Length > 0)
                            list.Add(new Entry("icon", 0, 0, f[2], f[1]));
                        break;
                    case "network": case "rete":
                        if (f.Length >= 4 && int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var mcc) && int.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out var mnc))
                            list.Add(new Entry("network", mcc, mnc, string.Join(", ", f.Skip(3))));
                        break;
                }
            }
            return list;
        }

        /// <summary>The entries now in the file, for the editor.</summary>
        public static List<Entry> Load() { lock (Lock) return File.Exists(FilePath) ? SafeRead() : new List<Entry>(); }

        /// <summary>Writes the whole list (replacing the file) and applies it at once.</summary>
        public static void Save(IEnumerable<Entry> entries)
        {
            var lines = new List<string>
            {
                "# SDRCrew - elenco personale TETRA / personal TETRA list",
                "#   issi,<numero/number>,<nome/name>      (radio / radio)",
                "#   gssi,<numero/number>,<nome/name>      (gruppo / group)",
                "#   network,<MCC>,<MNC>,<nome/name>",
                "#   icon,<prefisso numerico/number prefix>,<icona/picture>   (vince il prefisso piu lungo / longest prefix wins)",
            };
            foreach (var e in entries)
            {
                var name = e.Name.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (name.Length == 0) continue;
                if (e.Kind == "issi" || e.Kind == "gssi") lines.Add($"{e.Kind},{e.A.ToString(CultureInfo.InvariantCulture)},{name}");
                else if (e.Kind == "icon") lines.Add($"icon,{e.Extra},{name}");
                else if (e.Kind == "network") lines.Add($"network,{e.A.ToString(CultureInfo.InvariantCulture)},{e.B.ToString(CultureInfo.InvariantCulture)},{name}");
            }
            lock (Lock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllLines(FilePath, lines);
            }
            Reload();
        }
    }
}
