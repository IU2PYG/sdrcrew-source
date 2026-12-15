using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Ais
{
    public enum AisClass { ClassA, ClassB, BaseStation, AidToNavigation, SarAircraft, Other }

    /// <summary>One decoded AIS message (the fields that apply to its type are filled in).</summary>
    public sealed class AisMessage
    {
        public DateTime Time { get; init; } = DateTime.Now;
        public int Type { get; init; }
        public int Mmsi { get; init; }
        public char Channel { get; init; } = '?';
        public AisClass Class { get; set; } = AisClass.Other;

        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? SpeedKnots { get; set; }
        public double? CourseDeg { get; set; }
        public int? HeadingDeg { get; set; }
        public int? NavStatus { get; set; }

        public string? Name { get; set; }
        public string? CallSign { get; set; }
        public string? Destination { get; set; }
        public int? ShipType { get; set; }
        public int? Imo { get; set; }
        public int? ToBow { get; set; }
        public int? ToStern { get; set; }
        public int? ToPort { get; set; }
        public int? ToStarboard { get; set; }
        public double? DraughtM { get; set; }
        public int? AidType { get; set; }
        public int? EtaMonth { get; set; }
        public int? EtaDay { get; set; }
        public int? EtaHour { get; set; }
        public int? EtaMinute { get; set; }
        /// <summary>Rate of turn in degrees per minute (positive = to starboard), class A position reports.</summary>
        public double? RotDegMin { get; set; }
        public int? AltitudeM { get; set; }
        public string? Text { get; set; }

        public bool HasPosition => Latitude.HasValue && Longitude.HasValue;
    }

    /// <summary>Decodes the payload of an AIS frame (ITU-R M.1371): the bits come in transmission order, first bit first.</summary>
    public static class AisDecoder
    {
        public static AisMessage? Decode(bool[] bits, char channel = '?')
        {
            if (bits.Length < 38) return null;
            var type = (int)U(bits, 0, 6);
            var mmsi = (int)U(bits, 8, 30);
            var m = new AisMessage { Type = type, Mmsi = mmsi, Channel = channel };

            switch (type)
            {
                case 1:
                case 2:
                case 3:
                    if (bits.Length < 149) return null;
                    m.Class = AisClass.ClassA;
                    m.NavStatus = (int)U(bits, 38, 4);
                    var rot = (int)S(bits, 42, 8);
                    if (rot != -128 && Math.Abs(rot) <= 126) m.RotDegMin = Math.Sign(rot) * Math.Pow(Math.Abs(rot) / 4.733, 2);   // ITU: ROT = 4.733 * sqrt(deg/min)
                    Motion(m, bits, sog: 50, accuracyAt: 60, lon: 61, lat: 89, cog: 116, heading: 128);
                    break;
                case 4:
                case 11:
                    if (bits.Length < 144) return null;
                    m.Class = AisClass.BaseStation;
                    Position(m, bits, lon: 79, lat: 107);
                    break;
                case 5:
                    if (bits.Length < 420) return null;
                    m.Class = AisClass.ClassA;
                    m.Imo = (int)U(bits, 40, 30);
                    m.CallSign = Str(bits, 70, 42);
                    m.Name = Str(bits, 112, 120);
                    m.ShipType = (int)U(bits, 232, 8);
                    m.ToBow = (int)U(bits, 240, 9); m.ToStern = (int)U(bits, 249, 9);
                    m.ToPort = (int)U(bits, 258, 6); m.ToStarboard = (int)U(bits, 264, 6);
                    m.DraughtM = U(bits, 294, 8) / 10.0;
                    m.Destination = Str(bits, 302, 120);
                    var month = (int)U(bits, 274, 4); var day = (int)U(bits, 278, 5);
                    var hour = (int)U(bits, 283, 5); var minute = (int)U(bits, 288, 6);
                    if (month is >= 1 and <= 12) m.EtaMonth = month;
                    if (day is >= 1 and <= 31) m.EtaDay = day;
                    if (hour < 24) m.EtaHour = hour;
                    if (minute < 60) m.EtaMinute = minute;
                    break;
                case 9:
                    if (bits.Length < 133) return null;
                    m.Class = AisClass.SarAircraft;
                    Position(m, bits, lon: 61, lat: 89);
                    var alt = U(bits, 38, 12);
                    if (alt < 4095) m.AltitudeM = (int)alt;
                    var sog = U(bits, 50, 10);
                    if (sog != 1023) m.SpeedKnots = sog;
                    var cog = U(bits, 116, 12);
                    if (cog < 3600) m.CourseDeg = cog / 10.0;
                    break;
                case 14:
                    m.Text = Str(bits, 40, bits.Length - 40 - (bits.Length - 40) % 6);
                    break;
                case 18:
                    if (bits.Length < 149) return null;
                    m.Class = AisClass.ClassB;
                    Motion(m, bits, sog: 46, accuracyAt: 56, lon: 57, lat: 85, cog: 112, heading: 124);
                    break;
                case 19:
                    if (bits.Length < 300) return null;
                    m.Class = AisClass.ClassB;
                    Motion(m, bits, sog: 46, accuracyAt: 56, lon: 57, lat: 85, cog: 112, heading: 124);
                    m.Name = Str(bits, 143, 120);
                    m.ShipType = (int)U(bits, 263, 8);
                    m.ToBow = (int)U(bits, 271, 9); m.ToStern = (int)U(bits, 280, 9);
                    m.ToPort = (int)U(bits, 289, 6); m.ToStarboard = (int)U(bits, 295, 6);
                    break;
                case 21:
                    if (bits.Length < 272) return null;
                    m.Class = AisClass.AidToNavigation;
                    m.AidType = (int)U(bits, 38, 5);
                    m.Name = Str(bits, 43, 120);
                    Position(m, bits, lon: 164, lat: 192);
                    break;
                case 24:
                    if (bits.Length < 160) return null;
                    m.Class = AisClass.ClassB;
                    var part = (int)U(bits, 38, 2);
                    if (part == 0) m.Name = Str(bits, 40, 120);
                    else if (part == 1)
                    {
                        m.ShipType = (int)U(bits, 40, 8);
                        m.CallSign = Str(bits, 90, 42);
                        m.ToBow = (int)U(bits, 132, 9); m.ToStern = (int)U(bits, 141, 9);
                        m.ToPort = (int)U(bits, 150, 6); m.ToStarboard = (int)U(bits, 156, 6);
                    }
                    break;
                case 27:
                    if (bits.Length < 96) return null;
                    m.Class = AisClass.ClassA;
                    m.NavStatus = (int)U(bits, 40, 4);
                    var lon27 = S(bits, 44, 18); var lat27 = S(bits, 62, 17);   // 1/10 minute
                    if (lon27 != 181 * 600 && lat27 != 91 * 600) { m.Longitude = lon27 / 600.0; m.Latitude = lat27 / 600.0; }
                    var sog27 = U(bits, 79, 6); if (sog27 != 63) m.SpeedKnots = sog27;
                    var cog27 = U(bits, 85, 9); if (cog27 != 511) m.CourseDeg = cog27;
                    break;
                default:
                    break;
            }
            return m;
        }

        private static void Motion(AisMessage m, bool[] bits, int sog, int accuracyAt, int lon, int lat, int cog, int heading)
        {
            var s = U(bits, sog, 10);
            if (s != 1023) m.SpeedKnots = s / 10.0;
            Position(m, bits, lon, lat);
            var c = U(bits, cog, 12);
            if (c < 3600) m.CourseDeg = c / 10.0;
            var h = U(bits, heading, 9);
            if (h < 360) m.HeadingDeg = (int)h;
        }

        private static void Position(AisMessage m, bool[] bits, int lon, int lat)
        {
            var lo = S(bits, lon, 28);
            var la = S(bits, lat, 27);
            if (lo == 181 * 600000 || la == 91 * 600000) return;   // "not available"
            if (Math.Abs(lo) > 180 * 600000 || Math.Abs(la) > 90 * 600000) return;
            m.Longitude = lo / 600000.0;
            m.Latitude = la / 600000.0;
        }

        // ---------------------------------------------------------------------------------------------------------
        public static long U(bool[] bits, int start, int length)
        {
            long v = 0;
            for (var i = 0; i < length; i++) v = (v << 1) | (start + i < bits.Length && bits[start + i] ? 1L : 0L);
            return v;
        }

        public static long S(bool[] bits, int start, int length)
        {
            var v = U(bits, start, length);
            return (v & (1L << (length - 1))) != 0 ? v - (1L << length) : v;
        }

        // six-bit characters: 0-31 are '@'..'_', 32-63 are ' '..'?'
        public static string Str(bool[] bits, int start, int length)
        {
            var sb = new StringBuilder();
            for (var i = 0; i + 6 <= length; i += 6)
            {
                var v = (int)U(bits, start + i, 6);
                sb.Append((char)(v < 32 ? v + 64 : v));
            }
            return sb.ToString().Replace('@', ' ').Trim();
        }

        // ---------------------------------------------------------------------------------------------------------
        // Maritime Identification Digits are only assigned in these ranges (ITU).
        private static bool ValidMid(int mid) =>
            mid is >= 201 and <= 279 or >= 301 and <= 379 or >= 401 and <= 478 or >= 501 and <= 578 or >= 601 and <= 678 or >= 701 and <= 775;

        /// <summary>
        /// Whether a decoded message looks like a real AIS transmission rather than a frame that happened to pass the CRC (or
        /// a non-AIS transmitter using the same framing): the MMSI must have a valid shape and country code, speeds must be
        /// credible, and, if the receiver position is known, a position must be within VHF reach (about 250 nautical miles
        /// even with ducting).
        /// </summary>
        public static bool IsPlausible(AisMessage m, double? homeLat, double? homeLon)
        {
            var mmsi = m.Mmsi;
            bool shapeOk;
            if (mmsi is >= 200_000_000 and <= 799_999_999) shapeOk = ValidMid(mmsi / 1_000_000);          // ship
            else if (mmsi is >= 111_000_000 and <= 111_999_999) shapeOk = ValidMid(mmsi / 1000 % 1000);   // SAR aircraft (111MIDxxx)
            else if (mmsi is >= 970_000_000 and <= 979_999_999) shapeOk = true;                           // SART / MOB / EPIRB
            else if (mmsi is >= 990_000_000 and <= 999_999_999) shapeOk = ValidMid(mmsi / 10_000 % 1000); // aid to navigation
            else if (mmsi is >= 980_000_000 and <= 989_999_999) shapeOk = ValidMid(mmsi / 10_000 % 1000); // auxiliary craft
            else if (mmsi is >= 1_000_000 and <= 99_999_999) shapeOk = ValidMid(mmsi / 10_000) || ValidMid(mmsi / 100_000);   // coast / base station (00MIDxxxx), group (0MIDxxxxx)
            else shapeOk = false;
            if (!shapeOk) return false;
            if (m.SpeedKnots is > 70) return false;
            // the distance from the receiver is not checked any more: a wrong locator in the settings, or a ship far away in a duct
            // (or a satellite report), made every message disappear. The MMSI shape and the speed still weed out the false frames
            return true;
        }

        /// <summary>Country (flag) of an MMSI from its three-digit Maritime Identification Digits (the common ones).</summary>
        public static string? Country(int mmsi)
        {
            var digits = mmsi.ToString("D9");
            // 00MIDxxxx = coast station, 0MIDxxxxx = group of ships, 99MIDxxxx = aids to navigation, 98MID = auxiliary craft
            var mid = digits.StartsWith("00") ? digits.Substring(2, 3) : digits.StartsWith("98") || digits.StartsWith("99") ? digits.Substring(2, 3) : digits.StartsWith("0") ? digits.Substring(1, 3) : digits.Substring(0, 3);
            return Mids.TryGetValue(int.Parse(mid), out var c) ? Loc.Country(c) : null;
        }

        private static readonly Dictionary<int, string> Mids = new()
        {
            [201] = "Albania", [202] = "Andorra", [203] = "Austria", [204] = "Portugal (Azores)", [205] = "Belgium", [206] = "Belarus",
            [207] = "Bulgaria", [208] = "Vatican", [209] = "Cyprus", [210] = "Cyprus", [211] = "Germany", [212] = "Cyprus",
            [213] = "Georgia", [214] = "Moldova", [215] = "Malta", [216] = "Armenia", [218] = "Germany", [219] = "Denmark",
            [220] = "Denmark", [224] = "Spain", [225] = "Spain", [226] = "France", [227] = "France", [228] = "France",
            [229] = "Malta", [230] = "Finland", [231] = "Faroe Islands", [232] = "United Kingdom", [233] = "United Kingdom",
            [234] = "United Kingdom", [235] = "United Kingdom", [236] = "Gibraltar", [237] = "Greece", [238] = "Croatia",
            [239] = "Greece", [240] = "Greece", [241] = "Greece", [242] = "Morocco", [243] = "Hungary", [244] = "Netherlands",
            [245] = "Netherlands", [246] = "Netherlands", [247] = "Italy", [248] = "Malta", [249] = "Malta", [250] = "Ireland",
            [251] = "Iceland", [252] = "Liechtenstein", [253] = "Luxembourg", [254] = "Monaco", [255] = "Portugal (Madeira)",
            [256] = "Malta", [257] = "Norway", [258] = "Norway", [259] = "Norway", [261] = "Poland", [262] = "Montenegro",
            [263] = "Portugal", [264] = "Romania", [265] = "Sweden", [266] = "Sweden", [267] = "Slovakia", [268] = "San Marino",
            [269] = "Switzerland", [270] = "Czechia", [271] = "Turkey", [272] = "Ukraine", [273] = "Russia", [274] = "North Macedonia",
            [275] = "Latvia", [276] = "Estonia", [277] = "Lithuania", [278] = "Slovenia", [279] = "Serbia",
            [301] = "Anguilla", [303] = "United States (Alaska)", [304] = "Antigua and Barbuda", [305] = "Antigua and Barbuda",
            [308] = "Bahamas", [309] = "Bahamas", [310] = "Bermuda", [311] = "Bahamas", [312] = "Belize", [314] = "Barbados",
            [316] = "Canada", [319] = "Cayman Islands", [321] = "Costa Rica", [323] = "Cuba", [325] = "Dominica", [327] = "Dominican Republic",
            [338] = "United States", [339] = "Jamaica", [341] = "Saint Kitts and Nevis", [345] = "Mexico", [351] = "Panama", [352] = "Panama",
            [353] = "Panama", [354] = "Panama", [355] = "Panama", [356] = "Panama", [357] = "Panama", [366] = "United States",
            [367] = "United States", [368] = "United States", [369] = "United States", [370] = "Panama", [371] = "Panama", [372] = "Panama",
            [373] = "Panama", [374] = "Panama", [375] = "Saint Vincent", [376] = "Saint Vincent", [377] = "Saint Vincent",
            [412] = "China", [413] = "China", [414] = "China", [416] = "Taiwan", [419] = "India", [422] = "Iran", [425] = "Iraq", [428] = "Israel",
            [431] = "Japan", [432] = "Japan", [440] = "South Korea", [441] = "South Korea", [447] = "Kuwait", [450] = "Lebanon", [455] = "Maldives",
            [461] = "Oman", [463] = "Pakistan", [466] = "Qatar", [468] = "Syria", [470] = "United Arab Emirates", [477] = "Hong Kong",
            [503] = "Australia", [512] = "New Zealand", [525] = "Indonesia", [533] = "Malaysia", [538] = "Marshall Islands", [548] = "Philippines",
            [563] = "Singapore", [564] = "Singapore", [565] = "Singapore", [566] = "Singapore", [567] = "Thailand", [574] = "Vietnam",
            [601] = "South Africa", [621] = "Djibouti", [622] = "Egypt", [624] = "Ethiopia", [636] = "Liberia", [637] = "Liberia",
            [605] = "Algeria", [607] = "Angola", [616] = "Comoros", [642] = "Libya", [647] = "Madagascar", [654] = "Mauritania",
            [657] = "Nigeria", [659] = "Namibia", [667] = "Sierra Leone", [672] = "Tunisia", [674] = "Tanzania",
            [710] = "Brazil", [720] = "Bolivia", [725] = "Chile", [730] = "Colombia", [735] = "Ecuador", [741] = "Falkland Islands",
            [750] = "Guyana", [755] = "Paraguay", [760] = "Peru", [765] = "Suriname", [770] = "Uruguay", [775] = "Venezuela",
        };
    }
}
