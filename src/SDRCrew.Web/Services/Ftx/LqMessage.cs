using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;

namespace SDRCrew.Web.Services.Ftx
{
    /// <summary>
    /// The messages of the LQ modes (LQ8, LQ4, LQ2, LQ16): the 77 bits start with a variable length prefix that says the message type. Receive only.
    /// Ported from lq_lib, Copyright (c) 2026 Luis Quesada (HB9IPH), MIT licence - https://github.com/lquesada/lq_lib
    /// </summary>
    public static class LqMessage
    {
        /// <summary>The message types, numbered as in the specification.</summary>
        public enum Type
        {
            Unknown, CqStd, CqNonstd1, CqNonstd2, CqNonstd3, CallStd, CallStdSuffix, CallNonstd, Report73Std, M73Std, M73Nonstd, MultiReport73, Multi73, FreeText, ReservedA, ReservedB, ReservedC,
        }

        private static readonly (Type Type, string Code)[] Prefixes =
        {
            (Type.CallStd, "1"), (Type.CallNonstd, "001"), (Type.MultiReport73, "011"), (Type.CallStdSuffix, "0100"), (Type.FreeText, "0101"), (Type.M73Nonstd, "0001"), (Type.ReservedA, "00001"),
            (Type.ReservedB, "0000010"), (Type.ReservedC, "00000110"), (Type.Multi73, "00000111"), (Type.CqNonstd3, "0000001"), (Type.CqNonstd2, "00000001"), (Type.CqStd, "0000000000"),
            (Type.CqNonstd1, "0000000001"), (Type.Report73Std, "0000000010"), (Type.M73Std, "0000000011"),
        };

        // the free text code: one entry per character, as a string of bits; '\u0001' ends the message, '\u0004' is the filler
        private static readonly Dictionary<string, char> Varicode = BuildVaricode();

        private static Dictionary<string, char> BuildVaricode()
        {
            var table = new (char C, int Value, int Length)[]
            {
                (' ', 0x1, 3), ('E', 0x2, 3), ('T', 0x6, 4), ('A', 0x7, 4), ('O', 0x8, 4), ('N', 0x9, 4), ('I', 0xA, 4), ('S', 0xB, 4), ('R', 0xC, 4), ('H', 0xD, 4),
                ('D', 0x1C, 5), ('L', 0x1D, 5), ('C', 0x1E, 5), ('U', 0x3E, 6), ('M', 0x3F, 6), ('F', 0x4, 6), ('W', 0x5, 6), ('P', 0x6, 6), ('G', 0x7, 6), ('Y', 0x2, 6), ('B', 0x3, 6),
                ('V', 0x2, 7), ('K', 0x6, 8), ('\u0001', 0x7, 8), ('X', 0x4, 9),
                ('J', 0xA, 10), ('1', 0xB, 10), ('Q', 0xC, 10), ('!', 0xD, 10), ('?', 0xE, 10), ('Z', 0xF, 10),
                (',', 0x8, 11), ('.', 0x9, 11), ('0', 0xA, 11), ('2', 0xB, 11), ('8', 0xC, 11), ('3', 0xD, 11), ('4', 0xE, 11), ('5', 0xF, 11), ('9', 0x4, 11), ('6', 0x5, 11),
                ('7', 0xC, 12), ('"', 0xD, 12), ('-', 0xE, 12), ('\'', 0xF, 12), ('_', 0x4, 12), (';', 0x5, 12), (':', 0x6, 12),
                ('=', 0xE, 13), ('(', 0xF, 13), (')', 0x4, 13), ('#', 0x5, 13), ('*', 0x6, 13),
                ('[', 0xE, 14), (']', 0xF, 14), ('|', 0x4, 14), ('/', 0xA, 15),
                ('$', 0x16, 16), ('+', 0x17, 16), ('\n', 0x18, 16), ('%', 0x19, 16), ('&', 0x1A, 16), ('<', 0x1B, 16),
                ('>', 0x38, 17), ('@', 0x39, 17), ('\\', 0x3A, 17), ('^', 0x3B, 17), ('`', 0x3C, 17), ('{', 0x3D, 17), ('}', 0x3E, 17), ('~', 0x3F, 17),
                ('¡', 0x10, 17), ('¿', 0x11, 17), ('À', 0x12, 17), ('Á', 0x13, 17), ('Â', 0x14, 17), ('Ã', 0x15, 17), ('Ä', 0x16, 17), ('Å', 0x17, 17), ('Æ', 0x18, 17), ('Ç', 0x19, 17),
                ('È', 0x1A, 17), ('É', 0x1B, 17), ('Ê', 0x1C, 17), ('Ë', 0x1D, 17), ('Ì', 0x1E, 17), ('Í', 0x1F, 17), ('Î', 0x8, 17), ('Ï', 0x9, 17), ('Ð', 0xA, 17), ('Ñ', 0xB, 17),
                ('Ò', 0xC, 17), ('Ó', 0xD, 17), ('Ô', 0xE, 17), ('Õ', 0xF, 17), ('Ö', 0x4, 17), ('Ø', 0x5, 17), ('Ù', 0x6, 17), ('Ú', 0x7, 17), ('Û', 0x2, 17), ('Ü', 0x3, 17),
                ('Ý', 0x1, 17), ('Þ', 0x1, 18), ('\u0004', 0x0, 18),
            };
            return table.ToDictionary(e => Convert.ToString(e.Value, 2).PadLeft(e.Length, '0'), e => e.C);
        }

