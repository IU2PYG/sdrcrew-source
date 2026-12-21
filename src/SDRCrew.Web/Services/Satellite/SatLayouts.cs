using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The telemetry definitions of gr-satellites (GPL-3.0-or-later, Daniel Estevez and contributors) as data: nested fields, bit fields, choices by
    /// frame type. They are converted by <c>tools/TelemetryImport/gen.py</c>, which also makes the test frames that check this reader against the
    /// original definitions. Frames are read from their first byte (AX.25 or CSP header included); where a layout cannot be followed, or the frame
    /// ends, what was read until then is kept.
    /// </summary>
    public static class SatLayouts
    {
        private static readonly Lazy<Dictionary<string, (int[] Norad, JsonElement Layout)>> All = new(() =>
        {
            using var s = typeof(SatLayouts).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Satellite.Data.sat_layouts.json.gz")!;
            using var z = new GZipStream(s, CompressionMode.Decompress);
            var doc = JsonDocument.Parse(z);
            return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name,
                p => (p.Value.GetProperty("norad").EnumerateArray().Select(n => n.GetInt32()).ToArray(), p.Value.GetProperty("layout")));
        });

        public static IEnumerable<string> Names => All.Value.Keys;

        /// <summary>The name of the layout of a satellite; null when there is none.</summary>
        public static string? NameFor(int norad) => All.Value.FirstOrDefault(p => p.Value.Norad.Contains(norad)).Key;

        /// <summary>Every value of a frame as (dotted path, number or text); empty when the frame is not of this layout.</summary>
        public static IReadOnlyList<(string Path, object Value)> Read(string name, byte[] frame)
        {
            var reader = new Reader(frame);
            try { reader.Node(All.Value[name].Layout, ""); }
            catch (NotThisFrame) { return Array.Empty<(string, object)>(); }
            catch (Stop) { }
            return reader.Values;
        }

        /// <summary>The lines shown under a received packet: the values of the satellite's layout, without the radio headers.</summary>
        public static IReadOnlyList<string> Describe(int norad, byte[] frame)
        {
            if (NameFor(norad) is not { } name) return Array.Empty<string>();
            var values = Read(name, frame).Where(v => !v.Path.Contains("header", StringComparison.OrdinalIgnoreCase)).ToList();
            if (values.Count == 0) return Array.Empty<string>();
            var lines = new List<string> { "    [gr-satellites: " + name + "]" };
            foreach (var (path, value) in values.Take(120))
                lines.Add("    " + path + " = " + (value is double d ? d.ToString("0.#####", CultureInfo.InvariantCulture) : value.ToString()));
            return lines;
        }

        private sealed class Stop : Exception { }
        private sealed class NotThisFrame : Exception { }

        private sealed class Reader
        {
            private readonly byte[] _data;
            private int _bit;
            private int _inBits;
            private int _unnamed;
            public readonly List<(string Path, object Value)> Values = new();
            private void Add(string path, object value) { if (_unnamed == 0) Values.Add((path, value)); }

            public Reader(byte[] data) => _data = data;

            private ulong Take(int width)
            {
                if (width > 64 || _bit + width > _data.Length * 8) throw new Stop();
                ulong v = 0;
                for (var i = 0; i < width; i++, _bit++) v = v << 1 | (ulong)((_data[_bit >> 3] >> (7 - (_bit & 7))) & 1);
                return v;
            }

            private void Skip(int units)
            {
                var bits = (long)units * (_inBits > 0 ? 1 : 8);
                if (_bit + bits > _data.Length * 8) throw new Stop();
                _bit += (int)bits;
            }

            private static string Join(string path, string name) => path.Length == 0 ? name : name.Length == 0 ? path : path + "." + name;

            /// <summary>The value of a field named from the structure that holds the choice, or from the ones around it.</summary>
            private object? Seek(JsonElement names, string at)
            {
                var tail = string.Join(".", names.EnumerateArray().Select(n => n.GetString()));
                var scope = at;
                while (true)
                {
                    scope = scope.Contains('.') ? scope[..scope.LastIndexOf('.')] : "";
                    var wanted = scope.Length == 0 ? tail : scope + "." + tail;
                    for (var i = Values.Count - 1; i >= 0; i--) if (Values[i].Path == wanted) return Values[i].Value;
                    if (scope.Length == 0) return null;
                }
            }

            private static string Text(object? v) => v is double d ? d.ToString("0.#####", CultureInfo.InvariantCulture) : v?.ToString() ?? "";

            public void Node(JsonElement node, string path)
            {
                switch (node.GetProperty("k").GetString())
                {
                    case "s":
                        foreach (var f in node.GetProperty("f").EnumerateArray())
                        {
                            // a field with no name (reserved bits) is read but not shown
                            var named = f.TryGetProperty("n", out var n) && n.GetString()!.Length > 0;
                            if (!named) _unnamed++;
                            try { Node(f, Join(path, named ? n.GetString()! : "")); }
                            finally { if (!named) _unnamed--; }
                        }
                        break;
                    case "i":
                        // inside a bit field every "byte" of a whole-byte type is one bit
                        Number(node, path, _inBits > 0 ? node.GetProperty("w").GetInt32() : node.GetProperty("w").GetInt32() * 8, node.GetProperty("w").GetInt32());
                        break;
                    case "b": Number(node, path, node.GetProperty("w").GetInt32(), node.GetProperty("w").GetInt32() / 8); break;
                    case "f":
                    {
                        var width = node.GetProperty("w").GetInt32();
                        var raw = Take(width * 8);
                        if (node.GetProperty("le").GetBoolean()) raw = Swap(raw, width);
                        var v = width == 4 ? BitConverter.Int32BitsToSingle((int)(uint)raw) : BitConverter.Int64BitsToDouble((long)raw);
                        Add(path, Converted(node, v));
                        break;
                    }
                    case "flag": Add(path, (double)Take(_inBits > 0 ? 1 : 8) == 0 ? 0.0 : 1.0); break;
                    case "p": Skip(node.GetProperty("w").GetInt32()); break;
                    case "pad":
                    {
                        var end = _bit + node.GetProperty("w").GetInt32() * (_inBits > 0 ? 1 : 8);
                        Node(node.GetProperty("x"), path);
                        if (end > _data.Length * 8) throw new Stop();
                        _bit = Math.Max(_bit, end);
                        break;
                    }
                    case "const":
                        foreach (var expected in Convert.FromHexString(node.GetProperty("v").GetString()!))
                            if ((byte)Take(8) != expected) throw new NotThisFrame();
                        break;
                    case "bits":
                        _inBits++;
                        Node(node.GetProperty("x"), path);
                        _inBits--;
                        break;
                    case "a":
                    {
                        var count = node.GetProperty("c").GetInt32();
                        for (var i = 1; i <= count; i++) Node(node.GetProperty("x"), Join(path, i.ToString(CultureInfo.InvariantCulture)));
                        break;
                    }
                    case "until":
                    {
                        var last = node.GetProperty("p").EnumerateArray().Select(n => n.GetString()!).ToArray();
                        for (var i = 1; i <= 12; i++)
                        {
                            var before = Values.Count;
                            Node(node.GetProperty("x"), Join(path, i.ToString(CultureInfo.InvariantCulture)));
                            var stop = Join(Join(path, i.ToString(CultureInfo.InvariantCulture)), string.Join(".", last));
                            if (Values.Skip(before).Any(v => v.Path == stop && v.Value is double d && d != 0)) break;
                        }
                        break;
                    }
                    case "if":
                    {
                        var hit = node.GetProperty("c").EnumerateArray().All(c =>
                            (Text(Seek(c.GetProperty("p"), path)) == c.GetProperty("v").GetString()) != c.GetProperty("ne").GetBoolean());
                        if (hit) Node(node.GetProperty("x"), path);
                        else if (node.TryGetProperty("y", out var other)) Node(other, path);
                        break;
                    }
                    case "sw":
                        if (node.GetProperty("cases").TryGetProperty(Text(Seek(node.GetProperty("p"), path)), out var chosen)) Node(chosen, path);
                        else if (node.TryGetProperty("y", out var fallback)) Node(fallback, path);
                        break;
                    case "sel":
                    {
                        // the first alternative that reads whole wins; one that is cut short (we cannot follow it to the end) is only taken if it is the last
                        var (bit, count, inBits) = (_bit, Values.Count, _inBits);
                        var alternatives = node.GetProperty("alt").EnumerateArray().ToArray();
                        for (var i = 0; i < alternatives.Length; i++)
                        {
                            try { Node(alternatives[i], path); return; }
                            catch (Exception e) when (e is NotThisFrame || (e is Stop && i < alternatives.Length - 1))
                            {
                                (_bit, _inBits) = (bit, inBits);
                                Values.RemoveRange(count, Values.Count - count);
                            }
                        }
                        throw new NotThisFrame();
                    }
                    default: throw new Stop();
                }
            }

            private static ulong Swap(ulong v, int bytes)
            {
                ulong r = 0;
                for (var i = 0; i < bytes; i++) { r = r << 8 | (v & 0xFF); v >>= 8; }
                return r;
            }

            private void Number(JsonElement node, string path, int bits, int bytes)
            {
                var raw = Take(bits);
                if (node.GetProperty("le").GetBoolean()) raw = Swap(raw, bytes);
                var signed = node.GetProperty("s").GetBoolean();
                double v = signed && bits < 64 && (raw >> (bits - 1) & 1) != 0 ? (long)raw - (1L << bits) : signed ? (long)raw : raw;
                if (node.TryGetProperty("e", out var names) && names.TryGetProperty(Text(v), out var name)) Add(path, name.GetString()!);
                else Add(path, Converted(node, v));
            }

            private static double Converted(JsonElement node, double v)
            {
                if (node.TryGetProperty("t", out var table))
                {
                    var i = (int)v - node.GetProperty("t0").GetInt32();
                    return i >= 0 && i < table.GetArrayLength() ? table[i].GetDouble() : v;
                }
                if (node.TryGetProperty("poly", out var poly))
                {
                    double r = 0, power = 1;
                    foreach (var c in poly.EnumerateArray()) { r += c.GetDouble() * power; power *= v; }
                    return r;
                }
                return node.TryGetProperty("a", out var a) ? a.GetDouble() + node.GetProperty("m").GetDouble() * v : v;
            }
        }
    }
}
