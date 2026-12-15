using System.Collections.Generic;

namespace SDRCrew.Web.Services.Aprs
{
    public enum AprsCategory { Fixed, Mobile, Infrastructure, Weather, Object, Other }

    /// <summary>The APRS symbol table: what the little icon on a station means (the common ones; the rest is "other").</summary>
    public static class AprsSymbols
    {
        // primary table '/'
        private static readonly Dictionary<char, (string Name, AprsCategory Category)> Primary = new()
        {
            ['!'] = ("Polizia", AprsCategory.Fixed),
            ['#'] = ("Digipeater", AprsCategory.Infrastructure),
            ['$'] = ("Telefono", AprsCategory.Other),
            ['%'] = ("Cluster DX", AprsCategory.Infrastructure),
            ['&'] = ("Gateway HF", AprsCategory.Infrastructure),
            ['\''] = ("Aereo piccolo", AprsCategory.Mobile),
            ['('] = ("Stazione satellitare", AprsCategory.Mobile),
            [')'] = ("Sedia a rotelle", AprsCategory.Mobile),
            ['*'] = ("Motoslitta", AprsCategory.Mobile),
            ['+'] = ("Croce Rossa", AprsCategory.Fixed),
            [','] = ("Boy Scout", AprsCategory.Fixed),
            ['-'] = ("Casa", AprsCategory.Fixed),
            ['.'] = ("X", AprsCategory.Other),
            ['/'] = ("Punto rosso", AprsCategory.Other),
            ['0'] = ("Cerchio 0", AprsCategory.Other),
            ['1'] = ("Cerchio 1", AprsCategory.Other),
            ['2'] = ("Cerchio 2", AprsCategory.Other),
            ['3'] = ("Cerchio 3", AprsCategory.Other),
            ['4'] = ("Cerchio 4", AprsCategory.Other),
            ['5'] = ("Cerchio 5", AprsCategory.Other),
            ['6'] = ("Cerchio 6", AprsCategory.Other),
            ['7'] = ("Cerchio 7", AprsCategory.Other),
            ['8'] = ("Cerchio 8", AprsCategory.Other),
            ['9'] = ("Cerchio 9", AprsCategory.Other),
            [':'] = ("Fuoco", AprsCategory.Other),
            [';'] = ("Campeggio", AprsCategory.Fixed),
            ['<'] = ("Moto", AprsCategory.Mobile),
            ['='] = ("Treno", AprsCategory.Mobile),
            ['>'] = ("Auto", AprsCategory.Mobile),
            ['?'] = ("File server", AprsCategory.Infrastructure),
            ['@'] = ("Uragano", AprsCategory.Other),
            ['A'] = ("Assistenza", AprsCategory.Fixed),
            ['B'] = ("BBS", AprsCategory.Infrastructure),
            ['C'] = ("Canoa", AprsCategory.Mobile),
            ['E'] = ("Occhio", AprsCategory.Other),
            ['F'] = ("Trattore", AprsCategory.Mobile),
            ['G'] = ("Griglia", AprsCategory.Other),
            ['H'] = ("Hotel", AprsCategory.Fixed),
            ['I'] = ("TCP/IP", AprsCategory.Infrastructure),
            ['K'] = ("Scuola", AprsCategory.Fixed),
            ['M'] = ("MacAPRS", AprsCategory.Fixed),
            ['N'] = ("Stazione NTS", AprsCategory.Infrastructure),
            ['O'] = ("Pallone", AprsCategory.Mobile),
            ['P'] = ("Polizia", AprsCategory.Mobile),
            ['R'] = ("Camper", AprsCategory.Mobile),
            ['S'] = ("Shuttle", AprsCategory.Mobile),
            ['T'] = ("SSTV", AprsCategory.Fixed),
            ['U'] = ("Autobus", AprsCategory.Mobile),
            ['V'] = ("Furgone TV", AprsCategory.Mobile),
            ['W'] = ("Servizio meteo", AprsCategory.Weather),
            ['X'] = ("Elicottero", AprsCategory.Mobile),
            ['Y'] = ("Yacht", AprsCategory.Mobile),
            ['['] = ("Podista", AprsCategory.Mobile),
            ['\\'] = ("Triangolo DF", AprsCategory.Other),
            [']'] = ("Posta", AprsCategory.Other),
            ['^'] = ("Aereo grande", AprsCategory.Mobile),
            ['_'] = ("Stazione meteo", AprsCategory.Weather),
            ['`'] = ("Parabola", AprsCategory.Fixed),
            ['a'] = ("Ambulanza", AprsCategory.Mobile),
            ['b'] = ("Bicicletta", AprsCategory.Mobile),
            ['c'] = ("Incident Command Post", AprsCategory.Fixed),
            ['d'] = ("Vigili del fuoco", AprsCategory.Fixed),
            ['e'] = ("Cavallo", AprsCategory.Mobile),
            ['f'] = ("Autopompa", AprsCategory.Mobile),
            ['g'] = ("Aliante", AprsCategory.Mobile),
            ['h'] = ("Ospedale", AprsCategory.Fixed),
            ['i'] = ("Isola IOTA", AprsCategory.Fixed),
            ['j'] = ("Jeep", AprsCategory.Mobile),
            ['k'] = ("Camion", AprsCategory.Mobile),
            ['l'] = ("Portatile", AprsCategory.Mobile),
            ['m'] = ("Ripetitore Mic-E", AprsCategory.Infrastructure),
            ['n'] = ("Nodo", AprsCategory.Infrastructure),
            ['o'] = ("Centro operativo", AprsCategory.Fixed),
            ['p'] = ("Cane", AprsCategory.Mobile),
            ['q'] = ("Griglia", AprsCategory.Other),
            ['r'] = ("Ripetitore", AprsCategory.Infrastructure),
            ['s'] = ("Nave", AprsCategory.Mobile),
            ['t'] = ("Stazione di servizio", AprsCategory.Fixed),
            ['u'] = ("Camion grande", AprsCategory.Mobile),
            ['v'] = ("Furgone", AprsCategory.Mobile),
            ['w'] = ("Acqua", AprsCategory.Other),
            ['x'] = ("xAPRS", AprsCategory.Fixed),
            ['y'] = ("Yagi", AprsCategory.Fixed),
        };