        /// <summary>The 24 bit hash of a callsign (CRC-24, polynomial 0x864CFB).</summary>
        public static uint Hash24(string call)
        {
            uint crc = 0;
            foreach (var ch in call.Trim().ToUpperInvariant())
            {
                crc ^= (uint)(byte)ch << 16;
                for (var b = 0; b < 8; b++) crc = (crc & 0x800000) != 0 ? ((crc << 1) ^ 0x864CFB) & 0xFFFFFF : (crc << 1) & 0xFFFFFF;
            }
            return crc;
        }

        /// <summary>The 16 bit hash, computed as WSJT-X does.</summary>
        public static uint Hash16(string call)
        {
            const string Chars = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ/@";
            var c = call.Trim().ToUpperInvariant().PadRight(11); ulong x = 0;
            for (var i = 0; i < 11; i++) { var idx = Chars.IndexOf(c[i]); if (idx < 0) return 0; x = 38 * x + (ulong)idx; }
            return (uint)(unchecked(x * 47055833459UL) >> 48);
        }

        /// <summary>One decoded message: its type, its text and the callsigns written in full in it.</summary>
        public sealed record Decoded(Type Type, string Text, IReadOnlyList<string> Calls);

        private sealed class Bits
        {
            private readonly byte[] _data; public int Pos;
            public Bits(byte[] data) => _data = data;
            public int Bit() { if (Pos >= 77) return 0; var b = (_data[Pos >> 3] >> (7 - (Pos & 7))) & 1; Pos++; return b; }
            public ulong Read(int n) { ulong v = 0; for (var i = 0; i < n; i++) v = v << 1 | (uint)Bit(); return v; }
        }

        private static string? CallStd(ulong packed)
        {
            if (packed == 262177560) return "DE"; if (packed == 262177561) return "QRZ"; if (packed == 262177562) return "CQ"; if (packed > 262177559) return null;
            var r = (int)packed; var c1 = r / 7085880; r %= 7085880; var c2 = r / 196830; r %= 196830; var d = r / 19683; r %= 19683; var s1 = r / 729; r %= 729; if (s1 == 0) return null;
            var s2 = r / 27; var s3 = r % 27; var sb = new StringBuilder();
            if (c1 > 0) sb.Append(c1 <= 10 ? (char)('0' + c1 - 1) : (char)('A' + c1 - 11));
            sb.Append(c2 <= 9 ? (char)('0' + c2) : (char)('A' + c2 - 10)); sb.Append((char)('0' + d));
            foreach (var s in new[] { s1, s2, s3 }) if (s > 0) sb.Append((char)('A' + s - 1));
            return sb.ToString();
        }

