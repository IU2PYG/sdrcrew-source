using System;
using System.Text;

namespace SDRCrew.Web.Services.Jt65
{
    /// <summary>
    /// The JT65 message: 72 bits = a 28 bit callsign (or CQ / QRZ / CQ nnn), another 28 bit callsign and a 16 bit locator / report / RRR / 73, or 13 characters of free text (the top bit of the last 16 set).
    /// Callsigns with a prefix or suffix (add-on prefixes) are not read. Written from the public description (WSJT-X, GPL-3; facts only).
    /// </summary>
    public static class Jt65Message
    {
        private const int NBase = 37 * 36 * 10 * 27 * 27 * 27, NGBase = 180 * 180;
        private const string CallChars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ ";
        private const string TextChars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ +-./?";

        private static int? PackCall(string call)
        {
            call = call.ToUpperInvariant().Trim();
            if (call == "CQ") return NBase + 1;
            if (call == "QRZ") return NBase + 2;
            if (call.StartsWith("CQ ") && call.Length == 6 && int.TryParse(call.AsSpan(3), out var nnn) && nnn >= 0 && nnn <= 999) return NBase + 3 + nnn;
            if (call.StartsWith("3DA0")) call = "3D0" + call[4..];
            if (call.Length >= 3 && call[0] == '3' && call[1] == 'X' && call[2] >= 'A' && call[2] <= 'Z') call = "Q" + call[2..];
            if (call.Length < 2 || call.Length > 6) return null;
            string w;                                          // the third character must be the digit
            if (call.Length >= 3 && char.IsDigit(call[2])) w = call;
            else if (char.IsDigit(call[1])) w = " " + call;
            else return null;
            w = w.PadRight(6);
            if (w.Length != 6 || !char.IsDigit(w[2])) return null;
            var c = new int[6];
            for (var i = 0; i < 6; i++) { c[i] = CallChars.IndexOf(w[i]); if (c[i] < 0) return null; }
            if (c[1] == 36) return null;
            for (var i = 3; i < 6; i++) { if (c[i] >= 10 && c[i] <= 35) c[i] -= 10; else if (c[i] == 36) c[i] = 26; else return null; }
            long n = c[0]; n = n * 36 + c[1]; n = n * 10 + c[2]; n = n * 27 + c[3]; n = n * 27 + c[4]; n = n * 27 + c[5];
            return (int)n;
        }

        private static int? PackGrid(string grid)
        {
            grid = grid.ToUpperInvariant().Trim();
            if (grid == "RO") return NGBase + 1 + 61;
            if (grid == "RRR") return NGBase + 1 + 62;
            if (grid == "73") return NGBase + 1 + 63;
            if ((grid.Length == 3 || grid.Length == 4) && (grid[0] == '-' || (grid[0] == 'R' && grid.Length == 4 && grid[1] == '-')))
            {
                var neg = grid[0] == '-'; var digits = neg ? grid[1..] : grid[2..];
                if (int.TryParse(digits, out var v) && v >= 1 && v <= 30) return NGBase + 1 + v + (neg ? 0 : 30);
                return null;
            }
            if (grid.Length != 4 || grid[0] < 'A' || grid[0] > 'R' || grid[1] < 'A' || grid[1] > 'R' || !char.IsDigit(grid[2]) || !char.IsDigit(grid[3])) return null;
            return (179 - 10 * (grid[0] - 'A') - (grid[2] - '0')) * 180 + 10 * (grid[1] - 'A') + (grid[3] - '0');
        }

        /// <summary>The 12 six-bit symbols of "CALL1 CALL2 GRID" (or "CALL1 CALL2 -15", "... RRR", "... 73", "CQ CALL GRID"), or of free text; null if it does not fit.</summary>
        public static int[]? Pack(string message)
        {
            message = message.ToUpperInvariant().Trim();
            var parts = message.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int? n1 = null, n2 = null, ng = null;
            if (parts.Length == 3) { n1 = PackCall(parts[0]); n2 = PackCall(parts[1]); ng = PackGrid(parts[2]); }
            else if (parts.Length == 4 && parts[0] == "CQ") { n1 = PackCall(parts[0] + " " + parts[1]); n2 = PackCall(parts[2]); ng = PackGrid(parts[3]); }
            int a, b, g;
            if (n1 != null && n2 != null && ng != null) { a = n1.Value; b = n2.Value; g = ng.Value; }
            else
            {
                // free text: 13 characters, base 42
                var t = message.PadRight(13); if (t.Length > 13) return null;
                long x1 = 0, x2 = 0, x3 = 0;
                for (var i = 0; i < 13; i++) { var j = TextChars.IndexOf(t[i]); if (j < 0) return null; if (i < 5) x1 = x1 * 42 + j; else if (i < 10) x2 = x2 * 42 + j; else x3 = x3 * 42 + j; }
                x1 *= 2; if ((x3 & 32768) != 0) x1++;
                x2 *= 2; if ((x3 & 65536) != 0) x2++;
                x3 &= 32767;
                a = (int)x1; b = (int)x2; g = (int)x3 + 32768;
            }
            var sym = new int[12];
            var all = new bool[72];
            for (var i = 0; i < 28; i++) all[i] = ((a >> (27 - i)) & 1) != 0;
            for (var i = 0; i < 28; i++) all[28 + i] = ((b >> (27 - i)) & 1) != 0;
            for (var i = 0; i < 16; i++) all[56 + i] = ((g >> (15 - i)) & 1) != 0;
            for (var s = 0; s < 12; s++) { var v = 0; for (var k = 0; k < 6; k++) v = (v << 1) | (all[6 * s + k] ? 1 : 0); sym[s] = v; }
            return sym;
        }

