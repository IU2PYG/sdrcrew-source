using System;
using System.Text;

namespace SDRCrew.Web.Services.Wspr
{
    /// <summary>
    /// WSPR type 2 messages: a callsign with a prefix ("PJ4/K1ABC") or a suffix ("K1ABC/7", "K1ABC/QRP" is not possible: one letter or one or two digits), and the power, without locator.
    /// The base callsign is packed as in type 1; the 15 bits of the locator field and the low 7 bits (power + 1, 2 or 3) carry the prefix or suffix:
    /// n3 = locator field + 32768 * (nadd - 1) where nadd = 1..3 is hidden in the power. Below 60000 n3 is a prefix of up to three characters (base 37: 0-9, A-Z, space, first character
    /// most significant); from 60000 on, n3 - 60000 is a suffix: 0-9 one digit, 10-35 one letter, 36-125 two digits.
    /// Layout as in the WSPR 2.0 reference decoder (read as documentation, no code taken) and checked by round trip and synthetic audio only: no recording of a type 2 message is at hand.
    /// </summary>
    public static class WsprType2
    {
        private static char Ch37(int v) => v <= 9 ? (char)('0' + v) : v <= 35 ? (char)('A' + v - 10) : ' ';

        /// <summary>Reads 50 bits as a type 2 message ("PJ4/K1ABC", power); false if it is not one.</summary>
        public static bool Unpack(ulong bits50, out string call, out int powerDbm)
        {
            call = ""; powerDbm = 0;
            var m = (int)(bits50 & 0x3FFFFF); var n = bits50 >> 22; var ntype = (m & 127) - 64;
            if (ntype < 0 || ntype > 62 || n >= 262177560UL) return false;
            var nu = ntype % 10; if (nu == 0 || nu == 3 || nu == 7) return false;
            var nadd = nu > 7 ? nu - 7 : nu > 3 ? nu - 3 : nu;
            powerDbm = ntype - nadd; if (!WsprCodec.ValidPower(powerDbm)) return false;
            var n3 = (m >> 7) + 32768 * (nadd - 1);
            var c = new int[6];
            c[5] = (int)(n % 27) + 10; n /= 27; c[4] = (int)(n % 27) + 10; n /= 27; c[3] = (int)(n % 27) + 10; n /= 27;
            c[2] = (int)(n % 10); n /= 10; c[1] = (int)(n % 36); n /= 36; c[0] = (int)n;
            if (c[0] > 36 || c[3] > 36 || c[4] > 36 || c[5] > 36) return false;
            var sb = new StringBuilder(); foreach (var v in c) sb.Append(Ch37(v));
            var baseCall = sb.ToString().Trim(); if (baseCall.Length < 3) return false;
            if (n3 < 60000)
            {
                var p = new char[3]; var t = n3; for (var i = 2; i >= 0; i--) { p[i] = Ch37(t % 37); t /= 37; }
                var pfx = new string(p).TrimStart(); if (pfx.Length == 0 || pfx.Contains(' ')) return false;
                call = pfx + "/" + baseCall;
            }
            else
            {
                var nc = n3 - 60000;
                if (nc <= 35) call = baseCall + "/" + Ch37(nc);
                else if (nc <= 125) call = baseCall + "/" + (char)('0' + (nc - 26) / 10) + (char)('0' + (nc - 26) % 10);
                else return false;
            }
            return true;
        }

        /// <summary>The 50 bits of a type 2 message ("PJ4/K1ABC" or "K1ABC/7"), for tests and a transmitter; null if it does not fit.</summary>
        public static ulong? Pack(string call, int powerDbm)
        {
            call = call.Trim().ToUpperInvariant(); var slash = call.IndexOf('/'); if (slash <= 0 || slash == call.Length - 1 || !WsprCodec.ValidPower(powerDbm)) return null;
            var a = call[..slash]; var b = call[(slash + 1)..]; int n3; string baseCall;
            static int V(char ch) => ch >= '0' && ch <= '9' ? ch - '0' : ch >= 'A' && ch <= 'Z' ? ch - 'A' + 10 : -1;
            if (a.Length <= 3 && WsprCodec.Pack(b, "AA00", 0) != null)                       // PJ4/K1ABC: prefix, up to three characters
            {
                baseCall = b; n3 = 0;
                foreach (var ch in a.PadLeft(3)) { var v = ch == ' ' ? 36 : V(ch); if (v < 0) return null; n3 = n3 * 37 + v; }
            }
            else if (WsprCodec.Pack(a, "AA00", 0) != null && (b.Length == 1 && V(b[0]) >= 0 || b.Length == 2 && char.IsDigit(b[0]) && char.IsDigit(b[1])))   // K1ABC/7, K1ABC/P, K1ABC/12
            {
                baseCall = a; n3 = b.Length == 1 ? 60000 + V(b[0]) : 60000 + 26 + int.Parse(b);
            }
            else return null;
            var nadd = n3 / 32768 + 1; var ng = n3 % 32768;
            var p1 = WsprCodec.Pack(baseCall, "AA00", 0)!.Value >> 22;                       // the callsign part (28 bits)
            return (p1 << 22) | (ulong)(ng * 128 + powerDbm + nadd + 64);
        }
    }
}
