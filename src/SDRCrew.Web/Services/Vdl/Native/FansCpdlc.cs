using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SDRCrew.Web.Services.Vdl.Native
{
    /// <summary>A decoded ASN.1 value: the type it was read as, and what it holds.</summary>
    public sealed class PerValue
    {
        public string Type = ""; public string Name = ""; public string Kind = "";
        public long? Number; public string? Text; public string? EnumName; public bool? Flag; public byte[]? Bytes;
        public List<PerValue> Items = new();      // SEQUENCE members / SEQUENCE OF items / the one chosen member of a CHOICE
        public string? ChoiceName;
    }

    /// <summary>
    /// ASN.1 unaligned PER (ITU-T X.691) decoder driven by a type table (data/fans_cpdlc.json), used for the FANS-1/A CPDLC messages that travel in ACARS (ARINC 622, labels AA / BA ...).
    /// The table and the message element texts come from libacars (MIT licence), see data/README-fans_cpdlc.txt.
    /// </summary>
    public sealed class FansCpdlc
    {
        private sealed class Constr { public long Lo, Hi; public int Bits; public bool Ext, Unbounded; }
        private sealed class Member { public string Name = "", Type = ""; public Constr? Val, Size; }
        private sealed class TypeDef
        {
            public string Kind = ""; public Constr? Val, Size; public string? Alphabet; public List<Member> Members = new(); public HashSet<int> Optional = new();
            public int ExtStart = -1, ExtStop = -1; public List<(long Value, string Name)> Enum = new(); public bool EnumExt;
        }

        private sealed class Reader
        {
            private readonly byte[] _b; private int _pos; public Reader(byte[] b) { _b = b; }
            public int Position => _pos; public int Length => _b.Length * 8;
            public long Read(int n)
            {
                long v = 0;
                for (var i = 0; i < n; i++)
                {
                    if (_pos >= _b.Length * 8) throw new FormatException("ran out of bits");
                    v = (v << 1) | (long)((_b[_pos >> 3] >> (7 - (_pos & 7))) & 1); _pos++;
                }
                return v;
            }
            public void Skip(int n) { if (_pos + n > _b.Length * 8) throw new FormatException("ran out of bits"); _pos += n; }
        }

        private readonly Dictionary<string, TypeDef> _types = new();
        private readonly Dictionary<string, string> _up = new(), _down = new();
        private readonly Dictionary<string, (string Fmt, string? Label)> _labels = new();
        private readonly Dictionary<string, (string Unit, double Scale, int Dec)> _units = new();
        private readonly Dictionary<string, (string Unit, double PhysLo, long IntLo, double Res)> _typeUnits = new();

        private static FansCpdlc? _default, _atn;
        public static FansCpdlc? Default => _default ??= TryLoad("fans_cpdlc.json");
        /// <summary>The ATN B1 type table (ULCS, ACSE, CM, CPDLC) of ICAO Doc 9705.</summary>
        public static FansCpdlc? Atn => _atn ??= TryLoad("atn_cpdlc.json");

        private static FansCpdlc? TryLoad(string file)
        {
            var dir = AppContext.BaseDirectory;
            for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
            {
                var p = Path.Combine(dir, "data", file);
                if (File.Exists(p)) { try { return new FansCpdlc(File.ReadAllText(p)); } catch { return null; } }
            }
            return null;
        }

        public FansCpdlc(string json)
        {
            using var doc = JsonDocument.Parse(json); var r = doc.RootElement;
            Constr? C(JsonElement e) { if (e.ValueKind != JsonValueKind.Object) return null; return new Constr { Lo = e.GetProperty("lo").GetInt64(), Hi = e.GetProperty("hi").GetInt64(), Bits = e.GetProperty("bits").GetInt32(), Ext = e.TryGetProperty("ext", out var x) && x.GetBoolean(), Unbounded = e.TryGetProperty("unbounded", out var ub) && ub.GetBoolean() }; }
            foreach (var t in r.GetProperty("schema").EnumerateObject())
            {
                var d = new TypeDef { Kind = t.Value.GetProperty("k").GetString()! };
                if (t.Value.TryGetProperty("v", out var v)) d.Val = C(v);
                if (t.Value.TryGetProperty("s", out var s)) d.Size = C(s);
                if (t.Value.TryGetProperty("a", out var a)) d.Alphabet = a.GetString();
                if (t.Value.TryGetProperty("m", out var m))
                    foreach (var me in m.EnumerateArray())
                    {
                        var mm = new Member { Name = me.TryGetProperty("n", out var n) ? n.GetString()! : "", Type = me.GetProperty("t").GetString()! };
                        if (me.TryGetProperty("v", out var mv)) mm.Val = C(mv); if (me.TryGetProperty("s", out var ms)) mm.Size = C(ms);
                        d.Members.Add(mm);
                    }
                if (t.Value.TryGetProperty("o", out var o)) foreach (var i in o.EnumerateArray()) d.Optional.Add(i.GetInt32());
                if (t.Value.TryGetProperty("x", out var x)) { d.ExtStart = x[0].GetInt32(); d.ExtStop = x[1].GetInt32(); }
                if (t.Value.TryGetProperty("e", out var e)) { foreach (var pair in e.EnumerateArray()) d.Enum.Add((pair[0].GetInt64(), pair[1].GetString()!)); d.EnumExt = t.Value.TryGetProperty("ex", out var ex) && ex.GetBoolean(); }
                _types[t.Name] = d;
            }
            if (r.TryGetProperty("up", out var up)) foreach (var p in up.EnumerateObject()) _up[p.Name] = p.Value.GetString()!;
            if (r.TryGetProperty("down", out var dn)) foreach (var p in dn.EnumerateObject()) _down[p.Name] = p.Value.GetString()!;
            if (r.TryGetProperty("templates", out var tp)) foreach (var p in tp.EnumerateObject()) { _up[p.Name] = p.Value.GetString()!; _down[p.Name] = p.Value.GetString()!; }
            if (r.TryGetProperty("units", out var un)) foreach (var p in un.EnumerateObject()) _units[p.Name] = (p.Value[0].GetString()!, p.Value[1].GetDouble(), p.Value[2].GetInt32());
            if (r.TryGetProperty("unitsByType", out var ut)) foreach (var p in ut.EnumerateObject()) _typeUnits[p.Name] = (p.Value[0].GetString()!, p.Value[1].GetDouble(), p.Value[2].GetInt64(), p.Value[3].GetDouble());
            if (r.TryGetProperty("labels", out var lb)) foreach (var p in lb.EnumerateObject()) _labels[p.Name] = (p.Value[0].GetString()!, p.Value[1].ValueKind == JsonValueKind.Null ? null : p.Value[1].GetString());
        }

        // ---------------------------------------------------------------- decoding

        /// <summary>Decodes a complete FANS-1/A uplink or downlink CPDLC message (the root type is the message with its header and message elements).</summary>
        public PerValue Decode(byte[] data, bool uplink)
        {
            return DecodeAs(data, uplink ? "FANSATCUplinkMessage" : "FANSATCDownlinkMessage", out _);
        }

        /// <summary>Decodes a value of the named type from the start of the data; bitsLeft tells how many bits were not used.</summary>
        public PerValue DecodeAs(byte[] data, string typeName, out int bitsLeft)
        {
            try { var rd = new Reader(data); var v = DecodeType(rd, typeName, null, null, ""); bitsLeft = rd.Length - rd.Position; return v; }
            catch (FormatException) { throw; }
            catch (Exception ex) when (ex is OverflowException or ArgumentException or IndexOutOfRangeException or InvalidOperationException or OutOfMemoryException) { throw new FormatException(ex.Message); }
        }

        public bool HasType(string name) => _types.ContainsKey(name);

        /// <summary>One message element as a line of text: the standard phraseology with the values filled in.</summary>
        public string ElementLine(PerValue el, bool uplink) => ElementText(el, uplink);

        private static long Ceil(long range) { var b = 0; while ((1L << b) < range) b++; return b; }

        private static long SmallNumber(Reader r)
        {
            if (r.Read(1) == 0) return r.Read(6);
            return Unconstrained(r, false);          // (rare) semi-constrained: length + octets
        }

        private static long Length(Reader r)
        {
            if (r.Read(1) == 0) return r.Read(7);
            if (r.Read(1) == 0) return r.Read(14);
            throw new FormatException("fragmented length");
        }

        private static long Unconstrained(Reader r, bool signed)
        {
            var n = (int)Length(r); long v = 0;
            for (var i = 0; i < n; i++) v = (v << 8) | r.Read(8);
            if (signed && n > 0 && n < 8 && (v & (1L << (8 * n - 1))) != 0) v -= 1L << (8 * n);
            return v;
        }

        private PerValue DecodeType(Reader r, string typeName, Constr? valOverride, Constr? sizeOverride, string memberName)
        {
            if (!_types.TryGetValue(typeName, out var t)) t = Primitive(typeName);
            var res = new PerValue { Type = typeName, Name = memberName, Kind = t.Kind };
            var val = valOverride ?? t.Val; var size = sizeOverride ?? t.Size;
            switch (t.Kind)
            {
                case "NULL": break;
                case "BOOLEAN": res.Flag = r.Read(1) == 1; break;
                case "NativeInteger":
                    if (val == null) { res.Number = Unconstrained(r, true); break; }
                    if (val.Unbounded) { if (val.Ext && r.Read(1) == 1) { res.Number = Unconstrained(r, true); break; } res.Number = val.Lo + Unconstrained(r, false); break; }
                    if (val.Ext && r.Read(1) == 1) { res.Number = Unconstrained(r, true); break; }
                    res.Number = val.Lo + (val.Hi == val.Lo ? 0 : r.Read(val.Bits)); break;
                case "NativeEnumerated":
                {
                    var ext = val?.Ext == true || t.EnumExt;
                    long idx;
                    if (ext && r.Read(1) == 1) { idx = SmallNumber(r) + t.Enum.Count; }
                    else idx = val != null ? r.Read(val.Bits) : 0;
                    res.Number = idx < t.Enum.Count ? t.Enum[(int)idx].Value : idx; res.EnumName = idx < t.Enum.Count ? t.Enum[(int)idx].Name : "extension " + idx; break;
                }
                case "IA5String": case "NumericString": case "VisibleString": case "PrintableString":
                {
                    long n; var bitsPer = val?.Bits ?? (t.Alphabet != null ? (int)Math.Max(1, Ceil(t.Alphabet.Length)) : t.Kind == "NumericString" ? 4 : 7);
                    if (t.Alphabet == null && t.Kind == "NumericString") t = new TypeDef { Kind = t.Kind, Val = t.Val, Size = t.Size, Alphabet = " 0123456789" };
                    n = Count(r, size);
                    var sb = new StringBuilder();
                    for (var i = 0; i < n; i++) { var c = (int)r.Read(bitsPer); sb.Append(t.Alphabet != null ? (c < t.Alphabet.Length ? t.Alphabet[c] : '?') : (char)c); }
                    res.Text = sb.ToString(); break;
                }
                case "OCTET_STRING":
                {
                    long n = Count(r, size);
                    var bytes = new byte[n]; for (var i = 0; i < n; i++) bytes[i] = (byte)r.Read(8); res.Bytes = bytes; res.Text = Convert.ToHexString(bytes); break;
                }
                case "BIT_STRING":
                {
                    long n = Count(r, size); var bytes = new byte[(n + 7) / 8];
                    for (var i = 0; i < n; i++) if (r.Read(1) == 1) bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
                    res.Bytes = bytes; res.Number = n; res.Text = n <= 32 ? string.Concat(Enumerable.Range(0, (int)n).Select(i => ((bytes[i >> 3] >> (7 - (i & 7))) & 1).ToString())) : Convert.ToHexString(bytes); break;
                }
                case "OID":
                {
                    var n = (int)Length(r); var bytes = new byte[n]; for (var i = 0; i < n; i++) bytes[i] = (byte)r.Read(8);
                    res.Bytes = bytes; res.Text = Oid(bytes); break;
                }
                case "OPEN": { var n = (int)Length(r); var bytes = new byte[n]; for (var i = 0; i < n; i++) bytes[i] = (byte)r.Read(8); res.Bytes = bytes; res.Text = Convert.ToHexString(bytes); break; }
                case "SEQUENCE":
                {
                    var ext = t.ExtStart >= 0 && r.Read(1) == 1;
                    var opt = t.Members.Select((m, i) => i).Where(i => t.Optional.Contains(i) && !IsAddition(t, i)).ToList();
                    var present = new HashSet<int>(); foreach (var i in opt) if (r.Read(1) == 1) present.Add(i);
                    for (var i = 0; i < t.Members.Count; i++)
                    {
                        if (IsAddition(t, i)) continue;
                        if (t.Optional.Contains(i) && !present.Contains(i)) continue;
                        var m = t.Members[i]; res.Items.Add(DecodeType(r, m.Type, m.Val, m.Size, m.Name));
                    }
                    if (ext) SkipExtensions(r);
                    break;
                }
                case "CHOICE":
                {
                    var root = (int)(val != null ? val.Hi + 1 : t.Members.Count);
                    var ext = val?.Ext == true && r.Read(1) == 1;
                    if (ext) { var ei = SmallNumber(r); var len = (int)Length(r); r.Skip(len * 8); res.ChoiceName = "extension " + (ei + root); break; }
                    var idx = root <= 1 ? 0 : (int)(r.Read(val != null ? val.Bits : (int)Ceil(root)));
                    if (idx >= t.Members.Count) throw new FormatException("choice index out of range");
                    var m = t.Members[idx]; res.ChoiceName = m.Name; var item = DecodeType(r, m.Type, m.Val, m.Size, m.Name); res.Items.Add(item); break;
                }
                case "SEQUENCE_OF":
                {
                    var n = Count(r, size);
                    var m = t.Members[0]; for (var i = 0; i < n; i++) res.Items.Add(DecodeType(r, m.Type, m.Val, m.Size, ""));
                    break;
                }
                default: throw new FormatException("unsupported type " + t.Kind);
            }
            return res;
        }

        // asn1c keeps the last root member before the extension marker and the first one after it: what lies between them are the additions
        // number of items / bits / octets of a SIZE constrained type
        private static long Count(Reader r, Constr? size)
        {
            if (size == null || size.Unbounded) { if (size != null && size.Ext) r.Read(1); return Length(r); }
            if (size.Ext && r.Read(1) == 1) return Length(r);
            return size.Hi == size.Lo ? size.Lo : size.Lo + r.Read(size.Bits);
        }

        private static string Oid(byte[] b)
        {
            var parts = new List<string>(); long v = 0; var first = true;
            foreach (var x in b)
            {
                v = (v << 7) | (uint)(x & 0x7F);
                if ((x & 0x80) != 0) continue;
                if (first) { var a = v < 40 ? 0 : v < 80 ? 1 : 2; parts.Add(a.ToString()); parts.Add((v - 40 * a).ToString()); first = false; }
                else parts.Add(v.ToString());
                v = 0;
            }
            return string.Join(".", parts);
        }

        private static bool IsAddition(TypeDef t, int i) => t.ExtStart >= 0 && i > t.ExtStart && (t.ExtStop < 0 || i < t.ExtStop);

        private static void SkipExtensions(Reader r)
        {
            var n = (int)SmallNumber(r) + 1; var bits = new bool[n]; for (var i = 0; i < n; i++) bits[i] = r.Read(1) == 1;
            foreach (var b in bits) if (b) { var len = (int)Length(r); r.Skip(len * 8); }
        }

        private static TypeDef Primitive(string name) => name switch
        {
            "NativeInteger" => new TypeDef { Kind = "NativeInteger" },
            "NativeEnumerated" => new TypeDef { Kind = "NativeEnumerated" },
            "IA5String" => new TypeDef { Kind = "IA5String" },
            "NumericString" => new TypeDef { Kind = "NumericString" },
            "BOOLEAN" => new TypeDef { Kind = "BOOLEAN" },
            "NULL" => new TypeDef { Kind = "NULL" },
            "OCTET_STRING" => new TypeDef { Kind = "OCTET_STRING" },
            "UNSUPPORTED" => throw new FormatException("a type that is not supported"),
            _ => throw new FormatException("unknown type " + name),
        };

        // ---------------------------------------------------------------- text

        /// <summary>Every value of a decoded structure as an indented name: value list (for messages without a template, such as context management).</summary>
        public List<string> Dump(PerValue v, int indent = 0)
        {
            var lines = new List<string>(); DumpInto(v, indent, lines); return lines;
        }

        private void DumpInto(PerValue v, int indent, List<string> lines)
        {
            var pad = new string(' ', indent * 2); var name = v.Name.Length > 0 ? v.Name : "";
            switch (v.Kind)
            {
                case "SEQUENCE": case "SEQUENCE_OF":
                    if (name.Length > 0) lines.Add(pad + name + ":");
                    foreach (var c in v.Items) DumpInto(c, name.Length > 0 ? indent + 1 : indent, lines);
                    break;
                case "CHOICE":
                {
                    var head = pad + (name.Length > 0 ? name + ": " : "") + (v.ChoiceName ?? "?");
                    var child = v.Items.Count > 0 ? v.Items[0] : null;
                    if (child == null || child.Kind is "NULL") lines.Add(head);
                    else if (child.Kind is "SEQUENCE" or "CHOICE" or "SEQUENCE_OF") { lines.Add(head + ":"); child.Name = ""; DumpInto(child, indent + 1, lines); }
                    else lines.Add(head + ": " + Leaf(child));
                    break;
                }
                default: lines.Add(pad + (name.Length > 0 ? name + ": " : "") + Leaf(v)); break;
            }
        }

        private static string Leaf(PerValue v) => v.Kind switch
        {
            "NativeEnumerated" => v.EnumName ?? "", "NativeInteger" => v.Number?.ToString(CultureInfo.InvariantCulture) ?? "", "BOOLEAN" => v.Flag == true ? "yes" : "no", "NULL" => "",
            _ => v.Text ?? "",
        };

        /// <summary>The message as text lines: header, then every message element with its template text and the labelled values.</summary>
        public List<string> Describe(PerValue msg, bool uplink)
        {
            var lines = new List<string>();
            var hdr = msg.Items.FirstOrDefault(i => i.Type == "FANSATCMessageHeader");
            if (hdr != null) foreach (var f in hdr.Items) lines.Add(Line(f));
            foreach (var el in msg.Items.Where(i => i.Type != "FANSATCMessageHeader"))
            {
                if (el.Type.EndsWith("MsgElementId", StringComparison.Ordinal)) Element(el, uplink, lines);
                else if (el.Type.EndsWith("MsgElementIdSequence", StringComparison.Ordinal)) foreach (var e in el.Items) Element(e, uplink, lines);
            }
            return lines;
        }

        /// <summary>The message elements alone, as one line each (template with the values filled in where they can be).</summary>
        public List<string> ElementTexts(PerValue msg, bool uplink)
        {
            var res = new List<string>();
            foreach (var el in msg.Items)
            {
                if (el.Type.EndsWith("MsgElementId", StringComparison.Ordinal)) res.Add(ElementText(el, uplink));
                else if (el.Type.EndsWith("MsgElementIdSequence", StringComparison.Ordinal)) foreach (var e in el.Items) res.Add(ElementText(e, uplink));
            }
            return res;
        }

        private string ElementText(PerValue el, bool uplink)
        {
            var name = el.ChoiceName ?? ""; var table = uplink ? _up : _down;
            var tpl = table.TryGetValue(name, out var s) ? s : name;
            var slots = tpl.Count(c => c == '[');
            var vals = new List<string>();
            if (el.Items.Count > 0 && slots > 0)
            {
                var node = el.Items[0]; var (nf, _) = _labels.TryGetValue(node.Type, out var nl) ? nl : ("", null);
                var special = nf is "FANSTime" or "FANSTimestamp" or "FANSLatitude" or "FANSLongitude" or "FANSBeaconCode";
                if (node.Kind == "SEQUENCE" && !special && node.Items.Count == slots) vals.AddRange(node.Items.Select(Value));          // one member per placeholder
                else if (slots == 1) vals.Add(node.Kind == "SEQUENCE" && !special && node.Items.Count > 3 ? string.Join(", ", node.Items.Take(3).Select(Value)) : Value(node));    // a long report: position and time only
            }
            var i = 0; var sb = new StringBuilder(); var inside = false; var cur = new StringBuilder();
            foreach (var ch in tpl)
            {
                if (ch == '[') { inside = true; cur.Clear(); }
                else if (ch == ']' && inside) { inside = false; sb.Append(i < vals.Count ? vals[i++] : "[" + cur + "]"); }
                else if (inside) cur.Append(ch); else sb.Append(ch);
            }
            return sb.ToString();
        }

        // flat list of the values of an element, in order, as text (used to fill the [placeholders])
        private void Collect(PerValue v, List<string> into)
        {
            var (fmt, label) = _labels.TryGetValue(v.Type, out var l) ? l : ("", null);
            switch (v.Kind)
            {
                case "SEQUENCE":
                    if (fmt is "FANSTime" or "FANSTimestamp" or "FANSLatitude" or "FANSLongitude" or "FANSBeaconCode") { into.Add(Value(v)); return; }
                    foreach (var c in v.Items) Collect(c, into); return;
                case "CHOICE": foreach (var c in v.Items) Collect(c, into); return;
                case "SEQUENCE_OF":
                    if (fmt == "FANSBeaconCode") { into.Add(Value(v)); return; }
                    foreach (var c in v.Items) Collect(c, into); return;
                default: into.Add(Value(v)); return;
            }
        }

        private void Element(PerValue el, bool uplink, List<string> lines)
        {
            lines.Add("Message data: " + ElementText(el, uplink));
            foreach (var c in el.Items) Detail(c, lines);
        }

        private void Detail(PerValue v, List<string> lines)
        {
            var (fmt, label) = _labels.TryGetValue(v.Type, out var l) ? l : ("", null);
            if (v.Kind is "SEQUENCE" or "CHOICE" or "SEQUENCE_OF" && !(fmt is "FANSTime" or "FANSTimestamp" or "FANSLatitude" or "FANSLongitude" or "FANSBeaconCode"))
            {
                if (label != null) lines.Add(label + ":");
                foreach (var c in v.Items) Detail(c, lines); return;
            }
            if (label != null) lines.Add(label + ": " + Value(v));          // free text and the like are already in the message line
        }

        private string Line(PerValue v)
        {
            var (_, label) = _labels.TryGetValue(v.Type, out var l) ? l : ("", null);
            return (label ?? v.Type) + ": " + Value(v);
        }

        /// <summary>One decoded value as text, with its unit.</summary>
        private string Value(PerValue v)
        {
            var (fmt, _) = _labels.TryGetValue(v.Type, out var l) ? l : ("", null);
            if (fmt == "FANSTime") return $"{Num(v, "hours"):00}:{Num(v, "minutes"):00}";
            if (fmt == "FANSTimestamp") return $"{Num(v, "hours"):00}:{Num(v, "minutes"):00}:{Num(v, "seconds"):00}";
            if (fmt is "FANSLatitude" or "FANSLongitude")
            {
                var deg = Num(v, fmt == "FANSLatitude" ? "latitudeDegrees" : "longitudeDegrees"); var min = v.Items.FirstOrDefault(i => i.Name == "minutesLatLon");
                var dir = v.Items.FirstOrDefault(i => i.Name.EndsWith("Direction", StringComparison.Ordinal))?.EnumName ?? "";
                var w = fmt == "FANSLatitude" ? "00" : "000";
                return min != null ? $"{deg.ToString(w)} {(min.Number ?? 0) / 10.0:00.0}' {dir}" : $"{deg.ToString(w)} deg {dir}";
            }
            if (fmt == "FANSBeaconCode") return string.Concat(v.Items.Select(i => i.Number));
            if (v.Kind == "NativeEnumerated") return v.EnumName ?? v.Number?.ToString() ?? "";
            if (v.Kind == "NativeInteger")
            {
                if (_typeUnits.TryGetValue(v.Type, out var tu)) return WithUnit((v.Number ?? 0), tu);
                if (_units.TryGetValue(fmt, out var u)) return ((v.Number ?? 0) * u.Scale).ToString("F" + u.Dec, CultureInfo.InvariantCulture) + u.Unit;
                return (v.Number ?? 0).ToString(CultureInfo.InvariantCulture);
            }
            if (v.Kind == "BOOLEAN") return v.Flag == true ? "yes" : "no";
            if (v.Kind == "NULL") return "";
            if (v.Text != null) return v.Text;
            return string.Join(" ", v.Items.Select(Value));
        }

        // an integer with the physical unit the ICAO definition gives (value = range start + (n - first integer) * resolution)
        private static string WithUnit(long n, (string Unit, double PhysLo, long IntLo, double Res) u)
        {
            var phys = u.PhysLo + (n - u.IntLo) * u.Res;
            var dec = u.Res >= 1 ? 0 : (int)Math.Ceiling(-Math.Log10(u.Res) - 1e-9);
            var num = phys.ToString("F" + dec, CultureInfo.InvariantCulture);
            return u.Unit switch
            {
                "Level (100 Feet)" => "FL" + ((long)Math.Round(phys)).ToString("000"), "Level (10 Meters)" => ((long)Math.Round(phys * 10)) + " m",
                "Kilohertz" => num + " kHz", "Megahertz" => num + " MHz", "Knots" or "Knot" => num + " kt", "Feet" => num + " ft", "Feet/Minute" => num + " ft/min", "Meter" => num + " m", "Meters/Minute" => num + " m/min",
                "Kilometer" => num + " km", "Kilometers/Hour" or "Kilometer/Hour" => num + " km/h", "Nautical Mile" => num + " nm", "Degree" or "degree" => num + " deg", "Degree Celsius" => num + " C", "Hectopascal" => num + " hPa",
                "Percent humidity" => num + " %", _ => ((long)Math.Round(phys)).ToString(CultureInfo.InvariantCulture),
            };
        }

        private static long Num(PerValue v, string name) => v.Items.FirstOrDefault(i => i.Name == name)?.Number ?? 0;
    }
}