        private static string UnpackCall(int n)
        {
            if (n >= 262177560) return "";
            var w = new char[6];
            w[5] = CallChars[n % 27 + 10]; n /= 27;
            w[4] = CallChars[n % 27 + 10]; n /= 27;
            w[3] = CallChars[n % 27 + 10]; n /= 27;
            w[2] = CallChars[n % 10]; n /= 10;
            w[1] = CallChars[n % 36]; n /= 36;
            w[0] = CallChars[n];
            var s = new string(w).Trim();
            if (s.StartsWith("3D0")) s = "3DA0" + s[3..];
            if (s.Length >= 2 && s[0] == 'Q' && s[1] >= 'A' && s[1] <= 'Z') s = "3X" + s[1..];
            return s;
        }

        private static string? UnpackGrid(int ng)
        {
            if (ng < 32400)
            {
                var gl = ng % 180; var gt = ng / 180; var a = (179 - gt) / 10; var c = (179 - gt) % 10; var b = gl / 10; var d = gl % 10;
                if (a > 17 || b > 17) return null;
                var grid = new string(new[] { (char)('A' + a), (char)('A' + b), (char)('0' + c), (char)('0' + d) });
                if (grid.StartsWith("KA")) { var n = int.Parse(grid[2..]) - 50; return (n >= 0 ? "+" : "-") + Math.Abs(n).ToString("00"); }
                if (grid.StartsWith("LA")) { var n = int.Parse(grid[2..]) - 50; return "R" + (n >= 0 ? "+" : "-") + Math.Abs(n).ToString("00"); }
                return grid;
            }
            var k = ng - NGBase - 1;
            if (k >= 1 && k <= 30) return "-" + k.ToString("00");
            if (k >= 31 && k <= 60) return "R-" + (k - 30).ToString("00");
            if (k == 61) return "RO";
            if (k == 62) return "RRR";
            if (k == 63) return "73";
            return null;
        }

        /// <summary>The text of 12 six-bit symbols; null if it is a message with an add-on prefix or suffix, which is not read.</summary>
        public static string? Unpack(int[] sym)
        {
            var all = new bool[72];
            for (var s = 0; s < 12; s++) for (var k = 0; k < 6; k++) all[6 * s + k] = ((sym[s] >> (5 - k)) & 1) != 0;
            int Field(int start, int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | (all[start + i] ? 1 : 0); return v; }
            var nc1 = Field(0, 28); var nc2 = Field(28, 28); var ng = Field(56, 16);
            if (ng >= 32768)
            {
                var nc3 = ng & 32767; if ((nc1 & 1) != 0) nc3 += 32768; nc1 /= 2; if ((nc2 & 1) != 0) nc3 += 65536; nc2 /= 2;
                var chars = new char[13];
                for (var i = 4; i >= 0; i--) { chars[i] = TextChars[nc1 % 42]; nc1 /= 42; }
                for (var i = 9; i >= 5; i--) { chars[i] = TextChars[nc2 % 42]; nc2 /= 42; }
                for (var i = 12; i >= 10; i--) { chars[i] = TextChars[nc3 % 42]; nc3 /= 42; }
                return new string(chars).TrimEnd();
            }
            string c1;
            if (nc1 == NBase + 1) c1 = "CQ";
            else if (nc1 == NBase + 2) c1 = "QRZ";
            else if (nc1 - NBase - 3 is >= 0 and <= 999) c1 = "CQ " + (nc1 - NBase - 3).ToString("000");
            else if (nc1 >= 262177560) return null;                                        // add-on prefix / suffix forms
            else c1 = UnpackCall(nc1);
            if (nc2 >= 262177560) return null;
            var c2 = UnpackCall(nc2); var grid = UnpackGrid(ng);
            if (grid == null) return null;
            var msg = (c1 + " " + c2 + " " + grid).Trim();
            if (msg.StartsWith("CQ 00") && msg.Length > 5 && char.IsDigit(msg[5])) msg = "CQ " + msg[5..];
            return msg;
        }
    }
}
