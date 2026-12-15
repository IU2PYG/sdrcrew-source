using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SDRCrew.Web.Services.Aprs
{
    /// <summary>Decodes the information field of an APRS packet (APRS101): positions (plain, compressed, Mic-E), messages,
    /// objects and items, weather, status and telemetry.</summary>
    public static class AprsParser
    {
        private const double KnotsToKmh = 1.852, FeetToM = 0.3048, MphToMs = 0.44704;
        private static readonly Regex AltitudeRx = new(@"/A=(-?\d{6})", RegexOptions.Compiled);
        private static readonly Regex CourseSpeedRx = new(@"^(\d{3})/(\d{3})", RegexOptions.Compiled);

        public static AprsPacket Parse(Ax25Frame frame, DateTime time)
        {
            var packet = new AprsPacket
            {
                Time = time,
                Source = frame.Source,
                Destination = frame.Destination,
                Path = frame.Path,
                Raw = frame.ToTnc2(),
                Name = frame.Source,
            };
            var info = frame.Info;
            if (info.Length == 0) return packet;

            var dti = (char)info[0];
            try
            {
                switch (dti)
                {
                    case '!':
                    case '=':
                        ParsePosition(packet, Text(info, 1), withTimestamp: false);
                        break;
                    case '/':
                    case '@':
                        if (info.Length > 8) ParsePosition(packet, Text(info, 8), withTimestamp: true);
                        break;
                    case '`':
                    case '\'':
                        ParseMicE(packet, frame.Destination, info);
                        break;
                    case ':':
                        ParseMessage(packet, Text(info, 1));
                        break;
                    case ';':
                        ParseObject(packet, Text(info, 1));
                        break;
                    case ')':
                        ParseItem(packet, Text(info, 1));
                        break;
                    case '_':
                        ParsePositionlessWeather(packet, Text(info, 1));
                        break;
                    case '>':
                        packet.Kind = AprsKind.Status;
                        packet.Comment = Text(info, 1).Trim();
                        break;
                    case 'T':
                        packet.Kind = AprsKind.Telemetry;
                        packet.Comment = Text(info, 1).Trim();
                        break;
                    case '}':
                        packet.Kind = AprsKind.ThirdParty;
                        packet.Comment = Text(info, 1).Trim();
                        break;
                    default:
                        packet.Kind = AprsKind.Other;
                        packet.Comment = Text(info, 0).Trim();
                        break;
                }
            }
            catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or ArgumentException or OverflowException)
            {
                // malformed field: keep what was decoded so far
            }
            return packet;
        }

        private static string Text(byte[] info, int from) => Encoding.Latin1.GetString(info, from, info.Length - from);

        // ---------------------------------------------------------------------------------------------------------
        // positions

        private static void ParsePosition(AprsPacket p, string s, bool withTimestamp)
        {
            p.Kind = AprsKind.Position;
            if (s.Length == 0) return;

            string comment;
            if (char.IsDigit(s[0]) || s[0] == ' ')
            {
                // DDMM.mmN/DDDMM.mmW$ ...
                if (s.Length < 19) { p.Comment = s; return; }
                p.Latitude = ParseLat(s.Substring(0, 8));
                p.SymbolTable = s[8];
                p.Longitude = ParseLon(s.Substring(9, 9));
                p.SymbolCode = s[18];
                comment = s.Substring(19);
                if (CourseSpeedRx.Match(comment) is { Success: true } cs)
                {
                    p.CourseDeg = double.Parse(cs.Groups[1].Value, CultureInfo.InvariantCulture);
                    p.SpeedKmh = double.Parse(cs.Groups[2].Value, CultureInfo.InvariantCulture) * KnotsToKmh;
                    comment = comment.Substring(7);
                }
            }
            else
            {
                // compressed: table, 4 bytes lat, 4 bytes lon, symbol code, cs (2), type
                if (s.Length < 13) { p.Comment = s; return; }
                p.SymbolTable = s[0];
                p.Latitude = 90 - Base91(s, 1, 4) / 380926.0;
                p.Longitude = -180 + Base91(s, 5, 4) / 190463.0;
                p.SymbolCode = s[9];
                int c = s[10] - 33, sp = s[11] - 33, type = s[12] - 33;
                if (c >= 0 && c <= 89)
                {
                    p.CourseDeg = c * 4;
                    p.SpeedKmh = (Math.Pow(1.08, sp) - 1) * KnotsToKmh;
                }
                else if ((type & 0x18) == 0x10)
                    p.AltitudeM = Math.Pow(1.002, c * 91 + sp) * FeetToM;
                comment = s.Substring(13);
                if (p.SymbolTable is >= 'a' and <= 'j') p.SymbolTable = (char)('0' + (p.SymbolTable - 'a')); // overlay digit
            }

            ExtractAltitude(p, ref comment);
            if (p.SymbolCode == '_') ParseWeatherInComment(p, comment);
            else p.Comment = comment.Trim();
            if (p.Weather != null) { p.Kind = AprsKind.Weather; }
        }

        private static void ExtractAltitude(AprsPacket p, ref string comment)
        {
            var m = AltitudeRx.Match(comment);
            if (!m.Success) return;
            p.AltitudeM = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * FeetToM;
            comment = comment.Remove(m.Index, m.Length);
        }

        private static double ParseLat(string s)
        {
            // DDMM.mmN  (spaces = position ambiguity)
            s = s.Replace(' ', '0');
            var deg = int.Parse(s.Substring(0, 2), CultureInfo.InvariantCulture);
            var min = double.Parse(s.Substring(2, 5), CultureInfo.InvariantCulture);
            var v = deg + min / 60.0;
            return char.ToUpperInvariant(s[7]) == 'S' ? -v : v;
        }

        private static double ParseLon(string s)
        {
            s = s.Replace(' ', '0');
            var deg = int.Parse(s.Substring(0, 3), CultureInfo.InvariantCulture);
            var min = double.Parse(s.Substring(3, 5), CultureInfo.InvariantCulture);
            var v = deg + min / 60.0;
            return char.ToUpperInvariant(s[8]) == 'W' ? -v : v;
        }

        private static long Base91(string s, int at, int count)
        {
            long v = 0;
            for (var i = 0; i < count; i++) v = v * 91 + (s[at + i] - 33);
            return v;
        }

        // ---------------------------------------------------------------------------------------------------------
        // Mic-E: the latitude hides in the destination address, the rest in the first bytes of the information field

        private static void ParseMicE(AprsPacket p, string destination, byte[] info)
        {
            p.Kind = AprsKind.MicE;
            if (info.Length < 9 || destination.Length < 6) return;

            var digits = new int[6];
            for (var i = 0; i < 6; i++)
            {
                var c = destination[i];
                if (c >= '0' && c <= '9') digits[i] = c - '0';
                else if (c >= 'A' && c <= 'J') digits[i] = c - 'A';
                else if (c >= 'P' && c <= 'Y') digits[i] = c - 'P';
                else if (c == 'K' || c == 'L' || c == 'Z') digits[i] = 0; // position ambiguity (space)
                else return;
            }
            var north = destination[3] >= 'P';
            var lonOffset = destination[4] >= 'P';
            var west = destination[5] >= 'P';

            var latDeg = digits[0] * 10 + digits[1];
            var latMin = digits[2] * 10 + digits[3] + (digits[4] * 10 + digits[5]) / 100.0;
            var lat = latDeg + latMin / 60.0;
            p.Latitude = north ? lat : -lat;

            var d = info[1] - 28;
            if (lonOffset) d += 100;
            if (d >= 180 && d <= 189) d -= 80;
            else if (d >= 190 && d <= 199) d -= 190;
            var m = info[2] - 28;
            if (m >= 60) m -= 60;
            var h = info[3] - 28;
            var lon = d + (m + h / 100.0) / 60.0;
            p.Longitude = west ? -lon : lon;

            var sp = (info[4] - 28) * 10 + (info[5] - 28) / 10;
            var course = ((info[5] - 28) % 10) * 100 + (info[6] - 28);
            if (sp >= 800) sp -= 800;
            if (course >= 400) course -= 400;
            p.SpeedKmh = sp * KnotsToKmh;
            p.CourseDeg = course;

            p.SymbolCode = (char)info[7];
            p.SymbolTable = (char)info[8];

            var comment = Encoding.Latin1.GetString(info, 9, info.Length - 9);
            // an optional 3-byte altitude in base 91 ends in '}': "xyz}" = (xyz - 10000) metres
            var brace = comment.IndexOf('}');
            if (brace >= 3)
            {
                var alt = Base91(comment, brace - 3, 3) - 10000;
                p.AltitudeM = alt;
                comment = comment.Remove(brace - 3, 4);
            }
            // leading ']' or '>' : TH-D7/D700 type marker (and a trailing '=' for D710/D72) - not part of the comment
            comment = comment.TrimStart(']', '>', '`', '\'');
            p.Comment = comment.Trim();
        }

        // ---------------------------------------------------------------------------------------------------------
        // messages, objects, items

        private static void ParseMessage(AprsPacket p, string s)
        {
            p.Kind = AprsKind.Message;
            if (s.Length < 10 || s[9] != ':') { p.Comment = s; return; }
            p.MessageTo = s.Substring(0, 9).Trim();
            var text = s.Substring(10);
            var brace = text.LastIndexOf('{');
            if (brace >= 0 && brace >= text.Length - 6)
            {
                p.MessageId = text.Substring(brace + 1).Trim();
                text = text.Substring(0, brace);
            }
            p.MessageText = text;
            p.Comment = text;
        }

        private static void ParseObject(AprsPacket p, string s)
        {
            p.Kind = AprsKind.Object;
            if (s.Length < 17) { p.Comment = s; return; }
            p.Name = s.Substring(0, 9).Trim();
            p.ObjectKilled = s[9] == '_';
            // 7 characters of timestamp, then the position
            ParseEmbeddedPosition(p, s.Substring(17));
            p.Kind = AprsKind.Object;
        }

        private static void ParseItem(AprsPacket p, string s)
        {
            p.Kind = AprsKind.Item;
            var end = s.IndexOfAny(new[] { '!', '_' });
            if (end < 3 || end > 9) { p.Comment = s; return; }
            p.Name = s.Substring(0, end).Trim();
            p.ObjectKilled = s[end] == '_';
            ParseEmbeddedPosition(p, s.Substring(end + 1));
            p.Kind = AprsKind.Item;
        }

        private static void ParseEmbeddedPosition(AprsPacket p, string position) =>
            ParsePosition(p, position, withTimestamp: false);

        // ---------------------------------------------------------------------------------------------------------
        // weather: wind direction/speed first, then letter-coded fields (g gust, t temp F, r/p/P rain, h humidity, b pressure)

        private static void ParsePositionlessWeather(AprsPacket p, string s)
        {
            p.Kind = AprsKind.Weather;
            // MMDDHHMM then the data
            var data = s.Length > 8 ? s.Substring(8) : s;
            p.Weather = ParseWeather(data);
            p.Comment = "";
        }

        private static void ParseWeatherInComment(AprsPacket p, string comment)
        {
            p.Weather = ParseWeather(comment);
            // "ddd/sss" right after a weather symbol is wind direction and speed (mph), not course and speed (knots)
            if (p.CourseDeg.HasValue && p.SpeedKmh.HasValue)
            {
                p.Weather.WindDirDeg = p.CourseDeg;
                p.Weather.WindSpeedMs = p.SpeedKmh.Value / KnotsToKmh * MphToMs;
                p.CourseDeg = null;
                p.SpeedKmh = null;
            }
            p.Comment = "";
        }

        private static AprsWeather ParseWeather(string s)
        {
            var w = new AprsWeather();
            int i = 0;
            // leading "ddd/sss" (positional) or "cDDDsSSS" (positionless)
            if (s.Length >= 7 && s[3] == '/')
            {
                w.WindDirDeg = Num(s, 0, 3);
                w.WindSpeedMs = Num(s, 4, 3) * MphToMs;
                i = 7;
            }
            while (i < s.Length)
            {
                var c = s[i];
                int len = c switch
                {
                    'c' or 's' or 'g' or 't' or 'r' or 'p' or 'P' or 'L' or 'l' or '#' => 3,
                    'h' => 2,
                    'b' => 5,
                    _ => 0,
                };
                if (len == 0 || i + 1 + len > s.Length) break;
                var v = Num(s, i + 1, len);
                switch (c)
                {
                    case 'c': w.WindDirDeg = v; break;
                    case 's': w.WindSpeedMs = v * MphToMs; break;
                    case 'g': w.GustMs = v * MphToMs; break;
                    case 't': w.TempC = (v - 32) * 5 / 9; break;
                    case 'r': w.RainLastHourMm = v * 0.254; break;
                    case 'p': w.RainLast24hMm = v * 0.254; break;
                    case 'P': w.RainSinceMidnightMm = v * 0.254; break;
                    case 'h': w.HumidityPct = v == 0 ? 100 : v; break;
                    case 'b': w.PressureHpa = v / 10.0; break;
                }
                i += 1 + len;
            }
            return w;
        }

        // "..." or spaces mean "not available" (null); every arithmetic above lifts null through the nullable operators
        private static double? Num(string s, int at, int len)
        {
            var part = s.Substring(at, len);
            if (part.Contains('.') || part.Contains(' ')) return null;
            return int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : null;
        }
    }
}
