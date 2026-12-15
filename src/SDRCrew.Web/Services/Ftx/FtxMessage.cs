using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Ftx
{
    /// <summary>
    /// Memory of callsigns seen in earlier messages: a message may carry a callsign only as a 10, 12 or 22 bit hash, which can be turned back into text only if the full callsign was heard before.
    /// </summary>
    public sealed class FtxCallsignHash
    {
        private readonly Dictionary<uint, string> _byN22 = new();
        private readonly object _gate = new();

        /// <summary>22-bit hash of a callsign (up to 11 characters of " 0-9A-Z/", padded with spaces), or -1 when it has other characters.</summary>
        public static int Hash22(string call)
        {
            const string Alphabet = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ/";
            if (call.Length > 11) return -1;
            ulong n58 = 0;
            foreach (var ch in call) { var j = Alphabet.IndexOf(ch); if (j < 0) return -1; n58 = 38 * n58 + (ulong)j; }
            for (var i = call.Length; i < 11; i++) n58 *= 38;
            return (int)(((47055833459UL * n58) >> (64 - 22)) & 0x3FFFFF);
        }

        public void Add(string call) { var h = Hash22(call); if (h >= 0) lock (_gate) _byN22[(uint)h] = call; }

        /// <summary>The callsign for a hash of <paramref name="bits"/> (22, 12 or 10) bits, or null.</summary>
        public string? Lookup(int bits, uint hash)
        {
            var shift = 22 - bits;
            lock (_gate) { foreach (var kv in _byN22) if (kv.Key >> shift == hash) return kv.Value; }
            return null;
        }
    }

    /// <summary>The 77 bit message of FT8 and FT4 (types of the "FT8 protocol 2.0"): unpacking into text.</summary>
    public static class FtxMessage
    {
        private const string Full = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ+-./?";
        private const string AlnumSpaceSlash = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ/";
        private const string AlnumSpace = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        private const string LettersSpace = " ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        private const string Alnum = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        private const string Numeric = "0123456789";
        private const uint NTokens = 2063592, Max22 = 4194304; private const int MaxGrid4 = 32400;

        private static uint Bits(byte[] p, int from, int count) { uint v = 0; for (var i = 0; i < count; i++) v = (v << 1) | (uint)((p[(from + i) / 8] >> (7 - (from + i) % 8)) & 1); return v; }
        private static ulong Bits64(byte[] p, int from, int count) { ulong v = 0; for (var i = 0; i < count; i++) v = (v << 1) | (ulong)((p[(from + i) / 8] >> (7 - (from + i) % 8)) & 1); return v; }

        /// <summary>The kind of message, as a short label ("std", "free", "nonstd", "telemetry", "dxped", "fieldday", "rtty", "eu-vhf", "unknown").</summary>
        public static string Kind(byte[] payload)
        {
            var i3 = (int)Bits(payload, 74, 3);
            if (i3 == 0) { var n3 = (int)Bits(payload, 71, 3); return n3 switch { 0 => "free", 1 => "dxped", 2 => "eu-vhf", 3 or 4 => "fieldday", 5 => "telemetry", _ => "unknown" }; }
            return i3 switch { 1 or 2 => "std", 3 => "rtty", 4 => "nonstd", 5 => "eu-vhf", _ => "unknown" };
        }

        /// <summary>Unpacks a payload (10 bytes, 77 bits) into the text WSJT-X shows; null if the message uses a type this decoder does not read.</summary>
        public static string? Unpack(byte[] payload, FtxCallsignHash hash)
        {
            var i3 = (int)Bits(payload, 74, 3);
            if (i3 == 0)
            {
                var n3 = (int)Bits(payload, 71, 3);
                switch (n3)
                {
                    case 0: return FreeText(payload);
                    case 1: return Dxpedition(payload, hash);
                    case 5: return Telemetry(payload);
                    default: return null;
                }
            }
            if (i3 == 1 || i3 == 2) return Standard(payload, hash, i3);
            if (i3 == 4) return NonStandard(payload, hash);
            return null;
        }

        private static string Telemetry(byte[] p)
        {
            // 71 bits right aligned in 9 bytes, shown as 18 hexadecimal digits
            var b = new byte[9]; for (var i = 0; i < 71; i++) if (((p[i / 8] >> (7 - i % 8)) & 1) != 0) b[(i + 1) / 8] |= (byte)(0x80 >> ((i + 1) % 8));
            return Convert.ToHexString(b);
        }

        private static string FreeText(byte[] p)
        {
            // 71 bits = a base-42 number of 13 characters
            var b = new byte[9]; for (var i = 0; i < 71; i++) if (((p[i / 8] >> (7 - i % 8)) & 1) != 0) b[(i + 1) / 8] |= (byte)(0x80 >> ((i + 1) % 8));
            // b now holds the 71 bits right aligned in 72 bits (9 bytes)
            var chars = new char[13];
            for (var idx = 12; idx >= 0; idx--)
            {
                uint rem = 0;
                for (var i = 0; i < 9; i++) { rem = (rem << 8) | b[i]; b[i] = (byte)(rem / 42); rem %= 42; }
                chars[idx] = Full[(int)rem];
            }
            return new string(chars).Trim();
        }

        private static string Dxpedition(byte[] p, FtxCallsignHash hash)
        {
            // 28 + 28 + 10 + 5: "K1ABC RR73; W9XYZ <KH1/KH7Z> -12"
            var n28a = Bits(p, 0, 28); var n28b = Bits(p, 28, 28); var n10 = Bits(p, 56, 10); var n5 = (int)Bits(p, 66, 5);
            var c1 = Call28(n28a, false, 1, hash); var c2 = Call28(n28b, false, 1, hash);
            if (c1 == null || c2 == null) return "";
            var h = hash.Lookup(10, n10); var c3 = h != null ? "<" + h + ">" : "<...>";
            var rpt = 2 * n5 - 30; var sign = rpt >= 0 ? "+" : "-";
            return $"{c1} RR73; {c2} {c3} {sign}{Math.Abs(rpt):00}";
        }

        private static string? Standard(byte[] p, FtxCallsignHash hash, int i3)
        {
            var n29a = Bits(p, 0, 29); var n29b = Bits(p, 29, 29); var ir = (int)Bits(p, 58, 1); var igrid = (int)Bits(p, 59, 15);
            var c1 = Call28(n29a >> 1, (n29a & 1) != 0, i3, hash); var c2 = Call28(n29b >> 1, (n29b & 1) != 0, i3, hash);
            if (c1 == null || c2 == null) return null;
            var extra = Grid(igrid, ir);
            return extra.Length > 0 ? $"{c1} {c2} {extra}" : $"{c1} {c2}";
        }

        private static string Grid(int igrid, int ir)
        {
            if (igrid <= MaxGrid4)
            {
                var n = igrid; var g = new char[4]; g[3] = (char)('0' + n % 10); n /= 10; g[2] = (char)('0' + n % 10); n /= 10; g[1] = (char)('A' + n % 18); n /= 18; g[0] = (char)('A' + n % 18);
                return (ir > 0 ? "R " : "") + new string(g);
            }
            var irpt = igrid - MaxGrid4;
            switch (irpt)
            {
                case 1: return "";
                case 2: return "RRR";
                case 3: return "RR73";
                case 4: return "73";
                default: var v = irpt - 35; return (ir > 0 ? "R" : "") + (v >= 0 ? "+" : "-") + Math.Abs(v).ToString("00");
            }
        }

        private static string? NonStandard(byte[] p, FtxCallsignHash hash)
        {
            // 12 bit hash of one call, 58 bit callsign of the other, flip, report, cq
            var n12 = Bits(p, 0, 12); var n58 = Bits64(p, 12, 58); var iflip = (int)Bits(p, 70, 1); var nrpt = (int)Bits(p, 71, 2); var icq = (int)Bits(p, 73, 1);
            var chars = new char[11]; var v = n58;
            for (var i = 10; i >= 0; i--) { chars[i] = AlnumSpaceSlash[(int)(v % 38)]; v /= 38; }
            var decoded = new string(chars).Trim();
            if (decoded.Length >= 3) hash.Add(decoded);
            var h = hash.Lookup(12, n12); var other = h != null ? "<" + h + ">" : "<...>";
            var call1 = iflip != 0 ? decoded : other; var call2 = iflip != 0 ? other : decoded;
            if (icq == 0)
            {
                var extra = nrpt switch { 1 => "RRR", 2 => "RR73", 3 => "73", _ => "" };
                return extra.Length > 0 ? $"{call1} {call2} {extra}" : $"{call1} {call2}";
            }
            return $"CQ {call2}";
        }

        // 28 bit callsign field: special tokens, CQ with a number or up to four letters, a 22 bit hash, or a standard callsign
        private static string? Call28(uint n28, bool suffix, int i3, FtxCallsignHash hash)
        {
            if (n28 < NTokens)
            {
                if (n28 == 0) return "DE"; if (n28 == 1) return "QRZ"; if (n28 == 2) return "CQ";
                if (n28 <= 1002) return "CQ " + (n28 - 3).ToString("000");
                if (n28 <= 532443)
                {
                    var n = n28 - 1003; var c = new char[4];
                    for (var i = 3; i >= 0; i--) { c[i] = LettersSpace[(int)(n % 27)]; n /= 27; }
                    return "CQ " + new string(c).TrimStart(' ');
                }
                return null;
            }
            n28 -= NTokens;
            if (n28 < Max22) { var h = hash.Lookup(22, n28); return h != null ? "<" + h + ">" : "<...>"; }
            var x = n28 - Max22; var cs = new char[6];
            cs[5] = LettersSpace[(int)(x % 27)]; x /= 27; cs[4] = LettersSpace[(int)(x % 27)]; x /= 27; cs[3] = LettersSpace[(int)(x % 27)]; x /= 27;
            cs[2] = Numeric[(int)(x % 10)]; x /= 10; cs[1] = Alnum[(int)(x % 36)]; x /= 36; cs[0] = AlnumSpace[(int)(x % 37)];
            var call = new string(cs).Trim();
            if (call.StartsWith("3D0") && call.Length > 3 && call[3] != ' ') call = "3DA0" + call[3..];          // Swaziland prefix
            else if (call.Length > 1 && call[0] == 'Q' && char.IsLetter(call[1])) call = "3X" + call[1..];          // Guinea prefixes
            if (call.Length < 3) return null;
            if (suffix) { if (i3 == 1) call += "/R"; else if (i3 == 2) call += "/P"; else return null; }
            hash.Add(call);
            return call;
        }

        // ------------------------------------------------------------------ packing (used to build test signals)

        /// <summary>Packs a free text message of up to 13 characters of " 0-9A-Z+-./?" into 77 bits (10 bytes).</summary>
        public static byte[] PackFreeText(string text)
        {
            text = text.ToUpperInvariant().PadRight(13)[..13];
            var b = new byte[9];                                                  // 71 bits right aligned in 9 bytes
            foreach (var ch in text)
            {
                var idx = Full.IndexOf(ch); if (idx < 0) throw new ArgumentException("character not allowed: " + ch);
                // b = b * 42 + idx
                uint carry = (uint)idx;
                for (var i = 8; i >= 0; i--) { var t = (uint)b[i] * 42 + carry; b[i] = (byte)(t & 0xFF); carry = t >> 8; }
            }
            var p = new byte[10];
            for (var i = 0; i < 71; i++) if (((b[(i + 1) / 8] >> (7 - (i + 1) % 8)) & 1) != 0) p[i / 8] |= (byte)(0x80 >> (i % 8));
            // n3 = 0, i3 = 0: the last 6 bits stay zero
            return p;
        }

        private static void Put(byte[] p, int from, int count, ulong value) { for (var i = 0; i < count; i++) if (((value >> (count - 1 - i)) & 1) != 0) p[(from + i) / 8] |= (byte)(0x80 >> ((from + i) % 8)); }

        /// <summary>Packs a standard message (type 1): two callsigns and a 4 letter grid, a report or RRR/RR73/73. Callsigns are plain (no /R, /P), or "CQ" for the first one.</summary>
        public static byte[] PackStandard(string to, string de, string extra, bool ack = false)
        {
            var p = new byte[10];
            Put(p, 0, 28, Pack28(to)); Put(p, 28, 1, 0); Put(p, 29, 28, Pack28(de)); Put(p, 57, 1, 0);
            if (extra.Length >= 3 && extra[0] == 'R' && (extra[1] == '+' || extra[1] == '-')) { ack = true; extra = extra[1..]; }
            int igrid; var ir = ack ? 1 : 0;
            if (extra.Length == 0) igrid = MaxGrid4 + 1;
            else if (extra == "RRR") igrid = MaxGrid4 + 2; else if (extra == "RR73") igrid = MaxGrid4 + 3; else if (extra == "73") igrid = MaxGrid4 + 4;
            else if (extra.Length == 4 && char.IsLetter(extra[0]) && char.IsDigit(extra[2]))
                igrid = ((extra[0] - 'A') * 18 + (extra[1] - 'A')) * 100 + (extra[2] - '0') * 10 + (extra[3] - '0');
            else igrid = MaxGrid4 + 35 + int.Parse(extra);
            Put(p, 58, 1, (ulong)ir); Put(p, 59, 15, (ulong)igrid); Put(p, 74, 3, 1);
            return p;
        }

        /// <summary>The 28 bit code of a callsign (or of CQ / DE / QRZ), as it appears at the start of a standard message.</summary>
        public static ulong Pack28Call(string call) => Pack28(call);

        private static ulong Pack28(string call)
        {
            if (call == "DE") return 0; if (call == "QRZ") return 1; if (call == "CQ") return 2;
            var c = call.PadRight(6);
            // the digit must be the third character: pad a callsign like "K1ABC" with a leading space
            if (!char.IsDigit(c[2]) && char.IsDigit(c[1])) c = (" " + c)[..6];
            ulong n = (ulong)AlnumSpace.IndexOf(c[0]); n = n * 36 + (ulong)Alnum.IndexOf(c[1]); n = n * 10 + (ulong)Numeric.IndexOf(c[2]);
            n = n * 27 + (ulong)LettersSpace.IndexOf(c[3]); n = n * 27 + (ulong)LettersSpace.IndexOf(c[4]); n = n * 27 + (ulong)LettersSpace.IndexOf(c[5]);
            return n + NTokens + Max22;
        }
    }
}