        // a callsign that is not of the standard form: a base 38 number of up to 13 characters
        private static string? CallNonstd(Bits bb, int chars)
        {
            var bits = chars == 9 ? 48 : 69; BigInteger v = 0;
            for (var i = 0; i < bits; i++) v = v * 2 + bb.Bit();
            var c = new char[chars];
            for (var i = chars - 1; i >= 0; i--) { c[i] = " ABCDEFGHIJKLMNOPQRSTUVWXYZ/0123456789"[(int)(v % 38)]; v /= 38; }
            var s = new string(c).TrimEnd();
            return v == 0 && s.Length > 0 ? s : null;
        }

        private static string Suffix(string call, ulong suffix) => suffix == 1 && !call.EndsWith("/P", StringComparison.Ordinal) ? call + "/P" : call;

        private static string? Locator(ulong p)
        {
            if (p == 32400) return ""; if (p > 32399) return null;
            var v = (int)p;
            return new string(new[] { (char)('A' + v / 1800), (char)('A' + v % 1800 / 100), (char)('0' + v % 100 / 10), (char)('0' + v % 10) });
        }

        private static string Report(ulong packed) { var db = (int)Math.Min(packed, 31) - 26; return (db >= 0 ? "+" : "-") + Math.Abs(db).ToString("00"); }

        private static string? Modifier(ulong packed)
        {
            if (packed == 0) return ""; if (packed <= 1000) return (packed - 1).ToString("000");
            var acc = packed - 1000; var c = new char[4];
            for (var i = 3; i >= 0; i--) { var v = (int)(acc & 31); acc >>= 5; c[i] = v == 0 ? ' ' : v <= 26 ? (char)('A' + v - 1) : (char)('0' + v - 27); }
            return new string(c).TrimEnd();
        }