        // alternate table '\' (and overlays)
        private static readonly Dictionary<char, (string Name, AprsCategory Category)> Alternate = new()
        {
            ['!'] = ("Emergenza", AprsCategory.Other),
            ['#'] = ("Digipeater", AprsCategory.Infrastructure),
            ['&'] = ("Gateway", AprsCategory.Infrastructure),
            ['\''] = ("Incidente", AprsCategory.Other),
            ['-'] = ("Casa", AprsCategory.Fixed),
            ['0'] = ("Cerchio", AprsCategory.Other),
            ['>'] = ("Auto", AprsCategory.Mobile),
            ['A'] = ("Box", AprsCategory.Other),
            ['I'] = ("IGate", AprsCategory.Infrastructure),
            ['K'] = ("Kenwood", AprsCategory.Fixed),
            ['L'] = ("Faro", AprsCategory.Fixed),
            ['O'] = ("Pallone meteo", AprsCategory.Mobile),
            ['W'] = ("Stazione NWS", AprsCategory.Weather),
            ['_'] = ("Stazione meteo", AprsCategory.Weather),
            ['a'] = ("Arrow", AprsCategory.Other),
            ['k'] = ("SUV", AprsCategory.Mobile),
            ['n'] = ("Nodo", AprsCategory.Infrastructure),
            ['r'] = ("Ripetitore", AprsCategory.Infrastructure),
            ['s'] = ("Nave", AprsCategory.Mobile),
            ['u'] = ("Camion", AprsCategory.Mobile),
            ['v'] = ("Furgone", AprsCategory.Mobile),
        };

