using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SDRCrew.Web.Services.Ais;
using TAOSW.DSC_Decoder.Core.Domain;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>A GMDSS DSC call (ITU-R M.493) in a form the interface can show: translated codes, country of the MMSI and numeric position.</summary>
    public sealed class DscCall
    {
        public DateTime TimeUtc { get; init; } = DateTime.UtcNow;
        public bool IsDistress { get; init; }
        public bool Valid { get; init; }
        /// <summary>Kind of call, in words ("Soccorso", "Tutte le navi"...).</summary>
        public string FormatText { get; init; } = "";
        public string CategoryText { get; init; } = "";
        public string From { get; init; } = "";
        public string FromCountry { get; init; } = "";
        public string FromKind { get; init; } = "";
        public string To { get; init; } = "";
        public string ToCountry { get; init; } = "";
        public string ToKind { get; init; } = "";
        public string NatureText { get; init; } = "";
        public string CommandText { get; init; } = "";
        public string Frequency { get; init; } = "";
        public string PositionText { get; init; } = "";
        public string PositionTime { get; init; } = "";
        public double? Lat { get; init; }
        public double? Lon { get; init; }
        /// <summary>Rectangle of an area call: south, west, north, east (degrees).</summary>
        public (double South, double West, double North, double East)? Area { get; init; }
        public string Summary { get; init; } = "";
        /// <summary>Heard on the VHF channel 70 decoder: the station is within radio range of the receiver.</summary>
        public bool IsVhf { get; set; }
    }

    /// <summary>Calls heard by any DSC decoder, shared with the interface (list and map).</summary>
    public static class DscLog
    {
        public static event Action<DscCall>? Received;
        public static void Publish(DscCall c) => Received?.Invoke(c);
    }

    /// <summary>Turns the raw decoder message into a <see cref="DscCall"/>.</summary>
    public static class DscInfo
    {
        private static readonly Regex Pos = new(@"^(\d\d) (\d\d)([NS]) (\d{3}) (\d\d)([EW])$", RegexOptions.Compiled);
        private static readonly Regex Area = new(@"\((NE|NW|SE|SW)\), Reference point: (\d+)°, (\d+)°, Vertical side: (\d+)°, Horizontal side: (\d+)°", RegexOptions.Compiled);

        /// <summary>Position text of the decoder ("45 30N 009 15E") to degrees; false for "not available" (all 9) or a value out of range.</summary>
        public static bool TryParsePosition(string? text, out double lat, out double lon)
        {
            lat = lon = 0;
            if (text == null) return false;
            var m = Pos.Match(text.Trim());
            if (!m.Success) return false;
            int latD = int.Parse(m.Groups[1].Value), latM = int.Parse(m.Groups[2].Value);
            int lonD = int.Parse(m.Groups[4].Value), lonM = int.Parse(m.Groups[5].Value);
            if (latD > 90 || latM > 59 || lonD > 180 || lonM > 59 || (latD == 90 && latM > 0) || (lonD == 180 && lonM > 0)) return false;
            lat = (latD + latM / 60.0) * (m.Groups[3].Value == "S" ? -1 : 1);
            lon = (lonD + lonM / 60.0) * (m.Groups[6].Value == "W" ? -1 : 1);
            return true;
        }

        /// <summary>Rectangle of a geographic-area call. The reference point is its north-west corner; it extends to the south and to the east (ITU-R M.825).</summary>
        public static bool TryParseArea(string? text, out (double South, double West, double North, double East) box)
        {
            box = default;
            if (text == null) return false;
            var m = Area.Match(text);
            if (!m.Success) return false;
            var q = m.Groups[1].Value;
            double lat = int.Parse(m.Groups[2].Value) * (q[0] == 'S' ? -1 : 1);
            double lon = int.Parse(m.Groups[3].Value) * (q[1] == 'W' ? -1 : 1);
            double dv = int.Parse(m.Groups[4].Value), dh = int.Parse(m.Groups[5].Value);
            if (Math.Abs(lat) > 90 || Math.Abs(lon) > 180) return false;
            box = (Math.Max(-90, lat - dv), lon, lat, Math.Min(180, lon + dh));
            return true;
        }

        public static string Format(FormatSpecifier f) => f switch
        {
            FormatSpecifier.DistressAlert => Loc.T("Allarme di soccorso", "Distress alert"),
            FormatSpecifier.AllShipsCall => Loc.T("Chiamata a tutte le navi", "All ships call"),
            FormatSpecifier.GroupCall => Loc.T("Chiamata a un gruppo di navi", "Group call"),
            FormatSpecifier.IndividualStationCall => Loc.T("Chiamata a una stazione", "Individual call"),
            FormatSpecifier.GeographicAreaGroupCall => Loc.T("Chiamata a un'area geografica", "Geographic area call"),
            FormatSpecifier.AutomaticServiceCall => Loc.T("Chiamata di servizio automatico", "Automatic service call"),
            _ => Loc.T("Chiamata non riconosciuta", "Unrecognised call"),
        };

        public static string Category(CategoryOfCall c) => c switch
        {
            CategoryOfCall.Distress => Loc.T("Soccorso", "Distress"),
            CategoryOfCall.Urgency => Loc.T("Urgenza", "Urgency"),
            CategoryOfCall.Safety => Loc.T("Sicurezza", "Safety"),
            CategoryOfCall.Routine => Loc.T("Routine", "Routine"),
            _ => "",
        };

        public static string Nature(NatureOfDistress n) => n switch
        {
            NatureOfDistress.FireExplosion => Loc.T("Incendio, esplosione", "Fire, explosion"),
            NatureOfDistress.Flooding => Loc.T("Falla, allagamento", "Flooding"),
            NatureOfDistress.Collision => Loc.T("Collisione", "Collision"),
            NatureOfDistress.Grounding => Loc.T("Incaglio", "Grounding"),
            NatureOfDistress.ListingInDangerOfCapsizing => Loc.T("Sbandamento, rischio di rovesciarsi", "Listing, in danger of capsizing"),
            NatureOfDistress.Sinking => Loc.T("Affondamento", "Sinking"),
            NatureOfDistress.DisabledAndAdrift => Loc.T("In avaria e alla deriva", "Disabled and adrift"),
            NatureOfDistress.UndesignatedDistress => Loc.T("Pericolo non specificato", "Undesignated distress"),
            NatureOfDistress.AbandoningShip => Loc.T("Abbandono della nave", "Abandoning ship"),
            NatureOfDistress.PiracyArmedRobberyAttack => Loc.T("Pirateria, attacco a mano armata", "Piracy, armed robbery attack"),
            NatureOfDistress.ManOverboard => Loc.T("Uomo in mare", "Man overboard"),
            _ => "",
        };

        public static string Command(FirstCommand c) => c switch
        {
            FirstCommand.AllModesTP => Loc.T("Telefonia, tutti i modi", "Telephony, all modes"),
            FirstCommand.DuplexTP => Loc.T("Telefonia duplex", "Duplex telephony"),
            FirstCommand.Polling => Loc.T("Interrogazione (polling)", "Polling"),
            FirstCommand.UnableToComply => Loc.T("Impossibile eseguire", "Unable to comply"),
            FirstCommand.EndOfCall => Loc.T("Fine della chiamata", "End of call"),
            FirstCommand.Data => Loc.T("Dati", "Data"),
            FirstCommand.J3ETP => Loc.T("Telefonia in SSB (J3E)", "SSB telephony (J3E)"),
            FirstCommand.DistressAcknowledgement => Loc.T("Conferma di soccorso", "Distress acknowledgement"),
            FirstCommand.DistressAlertRelay => Loc.T("Inoltro di soccorso", "Distress alert relay"),
            FirstCommand.TTYFEC => Loc.T("Telescrivente FEC", "Teleprinter FEC"),
            FirstCommand.TTYARQ => Loc.T("Telescrivente ARQ", "Teleprinter ARQ"),
            FirstCommand.Test => Loc.T("Prova (test)", "Test"),
            FirstCommand.ShipPositionOrLocationRegistrationUpdating => Loc.T("Aggiornamento di posizione", "Position update"),
            _ => "",
        };

        /// <summary>Who an MMSI belongs to, from its shape: coast station (00MID), group (0MID), ship (MID), or a special range.</summary>
        public static (string Kind, string Country) Who(string mmsi)
        {
            if (mmsi.Length != 9 || !mmsi.All(char.IsDigit) || !int.TryParse(mmsi, out var n)) return ("", "");
            string kind;
            if (mmsi.StartsWith("00")) kind = Loc.T("stazione costiera", "coast station");
            else if (mmsi.StartsWith("111")) kind = Loc.T("aeromobile SAR", "SAR aircraft");
            else if (mmsi.StartsWith("970")) kind = "AIS-SART";
            else if (mmsi.StartsWith("972")) kind = Loc.T("uomo in mare (MOB)", "man overboard (MOB)");
            else if (mmsi.StartsWith("974")) kind = "EPIRB-AIS";
            else if (mmsi.StartsWith("99")) kind = Loc.T("aiuto alla navigazione", "aid to navigation");
            else if (mmsi.StartsWith("0")) kind = Loc.T("gruppo di navi", "group of ships");
            else kind = Loc.T("nave", "ship");
            string? country = null;
            try { country = AisDecoder.Country(n); } catch { }
            return (kind, country ?? "");
        }

        public static DscCall From(DSCMessage m)
        {
            var distress = m.Format == FormatSpecifier.DistressAlert || m.Category == CategoryOfCall.Distress;
            var from = Who(m.From ?? "");
            var toAll = string.Equals(m.To, "ALL SHIPS", StringComparison.OrdinalIgnoreCase);
            var to = toAll ? ("", "") : Who(m.To ?? "");
            var toText = toAll ? Loc.T("Tutte le navi", "All ships") : m.Format == FormatSpecifier.GeographicAreaGroupCall ? Loc.T("Area geografica", "Geographic area") : m.To ?? "";

            double? lat = null, lon = null;
            if (TryParsePosition(m.Position, out var la, out var lo)) { lat = la; lon = lo; }
            (double, double, double, double)? area = null;
            if (m.Format == FormatSpecifier.GeographicAreaGroupCall && TryParseArea(m.To, out var box)) area = box;

            var nature = m.Nature is { } nn ? Nature(nn) : m.NatureDescription ?? "";
            var inv = CultureInfo.InvariantCulture;
            var posText = lat != null && lon != null ? $"{Math.Abs(lat.Value).ToString("0.000", inv)}°{(lat >= 0 ? "N" : "S")}  {Math.Abs(lon.Value).ToString("0.000", inv)}°{(lon >= 0 ? "E" : "W")}" : "";
            var posTime = distress && m.Time is { } t ? t.ToString("HH:mm", inv) + " UTC" : "";
            var cmd = m.Format == FormatSpecifier.DistressAlert ? "" : Command(m.TC1);

            var parts = new List<string> { Format(m.Format) };
            if (!distress && Category(m.Category) is { Length: > 0 } cat) parts.Add(cat);
            if (nature.Length > 0) parts.Add(nature);

            return new DscCall
            {
                IsDistress = distress,
                Valid = m.Status == "OK",
                FormatText = Format(m.Format),
                CategoryText = Category(m.Category),
                From = m.From ?? "",
                FromKind = from.Kind,
                FromCountry = from.Country,
                To = toText,
                ToCountry = to.Item2,
                ToKind = to.Item1,
                NatureText = nature,
                CommandText = cmd,
                Frequency = m.Frequency ?? "",
                PositionText = posText,
                PositionTime = posTime,
                Lat = lat,
                Lon = lon,
                Area = area is { } a ? (a.Item1, a.Item2, a.Item3, a.Item4) : null,
                Summary = string.Join(" · ", parts),
            };
        }
    }
}
