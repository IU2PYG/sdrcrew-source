using System.Globalization;
using SDRCrew.Web.Services.Ais;

namespace SDRCrew.Desktop.Views.Ais
{
    // Names of the AIS codes (navigational status, ship type, station class), Italian or English with the app language.
    public static class AisTexts
    {
        private static string L(string it, string en) => SDRCrew.Web.Loc.T(it, en);

        public static string NavStatus(int? code) => code switch
        {
            0 => L("In navigazione a motore", "Under way using engine"),
            1 => L("All'ancora", "At anchor"),
            2 => L("Non governabile", "Not under command"),
            3 => L("Manovrabilità limitata", "Restricted manoeuvrability"),
            4 => L("Limitato dall'immersione", "Constrained by draught"),
            5 => L("Ormeggiata", "Moored"),
            6 => L("Incagliata", "Aground"),
            7 => L("Impegnata nella pesca", "Engaged in fishing"),
            8 => L("In navigazione a vela", "Under way sailing"),
            11 => L("Rimorchio (poppa)", "Power-driven vessel towing astern"),
            12 => L("Spinta o rimorchio a lato", "Power-driven vessel pushing ahead / towing alongside"),
            14 => L("AIS-SART / MOB / EPIRB attivo", "AIS-SART / MOB / EPIRB active"),
            15 => "",
            _ => "",
        };

        public static string AidType(int? code) => code switch
        {
            1 => L("Punto di riferimento", "Reference point"),
            2 => "RACON",
            3 => L("Struttura fissa offshore", "Fixed offshore structure"),
            5 => L("Faro senza settori", "Light, without sectors"),
            6 => L("Faro con settori", "Light, with sectors"),
            7 => L("Allineamento anteriore", "Leading light front"),
            8 => L("Allineamento posteriore", "Leading light rear"),
            9 => L("Meda cardinale Nord", "Beacon, cardinal N"),
            10 => L("Meda cardinale Est", "Beacon, cardinal E"),
            11 => L("Meda cardinale Sud", "Beacon, cardinal S"),
            12 => L("Meda cardinale Ovest", "Beacon, cardinal W"),
            13 => L("Meda laterale di sinistra", "Beacon, port hand"),
            14 => L("Meda laterale di dritta", "Beacon, starboard hand"),
            15 => L("Meda canale preferenziale sinistra", "Beacon, preferred channel port hand"),
            16 => L("Meda canale preferenziale dritta", "Beacon, preferred channel starboard hand"),
            17 => L("Meda pericolo isolato", "Beacon, isolated danger"),
            18 => L("Meda acque sicure", "Beacon, safe water"),
            19 => L("Meda speciale", "Beacon, special mark"),
            20 => L("Boa cardinale Nord", "Cardinal mark N"),
            21 => L("Boa cardinale Est", "Cardinal mark E"),
            22 => L("Boa cardinale Sud", "Cardinal mark S"),
            23 => L("Boa cardinale Ovest", "Cardinal mark W"),
            24 => L("Boa laterale di sinistra", "Port hand mark"),
            25 => L("Boa laterale di dritta", "Starboard hand mark"),
            26 => L("Boa canale preferenziale sinistra", "Preferred channel port hand"),
            27 => L("Boa canale preferenziale dritta", "Preferred channel starboard hand"),
            28 => L("Boa pericolo isolato", "Isolated danger"),
            29 => L("Boa acque sicure", "Safe water"),
            30 => L("Boa speciale", "Special mark"),
            31 => L("Battello faro / piattaforma", "Light vessel / LANBY / rig"),
            _ => code is > 0 ? L("Aiuto alla navigazione", "Aid to navigation") : "",
        };

        public static string ShipType(int? code)
        {
            if (code is null or 0) return "";
            var c = code.Value;
            return c switch
            {
                20 => L("Wing in ground", "Wing in ground"),
                30 => L("Peschereccio", "Fishing"),
                31 or 32 => L("Rimorchiatore", "Towing"),
                33 => L("Draga", "Dredging"),
                34 => L("Operazioni subacquee", "Diving operations"),
                35 => L("Militare", "Military"),
                36 => L("Barca a vela", "Sailing"),
                37 => L("Diporto", "Pleasure craft"),
                50 => L("Pilota", "Pilot vessel"),
                51 => L("Ricerca e soccorso", "Search and rescue"),
                52 => L("Rimorchiatore", "Tug"),
                53 => L("Mezzo portuale", "Port tender"),
                54 => L("Antinquinamento", "Anti-pollution"),
                55 => L("Forze dell'ordine", "Law enforcement"),
                58 => L("Mezzo medico", "Medical transport"),
                59 => L("Non belligerante", "Non-combatant ship"),
                >= 40 and <= 49 => L("Mezzo veloce", "High-speed craft"),
                >= 60 and <= 69 => L("Passeggeri", "Passenger"),
                >= 70 and <= 79 => L("Mercantile", "Cargo"),
                >= 80 and <= 89 => L("Petroliera / cisterna", "Tanker"),
                >= 90 and <= 99 => L("Altro", "Other"),
                _ => L("Tipo " + c, "Type " + c),
            };
        }

        /// <summary>One picture (emoji) for the kind of vessel: by ship type, or by class for a station, a buoy or an aircraft.</summary>
        public static string Icon(AisVessel v)
        {
            switch (v.Class)
            {
                case AisClass.BaseStation: return "📡";
                case AisClass.AidToNavigation: return v.AidType is >= 5 and <= 8 ? "🗼" : "📍";
                case AisClass.SarAircraft: return "🚁";
            }
            return (v.ShipType ?? 0) switch
            {
                20 => "🛩",
                30 => "🎣",
                31 or 32 or 52 => "⚓",
                33 => "🏗",
                34 or 54 => "🌊",
                35 => "🎖",
                36 => "⛵",
                37 => "🛥",
                50 or 53 => "🚤",
                51 => "🆘",
                55 => "🚔",
                58 => "🚑",
                >= 40 and <= 49 => "🚤",
                >= 60 and <= 69 => "⛴",
                >= 70 and <= 79 => "🚢",
                >= 80 and <= 89 => "🛢",
                _ => v.Class == AisClass.ClassB ? "🛥" : "🚢",
            };
        }

        public static string Class(AisClass c) => c switch
        {
            AisClass.ClassA => L("Classe A", "Class A"),
            AisClass.ClassB => L("Classe B", "Class B"),
            AisClass.BaseStation => L("Stazione a terra", "Base station"),
            AisClass.AidToNavigation => L("Ausilio alla navigazione", "Aid to navigation"),
            AisClass.SarAircraft => L("Aereo SAR", "SAR aircraft"),
            _ => "",
        };
    }
}