        // the table above is written in Italian; English names for the ones that differ
        private static readonly Dictionary<string, string> English = new()
        {
            ["Acqua"] = "Water",
            ["Aereo grande"] = "Large aircraft",
            ["Aereo piccolo"] = "Small aircraft",
            ["Aliante"] = "Glider",
            ["Ambulanza"] = "Ambulance",
            ["Assistenza"] = "Assistance",
            ["Auto"] = "Car",
            ["Autobus"] = "Bus",
            ["Autopompa"] = "Fire engine",
            ["Bicicletta"] = "Bicycle",
            ["Camion"] = "Truck",
            ["Camion grande"] = "Large truck",
            ["Campeggio"] = "Campground",
            ["Camper"] = "Motorhome",
            ["Cane"] = "Dog",
            ["Canoa"] = "Canoe",
            ["Casa"] = "House",
            ["Cavallo"] = "Horse",
            ["Centro operativo"] = "Operations centre",
            ["Cerchio"] = "Circle",
            ["Croce Rossa"] = "Red Cross",
            ["Elicottero"] = "Helicopter",
            ["Emergenza"] = "Emergency",
            ["Faro"] = "Lighthouse",
            ["Fuoco"] = "Fire",
            ["Furgone"] = "Van",
            ["Furgone TV"] = "TV van",
            ["Griglia"] = "Grid square",
            ["Incidente"] = "Incident",
            ["Isola IOTA"] = "IOTA island",
            ["Moto"] = "Motorcycle",
            ["Motoslitta"] = "Snowmobile",
            ["Nave"] = "Ship",
            ["Nodo"] = "Node",
            ["Occhio"] = "Eye",
            ["Ospedale"] = "Hospital",
            ["Pallone"] = "Balloon",
            ["Pallone meteo"] = "Weather balloon",
            ["Parabola"] = "Dish antenna",
            ["Podista"] = "Runner",
            ["Polizia"] = "Police",
            ["Portatile"] = "Portable",
            ["Posta"] = "Post office",
            ["Punto rosso"] = "Red dot",
            ["Ripetitore"] = "Repeater",
            ["Ripetitore Mic-E"] = "Mic-E repeater",
            ["Scuola"] = "School",
            ["Sedia a rotelle"] = "Wheelchair",
            ["Servizio meteo"] = "Weather service",
            ["Stazione NTS"] = "NTS station",
            ["Stazione NWS"] = "NWS station",
            ["Stazione di servizio"] = "Gas station",
            ["Stazione meteo"] = "Weather station",
            ["Stazione satellitare"] = "Satellite station",
            ["Telefono"] = "Telephone",
            ["Trattore"] = "Tractor",
            ["Treno"] = "Train",
            ["Triangolo DF"] = "DF triangle",
            ["Uragano"] = "Hurricane",
            ["Vigili del fuoco"] = "Fire department",
            ["Cerchio 0"] = "Circle 0",
            ["Cerchio 1"] = "Circle 1",
            ["Cerchio 2"] = "Circle 2",
            ["Cerchio 3"] = "Circle 3",
            ["Cerchio 4"] = "Circle 4",
            ["Cerchio 5"] = "Circle 5",
            ["Cerchio 6"] = "Circle 6",
            ["Cerchio 7"] = "Circle 7",
            ["Cerchio 8"] = "Circle 8",
            ["Cerchio 9"] = "Circle 9",
        };