        /// <summary>Unpacks the 77 bits; null when they are not a valid message. <paramref name="known"/> are callsigns heard before, to write out those that travel as a hash.</summary>
        public static Decoded? Unpack(byte[] payload, IReadOnlyCollection<string>? known = null)
        {
            var bb = new Bits(payload); var prefix = new StringBuilder(); var type = Type.Unknown;
            while (type == Type.Unknown && prefix.Length < 10)
            {
                prefix.Append(bb.Bit() == 1 ? '1' : '0'); var s = prefix.ToString();
                foreach (var p in Prefixes) if (p.Code == s) { type = p.Type; break; }
            }

            // a hashed callsign: <CALL> when heard before, otherwise the hash itself
            string Hashed(ulong hash, int digits, Func<string, ulong> of) => "<" + (known?.FirstOrDefault(k => of(k) == hash) ?? hash.ToString("x" + digits)) + ">";
            Decoded Make(string text, params string[] calls) => new(type, text, calls.Where(c => c is not ("CQ" or "DE" or "QRZ")).ToArray());
            static string Join(params string[] parts) => string.Join(" ", parts.Where(x => x.Length > 0));

            switch (type)
            {
                case Type.CqStd:
                {
                    var call = CallStd(bb.Read(28)); var suffix = bb.Read(1); var mod = Modifier(bb.Read(20)); var loc = Locator(bb.Read(15));
                    if (call == null || mod == null || loc == null) return null; call = Suffix(call, suffix);
                    return Make(Join("CQ", mod, call, loc), call);
                }
                case Type.CqNonstd1:
                {
                    var call = CallNonstd(bb, 9); var suffix = bb.Read(1); var loc = Locator(bb.Read(15));
                    if (call == null || loc == null) return null; call = Suffix(call, suffix);
                    return Make(Join("CQ", call, loc), call);
                }
                case Type.CqNonstd2:
                {
                    var call = CallNonstd(bb, 9); var suffix = bb.Read(1); var mod = Modifier(bb.Read(20));
                    if (call == null || mod == null) return null; call = Suffix(call, suffix);
                    return Make(Join("CQ", mod, call), call);
                }
                case Type.CqNonstd3:
                {
                    var call = CallNonstd(bb, 13); var suffix = bb.Read(1);
                    if (call == null) return null; call = Suffix(call, suffix);
                    return Make("CQ " + call, call);
                }
                case Type.CallStd:
                {
                    var c1 = CallStd(bb.Read(28)); var c2 = CallStd(bb.Read(28)); var loc = Locator(bb.Read(15)); var rst = Report(bb.Read(5));
                    if (c1 == null || c2 == null || loc == null) return null;
                    return Make(Join(c1, c2, loc, rst), c1, c2);
                }
                case Type.CallStdSuffix:
                {
                    var h = bb.Read(24); var c2 = CallStd(bb.Read(28)); var suffix = bb.Read(1); var loc = Locator(bb.Read(15)); var rst = Report(bb.Read(5));
                    if (c2 == null || loc == null) return null; c2 = Suffix(c2, suffix);
                    return Make(Join(Hashed(h, 6, k => Hash24(k)), c2, loc, rst), c2);
                }
                case Type.CallNonstd:
                {
                    var h = bb.Read(20); var c2 = CallNonstd(bb, 9); var suffix = bb.Read(1); var rst = Report(bb.Read(5));
                    if (c2 == null) return null; c2 = Suffix(c2, suffix);
                    return Make(Join(Hashed(h, 5, k => Hash24(k) >> 4), c2, rst), c2);
                }
                case Type.M73Nonstd:
                {
                    var h = bb.Read(24); var c2 = CallNonstd(bb, 9); var suffix = bb.Read(1);
                    if (c2 == null) return null; c2 = Suffix(c2, suffix);
                    return Make(Join(Hashed(h, 6, k => Hash24(k)), c2, "73"), c2);
                }
                case Type.Report73Std:
                case Type.M73Std:
                {
                    var c1 = CallStd(bb.Read(28)); var s1 = bb.Read(1); var c2 = CallStd(bb.Read(28)); var s2 = bb.Read(1);
                    if (c1 == null || c2 == null) return null; c1 = Suffix(c1, s1); c2 = Suffix(c2, s2);
                    return Make(type == Type.M73Std ? $"{c1} {c2} 73" : $"{c1} {c2} R{Report(bb.Read(5))}", c1, c2);
                }
                case Type.MultiReport73:
                case Type.Multi73:
                {
                    var sender = bb.Read(16); var report = type == Type.MultiReport73;
                    var h1 = bb.Read(24); var r1 = report ? bb.Read(5) : 0; var h2 = bb.Read(24); var r2 = report ? bb.Read(5) : 0;
                    var parts = new List<string> { Hashed(h1, 6, k => Hash24(k)) }; if (report) parts.Add("R" + Report(r1));
                    if (h2 != 0 && !(h2 == h1 && r2 == r1)) { parts.Add(Hashed(h2, 6, k => Hash24(k))); if (report) parts.Add("R" + Report(r2)); }
                    parts.Add(Hashed(sender, 4, k => Hash16(k))); if (!report) parts.Add("73");
                    return Make(string.Join(" ", parts));
                }
                case Type.FreeText:
                {
                    var text = new StringBuilder(); var code = new StringBuilder();
                    while (bb.Pos < 77)
                    {
                        code.Append(bb.Bit() == 1 ? '1' : '0');
                        if (Varicode.TryGetValue(code.ToString(), out var ch)) { if (ch is '\u0001' or '\u0004') break; text.Append(ch); code.Clear(); }
                        else if (code.Length >= 18) break;
                    }
                    return Make(text.ToString().TrimEnd());
                }
                case Type.ReservedA:
                case Type.ReservedB:
                case Type.ReservedC:
                    return Make("[RESERVED]");
                default:
                    return null;
            }
        }
    }
}
