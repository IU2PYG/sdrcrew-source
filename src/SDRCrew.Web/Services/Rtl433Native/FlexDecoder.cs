using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native
{
    /// <summary>
    /// The "flex" general purpose decoder of rtl_433 (src/devices/flex.c, Christian Zuckschwerdt, GPL-2.0-or-later) and the reader of the
    /// "decoder { ... }" blocks of rtl_433's conf/ folder, which describe ~80 simple devices (doorbells, remotes, leak sensors...) with
    /// a spec instead of code. The conf files are embedded in the program (Flex/*.conf); like in rtl_433 these decoders are off until asked for.
    /// </summary>
    public static class FlexDecoder
    {
        private sealed class Map { public ulong Key; public string Val = ""; }
        private sealed class Getter { public int BitOffset, BitCount; public ulong Mask; public string Name = "", Format = ""; public List<Map> Maps = new(); }
        private sealed class Params
        {
            public string Name = "";
            public int MinRows, MaxRows, MinBits, MaxBits, MinRepeats, MaxRepeats;
            public bool Invert, Reflect, Unique, CountOnly, DecodeDm, DecodeMc;
            public int DecodeUart;                       // 0 none, 1 = 8n1, 3 = 8o1
            public int MatchLen; public byte[] MatchBits = Array.Empty<byte>();
            public int PreambleLen; public byte[] PreambleBits = Array.Empty<byte>();
            public uint SymbolZero, SymbolOne, SymbolSync;
            public List<Getter> Getters = new();
        }

        /// <summary>Every decoder described by the embedded conf files (all disabled by default, as in rtl_433).</summary>
        public static List<DeviceDef> LoadEmbedded()
        {
            var list = new List<DeviceDef>();
            var asm = typeof(FlexDecoder).Assembly;
            foreach (var res in asm.GetManifestResourceNames().Where(n => n.EndsWith(".conf", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n))
            {
                try
                {
                    using var s = asm.GetManifestResourceStream(res)!; using var r = new StreamReader(s);
                    foreach (var d in ParseConf(r.ReadToEnd())) { d.Disabled = true; list.Add(d); }
                }
                catch { /* a bad conf is skipped, never fatal */ }
            }
            return list;
        }

        /// <summary>Reads the text of a conf file: every <c>decoder { ... }</c> block becomes one device.</summary>
        public static List<DeviceDef> ParseConf(string text)
        {
            var list = new List<DeviceDef>();
            var clean = new StringBuilder();
            foreach (var line in text.Split('\n')) { var i = line.IndexOf('#'); clean.Append(i >= 0 ? line[..i] : line).Append('\n'); }
            foreach (Match m in Regex.Matches(clean.ToString(), @"decoder\s*\{(.*?)\}\s*(?=decoder\s*\{|$|\n\s*\n)", RegexOptions.Singleline))
            {
                var d = FromSpec(m.Groups[1].Value);
                if (d != null) list.Add(d);
            }
            if (list.Count == 0)
            {
                // blocks closed by a brace that also appears inside a value ({24}...): fall back to a brace-balanced scan
                var s = clean.ToString(); var pos = 0;
                while ((pos = s.IndexOf("decoder", pos, StringComparison.Ordinal)) >= 0)
                {
                    var open = s.IndexOf('{', pos); if (open < 0) break;
                    var depth = 0; var end = -1;
                    for (var i = open; i < s.Length; i++) { if (s[i] == '{') depth++; else if (s[i] == '}' && --depth == 0) { end = i; break; } }
                    if (end < 0) break;
                    var d = FromSpec(s.Substring(open + 1, end - open - 1)); if (d != null) list.Add(d);
                    pos = end;
                }
            }
            return list;
        }

        // splits "a=1, b=[0:x 1:y], c={4}f" at the top level commas
        private static IEnumerable<string> SplitItems(string body)
        {
            var depth = 0; var sb = new StringBuilder();
            foreach (var ch in body)
            {
                if (ch == '[' || ch == '{') depth++; else if (ch == ']' || ch == '}') depth--;
                if (ch == ',' && depth <= 0) { yield return sb.ToString(); sb.Clear(); } else sb.Append(ch);
            }
            if (sb.ToString().Trim().Length > 0) yield return sb.ToString();
        }

        public static DeviceDef? FromSpec(string body)
        {
            var p = new Params(); var d = new DeviceDef(); var mod = ""; var haveShort = false;
            foreach (var raw in SplitItems(body))
            {
                var item = raw.Trim(); if (item.Length == 0) continue;
                var m = Regex.Match(item, @"^(\w+)\s*(>=|<=|=)?\s*(.*)$", RegexOptions.Singleline);
                if (!m.Success) continue;
                var key = m.Groups[1].Value.ToLowerInvariant() + (m.Groups[2].Value == ">=" ? ">" : m.Groups[2].Value == "<=" ? "<" : "");
                var val = m.Groups[3].Value.Trim();
                float F() => float.Parse(val, CultureInfo.InvariantCulture);
                int I(int def) => val.Length == 0 ? def : (int)ParseNum(val);
                switch (key)
                {
                    case "n": case "name": p.Name = val.Length > 31 ? val[..31] : val; d.Name = "General purpose decoder '" + p.Name + "'"; break;
                    case "m": case "modulation": mod = val.ToUpperInvariant(); break;
                    case "s": case "short": d.Short = F(); haveShort = true; break;
                    case "l": case "long": d.Long = F(); break;
                    case "y": case "sync": d.Sync = F(); break;
                    case "g": case "gap": d.Gap = F(); break;
                    case "r": case "reset": d.Reset = F(); break;
                    case "t": case "tolerance": d.Tolerance = F(); break;
                    case "bits>": p.MinBits = I(0); break;
                    case "bits<": p.MaxBits = I(0); break;
                    case "bits": p.MinBits = p.MaxBits = I(0); break;
                    case "rows>": p.MinRows = I(0); break;
                    case "rows<": p.MaxRows = I(0); break;
                    case "rows": p.MinRows = p.MaxRows = I(0); break;
                    case "repeats>": p.MinRepeats = I(0); break;
                    case "repeats<": p.MaxRepeats = I(0); break;
                    case "repeats": p.MinRepeats = p.MaxRepeats = I(0); break;
                    case "invert": p.Invert = I(1) != 0; break;
                    case "reflect": p.Reflect = I(1) != 0; break;
                    case "match": p.MatchBits = ParseBits(val, out var ml); p.MatchLen = ml; break;
                    case "preamble": p.PreambleBits = ParseBits(val, out var pl); p.PreambleLen = pl; break;
                    case "countonly": p.CountOnly = I(1) != 0; break;
                    case "unique": p.Unique = I(1) != 0; break;
                    case "decode_uart": p.DecodeUart = val.ToLowerInvariant() == "8n1" ? 1 : val.ToLowerInvariant() == "8o1" ? 3 : 2; break;
                    case "decode_dm": p.DecodeDm = I(1) != 0; break;
                    case "decode_mc": p.DecodeMc = I(1) != 0; break;
                    case "symbol_zero": p.SymbolZero = ParseSymbol(val); break;
                    case "symbol_one": p.SymbolOne = ParseSymbol(val); break;
                    case "symbol_sync": p.SymbolSync = ParseSymbol(val); break;
                    case "get": if (p.Getters.Count < 12) p.Getters.Add(ParseGetter(val)); break;
                    case "prio": case "priority": break;
                    default: return null;
                }
            }
            if (p.Name.Length == 0 || mod.Length == 0 || !haveShort || d.Reset == 0) return null;
            d.Modulation = mod switch
            {
                "OOK_MC_ZEROBIT" => Modulation.OokManchesterZeroBit, "OOK_PCM" => Modulation.OokPcm, "OOK_RZ" => Modulation.OokPcm, "OOK_PPM" => Modulation.OokPpm,
                "OOK_PWM" => Modulation.OokPwm, "OOK_DMC" => Modulation.OokDmc, "OOK_PIWM_RAW" => Modulation.OokPiwmRaw, "OOK_PIWM_DC" => Modulation.OokPiwmDc,
                "OOK_MC_OSV1" => Modulation.OokOsv1, "FSK_PCM" => Modulation.FskPcm, "FSK_PWM" => Modulation.FskPwm, "FSK_MC_ZEROBIT" => Modulation.FskManchesterZeroBit,
                _ => (Modulation)(-1)
            };
            if ((int)d.Modulation < 0) return null;
            if (p.MinBits < p.MatchLen) p.MinBits = p.MatchLen;
            if (p.MinBits > 0 && p.MinRepeats < 1) p.MinRepeats = 1;
            d.Decode = bb => Run(bb, x => Callback(p, x));
            return d;
        }

        private static ulong ParseNum(string s)
        {
            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return ulong.Parse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (s.Length > 1 && s[0] == '0' && s.All(char.IsDigit)) return Convert.ToUInt64(s, 8);
            var m = Regex.Match(s, @"^-?\d+"); return m.Success ? (ulong)long.Parse(m.Value, CultureInfo.InvariantCulture) : 0;
        }

        /// <summary>bitbuffer_parse() for one row: "{24}24b659" = the first 24 bits of the hex digits, "{20}" alone = 20 zero bits.</summary>
        private static byte[] ParseBits(string code, out int len)
        {
            var bits = new List<int>(); var width = -1;
            for (var i = 0; i < code.Length; i++)
            {
                var c = code[i];
                if (c == ' ') continue;
                if (c == '0' && i + 1 < code.Length && (code[i + 1] == 'x' || code[i + 1] == 'X')) { i++; continue; }
                if (c == '{') { var e = code.IndexOf('}', i); if (e < 0) break; width = (int)ParseNum(code.Substring(i + 1, e - i - 1)); i = e; continue; }
                int data;
                if (c >= '0' && c <= '9') data = c - '0'; else if (c >= 'A' && c <= 'F') data = c - 'A' + 10; else if (c >= 'a' && c <= 'f') data = c - 'a' + 10; else continue;
                for (var k = 3; k >= 0; k--) bits.Add((data >> k) & 1);
            }
            if (width >= 0) { while (bits.Count < width) bits.Add(0); if (bits.Count > width) bits.RemoveRange(width, bits.Count - width); }
            len = Math.Min(bits.Count, 1024);
            var row = new byte[130];
            for (var i = 0; i < len; i++) if (bits[i] != 0) row[i / 8] |= (byte)(0x80 >> (i % 8));
            return row;
        }

        private static uint ParseSymbol(string code)
        {
            var b = ParseBits(code, out var len);
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3] | (uint)len;
        }

        private static Getter ParseGetter(string arg)
        {
            var g = new Getter(); var i = 0;
            while (i < arg.Length)
            {
                while (i < arg.Length && arg[i] == ':') i++;
                if (i >= arg.Length) break;
                if (arg[i] == '[') { i = ParseMap(arg, i, g); continue; }
                var e = i; var depth = 0;
                while (e < arg.Length && !(arg[e] == ':' && depth == 0)) { if (arg[e] == '{') depth++; else if (arg[e] == '}') depth--; e++; }
                var tok = arg[i..e]; i = e;
                if (tok.Length == 0) continue;
                if (tok[0] == '@') g.BitOffset = (int)ParseNum(tok[1..]);
                else if (tok[0] == '{' || char.IsDigit(tok[0])) { var row = ParseBits(tok, out var n); g.BitCount = n; g.Mask = ExtractNumber(row, 0, n); }
                else if (tok[0] == '%') g.Format = tok;
                else g.Name = tok.Length > 31 ? tok[..31] : tok;
            }
            return g;
        }

        private static int ParseMap(string s, int c, Getter g)
        {
            while (c < s.Length && s[c] == ' ') c++;
            if (c < s.Length && s[c] == '[') c++;
            while (c < s.Length)
            {
                while (c < s.Length && s[c] == ' ') c++;
                if (c < s.Length && s[c] == ']') return c + 1;
                var k0 = c; while (c < s.Length && s[c] != ':' && s[c] != ' ' && s[c] != ']') c++;
                var key = ParseNum(s[k0..c]);
                while (c < s.Length && s[c] == ' ') c++;
                if (c < s.Length && s[c] == ':') c++;
                while (c < s.Length && s[c] == ' ') c++;
                var e = c; while (e < s.Length && s[e] != ' ' && s[e] != ']') e++;
                g.Maps.Add(new Map { Key = key, Val = s[c..e] });
                c = e;
            }
            return c;
        }

        private static int BitAt(byte[] d, int b) => (d[b >> 3] >> (7 - (b & 7))) & 1;

        private static ulong CompactNumber(byte[] data, int bitOffset, ulong mask)
        {
            var top = 0; while ((mask >> top) != 0) top++;
            ulong val = 0;
            for (var b = top - 1; b >= 0; --b) { if ((mask & (1UL << b)) != 0) { val <<= 1; val |= (ulong)BitAt(data, bitOffset); } bitOffset++; }
            return val;
        }

        private static ulong ExtractNumber(byte[] data, int bitOffset, int bitCount)
        {
            var pos = bitOffset / 8; var shl = bitOffset - pos * 8; var len = (shl + bitCount + 7) / 8; var shr = 8 * len - shl - bitCount;
            ulong val = data[pos];
            val = (ulong)((byte)(val << shl) >> shl);
            for (var i = 1; i < len - 1; ++i) val = val << 8 | data[pos + i];
            if (len > 1) val = (val << (8 - shr)) | (ulong)(data[pos + len - 1] >> shr); else val >>= shr;
            return val;
        }

        private static string RowBytes(byte[] bits, int numBits)
        {
            var sb = new StringBuilder();
            for (var col = 0; col < (numBits + 7) / 8; col++) sb.Append(bits[col].ToString("x2"));
            var n = 2 * (numBits + 3) / 8; return n < sb.Length ? sb.ToString(0, n) : sb.ToString();
        }

        private static void RenderGetters(Rtl433Message data, byte[] bits, Params p)
        {
            foreach (var g in p.Getters)
            {
                if (g.BitCount <= 0) break;
                var val = g.Mask != 0 ? CompactNumber(bits, g.BitOffset, g.Mask) : ExtractNumber(bits, g.BitOffset, g.BitCount);
                var mapped = g.Maps.FirstOrDefault(x => x.Key == val);
                if (mapped != null) data.A(g.Name, mapped.Val); else data.A(g.Name, (long)val);
            }
        }

        private static bool SymbolMatch(byte[] msg, int offset, int numBits, uint symbol)
        {
            var len = (int)(symbol & 0x1f);
            if (len == 0 || numBits < len) return false;      // like the original, whose result is the symbol length: a missing (zero length) symbol never matches
            for (var pos = 0; pos < len; pos++)
            {
                var mPos = offset + pos; var mBit = (msg[mPos / 8] >> (7 - (mPos % 8))) & 1; var sBit = (int)((symbol >> (31 - pos)) & 1);
                if (mBit != sBit) return false;
            }
            return true;
        }

        private static int ExtractSymbols(byte[] msg, int offset, int numBits, uint zero, uint one, uint sync, byte[] dst)
        {
            int zl = (int)(zero & 0x1f), ol = (int)(one & 0x1f), sl = (int)(sync & 0x1f); var dl = 0;
            while (numBits >= 1)
            {
                if (SymbolMatch(msg, offset, numBits, sync)) { offset += sl; numBits -= sl; }
                else if (SymbolMatch(msg, offset, numBits, zero)) { offset += zl; numBits -= zl; dl++; }
                else if (SymbolMatch(msg, offset, numBits, one)) { offset += ol; numBits -= ol; dst[dl / 8] |= (byte)(0x80 >> (dl % 8)); dl++; }
                else break;
            }
            return dl;
        }

        private static int Callback(Params p, BitBuffer bb)
        {
            var matchCount = 0;
            if (bb.NumRows < p.MinRows || (p.MaxRows != 0 && bb.NumRows > p.MaxRows)) return DECODE_ABORT_LENGTH;
            for (var i = 0; i < bb.NumRows; i++)
                if (bb.BitsPerRow[i] >= p.MinBits && (p.MaxBits == 0 || bb.BitsPerRow[i] <= p.MaxBits)) matchCount++;
            if (matchCount == 0) return DECODE_ABORT_LENGTH;
            var r = bb.FindRepeatedRow(p.MinRepeats, p.MinBits);
            if (r < 0) return DECODE_ABORT_EARLY;
            if (p.Invert) bb.Invert();
            if (p.Reflect) for (var i = 0; i < bb.NumRows; i++) reflect_bytes(bb.Bb[i], (bb.BitsPerRow[i] + 7) / 8);

            if (p.MatchLen > 0)
            {
                r = -1; matchCount = 0;
                for (var i = 0; i < bb.NumRows; i++)
                    if (bb.Search(i, 0, p.MatchBits, p.MatchLen) < bb.BitsPerRow[i]) { if (r < 0) r = i; matchCount++; }
                if (matchCount == 0) return DECODE_FAIL_SANITY;
            }
            if (p.PreambleLen > 0)
            {
                r = -1; matchCount = 0;
                for (var i = 0; i < bb.NumRows; i++)
                {
                    var pos = bb.Search(i, 0, p.PreambleBits, p.PreambleLen);
                    if (pos < bb.BitsPerRow[i])
                    {
                        if (r < 0) r = i;
                        matchCount++; pos += p.PreambleLen;
                        var len = bb.BitsPerRow[i] - pos;
                        var tmp = new byte[bb.Bb[i].Length]; bb.ExtractBytes(i, pos, tmp, len);
                        Array.Clear(bb.Bb[i]); Array.Copy(tmp, bb.Bb[i], Math.Min(tmp.Length, (len + 7) / 8)); bb.BitsPerRow[i] = len;
                    }
                }
                if (matchCount == 0) return DECODE_FAIL_SANITY;
            }
            if (p.SymbolZero != 0)
                for (var i = 0; i < bb.NumRows; i++)
                {
                    var tmp = new byte[bb.Bb[i].Length]; var len = ExtractSymbols(bb.Bb[i], 0, bb.BitsPerRow[i], p.SymbolZero, p.SymbolOne, p.SymbolSync, tmp);
                    Array.Clear(bb.Bb[i]); Array.Copy(tmp, bb.Bb[i], Math.Min(tmp.Length, (len + 7) / 8)); bb.BitsPerRow[i] = len;
                }
            if (p.DecodeUart != 0)
                for (var i = 0; i < bb.NumRows; i++)
                {
                    var tmp = new byte[bb.Bb[i].Length]; var len = p.DecodeUart == 3 ? extract_bytes_uart_8o1(bb.Bb[i], 0, bb.BitsPerRow[i], tmp) : p.DecodeUart == 1 ? extract_bytes_uart(bb.Bb[i], 0, bb.BitsPerRow[i], tmp) : 0;
                    Array.Clear(bb.Bb[i]); Array.Copy(tmp, bb.Bb[i], Math.Min(tmp.Length, len)); bb.BitsPerRow[i] = len * 8;
                }
            if (p.DecodeDm)
                for (var i = 0; i < bb.NumRows; i++)
                {
                    var tmp = new BitBuffer(); bb.DifferentialManchesterDecode(i, 0, tmp, bb.BitsPerRow[i]); var len = tmp.BitsPerRow[0];
                    Array.Clear(bb.Bb[i]); Array.Copy(tmp.Bb[0], bb.Bb[i], Math.Min(tmp.Bb[0].Length, (len + 7) / 8)); bb.BitsPerRow[i] = len;
                }
            if (p.DecodeMc)
                for (var i = 0; i < bb.NumRows; i++)
                {
                    var tmp = new BitBuffer(); bb.ManchesterDecode(i, 0, tmp, bb.BitsPerRow[i]); var len = tmp.BitsPerRow[0];
                    Array.Clear(bb.Bb[i]); Array.Copy(tmp.Bb[0], bb.Bb[i], Math.Min(tmp.Bb[0].Length, (len + 7) / 8)); bb.BitsPerRow[i] = len;
                }

            if (p.Unique)
            {
                var m = new Rtl433Message().A("model", p.Name).A("count", matchCount).A("num_rows", bb.NumRows).A("len", bb.BitsPerRow[r]).A("data", RowBytes(bb.Bb[r], bb.BitsPerRow[r]));
                RenderGetters(m, bb.Bb[r], p);
                Emit(m); return 1;
            }
            if (p.CountOnly) { Emit(new Rtl433Message().A("model", p.Name).A("count", matchCount)); return 1; }

            var rows = new List<string>(); var codes = new List<string>();
            for (var i = 0; i < bb.NumRows; i++)
            {
                var bytes = RowBytes(bb.Bb[i], bb.BitsPerRow[i]);
                var row = new Rtl433Message().A("len", bb.BitsPerRow[i]).A("data", bytes);
                RenderGetters(row, bb.Bb[i], p);
                rows.Add(string.Join(", ", row.Select(kv => kv.Key + "=" + Convert.ToString(kv.Value, CultureInfo.InvariantCulture))));
                codes.Add("{" + bb.BitsPerRow[i] + "}" + (bytes.Length == 0 ? "0" : bytes));
            }
            Emit(new Rtl433Message().A("model", p.Name).A("count", matchCount).A("num_rows", bb.NumRows).A("rows", string.Join("; ", rows)).A("codes", string.Join(",", codes)));
            return 1;
        }
    }
}