        // one picture per kind of station (by the Italian name of the symbol above), drawn in the colour of its category
        private static readonly Dictionary<string, string> Icons = new()
        {
            ["Polizia"] = "🚔", ["Digipeater"] = "📡", ["Cluster DX"] = "🌐", ["Gateway HF"] = "🌐", ["Gateway"] = "🌐", ["IGate"] = "🌐", ["TCP/IP"] = "🌐",
            ["Aereo piccolo"] = "✈", ["Aereo grande"] = "✈", ["Aliante"] = "🪂", ["Stazione satellitare"] = "🛰", ["Sedia a rotelle"] = "♿",
            ["Motoslitta"] = "🛷", ["Croce Rossa"] = "✚", ["Boy Scout"] = "⚜", ["Casa"] = "🏠", ["Telefono"] = "☎", ["Fuoco"] = "🔥",
            ["Campeggio"] = "⛺", ["Moto"] = "🏍", ["Treno"] = "🚆", ["Auto"] = "🚗", ["File server"] = "🖥", ["Uragano"] = "🌀",
            ["Assistenza"] = "🛠", ["BBS"] = "💾", ["Canoa"] = "🛶", ["Occhio"] = "👁", ["Trattore"] = "🚜", ["Griglia"] = "▦", ["Hotel"] = "🏨",
            ["Scuola"] = "🏫", ["MacAPRS"] = "🍎", ["Stazione NTS"] = "✉", ["Pallone"] = "🎈", ["Pallone meteo"] = "🎈", ["Camper"] = "🚐",
            ["Shuttle"] = "🚀", ["SSTV"] = "📺", ["Autobus"] = "🚌", ["Furgone TV"] = "📺", ["Servizio meteo"] = "🌦", ["Stazione meteo"] = "🌦",
            ["Stazione NWS"] = "🌦", ["Elicottero"] = "🚁", ["Yacht"] = "⛵", ["Podista"] = "🏃", ["Triangolo DF"] = "△", ["Posta"] = "📮",
            ["Parabola"] = "📡", ["Ambulanza"] = "🚑", ["Bicicletta"] = "🚲", ["Incident Command Post"] = "🏕", ["Vigili del fuoco"] = "🚒",
            ["Cavallo"] = "🐎", ["Autopompa"] = "🚒", ["Ospedale"] = "🏥", ["Isola IOTA"] = "🏝", ["Jeep"] = "🚙", ["SUV"] = "🚙", ["Camion"] = "🚚",
            ["Portatile"] = "📻", ["Kenwood"] = "📻", ["Ripetitore Mic-E"] = "📡", ["Ripetitore"] = "📡", ["Nodo"] = "🔗", ["Centro operativo"] = "🏢",
            ["Cane"] = "🐕", ["Nave"] = "🚢", ["Stazione di servizio"] = "⛽", ["Camion grande"] = "🚛", ["Furgone"] = "🚐", ["Acqua"] = "💧",
            ["xAPRS"] = "✖", ["Yagi"] = "📡", ["Emergenza"] = "🚨", ["Incidente"] = "⚠", ["Faro"] = "⚓", ["Box"] = "▣", ["Arrow"] = "➤",
            ["Punto rosso"] = "●", ["Cerchio"] = "◯",
        };

        private static string ItalianName(char table, char code)
        {
            var dict = table == '/' ? Primary : Alternate;
            return dict.TryGetValue(code, out var v) ? v.Name : "";
        }

        /// <summary>The picture for a symbol (an emoji or a symbol character); a category picture when the symbol is not in the table.</summary>
        public static string Icon(char table, char code, AprsCategory category)
        {
            var name = ItalianName(table, code);
            if (name.StartsWith("Cerchio", System.StringComparison.Ordinal)) return "◯";
            if (Icons.TryGetValue(name, out var icon)) return icon;
            return category switch
            {
                AprsCategory.Fixed => "🏠", AprsCategory.Mobile => "🚗", AprsCategory.Infrastructure => "📡", AprsCategory.Weather => "🌦", AprsCategory.Object => "📍",
                _ => "●",
            };
        }

        public static string Name(char table, char code)
        {
            var dict = table == '/' ? Primary : Alternate;
            if (!dict.TryGetValue(code, out var v)) return Loc.T("Simbolo ", "Symbol ") + table + code;
            return Loc.Italian ? v.Name : Loc.T(v.Name, English.TryGetValue(v.Name, out var en) ? en : v.Name);
        }

        public static AprsCategory Category(char table, char code)
        {
            var dict = table == '/' ? Primary : Alternate;
            return dict.TryGetValue(code, out var v) ? v.Category : AprsCategory.Other;
        }
    }
}
