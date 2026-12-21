using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// A SatDump composite formula: statements ended by ';' (channel declarations <c>cch13=(13, brightness_temperature, min, max)</c>, tables
    /// <c>name=lut(file.png)</c>, named values in any order) and, last, one or three comma-separated values. Operators + - * / ^ comparisons &amp;&amp; || ?:
    /// and min, max, cos, sin, ln, log, exp, sqrt, abs; a table is read as <c>name(x, y, component)</c> with x and y in 0..1.
    /// </summary>
    internal sealed class SatDumpExpression
    {
        private readonly IReadOnlyDictionary<string, SatDumpScripts.Channel> _channels;
        private readonly Dictionary<string, string> _values = new();
        private readonly Dictionary<string, Func<int, double>> _compiled = new();
        private readonly Dictionary<string, PngReader.Picture> _tables = new();
        private readonly HashSet<string> _busy = new();
        private bool _missing;
        private string _text = "";
        private int _at;

        public int Width { get; private set; }
        public int Height { get; private set; }
        public List<Func<int, double>> Outputs { get; } = new();
        public bool Ready => !_missing && Outputs.Count > 0 && Width > 0;

        public SatDumpExpression(string source, IReadOnlyDictionary<string, SatDumpScripts.Channel> channels)
        {
            _channels = channels;
            var parts = source.Split(';').Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            var main = "";
            foreach (var part in parts)
            {
                var m = Regex.Match(part, @"^([A-Za-z_]\w*)\s*=(?!=)\s*(.+)$", RegexOptions.Singleline);
                if (!m.Success) { main = part; continue; }
                var name = m.Groups[1].Value;
                var value = m.Groups[2].Value.Trim();
                var table = Regex.Match(value, @"^lut\(\s*([\w\-./]+\.png)\s*\)$");
                var channel = Regex.Match(value, @"^\(\s*(\w+)\s*,\s*([A-Za-z_]\w*)\s*(?:,\s*([-\d.]*)\s*,\s*([-\d.]*)\s*)?\)$");
                var map = Regex.Match(value, @"^equp\(\s*maps/(\w+)\.\w+\s*\)$");
                if (map.Success) { _maps.Add(name); _mapPictures[name] = SatDumpScripts.Map(map.Groups[1].Value); }
                else if (table.Success) _tables[name] = SatDumpScripts.Lut(table.Groups[1].Value);
                else if (channel.Success)
                {
                    var unit = channel.Groups[2].Value;
                    var thermal = unit.StartsWith("brightness_temperature", StringComparison.Ordinal);
                    // limits left empty in the file: the whole usual range
                    var celsius = unit.EndsWith("celsius", StringComparison.Ordinal);
                    var low = channel.Groups[3].Value.Length > 0 ? Number(channel.Groups[3].Value) : thermal ? (celsius ? -90 : 180) : 0;
                    var high = channel.Groups[4].Value.Length > 0 ? Number(channel.Groups[4].Value) : thermal ? (celsius ? 60 : 330) : 1;
                    _compiled[name] = Calibrated(channel.Groups[1].Value, unit, low, high);
                }
                else _values[name] = value;
            }
            if (main.Length == 0 || _missing) return;
            _text = main;
            _at = 0;
            Outputs.Add(Ternary());
            while (Take(",")) Outputs.Add(Ternary());
            Skip();
            if (_at < _text.Length) throw new FormatException($"unexpected '{_text[_at]}'");
            // a map underneath needs to know where the picture is: the channels used say it
            if (_maps.Count > 0 && _geo == null) _missing = true;
        }

        private static double Number(string s) => double.Parse(s, CultureInfo.InvariantCulture);

        private Func<int, double> Missing() { _missing = true; return _ => 0; }

        private bool Fit(SatDumpScripts.Channel c)
        {
            // channels of different resolution: everything is brought to the size of the first one met
            if (Width == 0) { Width = c.Width; Height = c.Height; }
            _geo ??= c.Geo;
            return c.Width > 0 && c.Height > 0;
        }

        private Func<int, double> Sample(SatDumpScripts.Channel c, float[] data)
        {
            if (c.Width == Width && c.Height == Height) return i => data[i];
            int w = c.Width, h = c.Height;
            return i => data[(int)((long)(i / Width) * h / Height) * w + (int)((long)(i % Width) * w / Width)];
        }

        private Func<int, double> Calibrated(string channel, string unit, double min, double max)
        {
            if (!_channels.TryGetValue(channel, out var c) || !Fit(c)) return Missing();
            var span = max - min == 0 ? 1 : max - min;
            if (unit.StartsWith("brightness_temperature", StringComparison.Ordinal))
            {
                if (c.Kelvin == null) return Missing();
                var t = Sample(c, c.Kelvin());
                var zero = unit.EndsWith("celsius", StringComparison.Ordinal) ? 273.15 : 0;
                return i => { var v = (t(i) - zero - min) / span; return double.IsNaN(v) ? 0 : Math.Clamp(v, 0, 1); };
            }
            if (unit == "sun_angle")
            {
                if (c.Geo == null || c.Geo.TimeOfLine(0) == null) return Missing();
                _geo = c.Geo;
                // the sun's height above the horizon, degrees
                return i => Place(i) is { } p ? Math.Clamp((Math.Asin(Math.Clamp(p.CosZenith, -1, 1)) * 180 / Math.PI - min) / span, 0, 1) : 0;
            }
            if (unit is "reflective_radiance" or "sun_angle_compensated_reflective_radiance")
            {
                if (c.Radiance?.Invoke() is not { Length: > 0 } light) return Missing();
                var r = Sample(c, light);
                if (unit == "reflective_radiance") return i => { var v = (r(i) - min) / span; return double.IsNaN(v) ? 0 : Math.Clamp(v, 0, 1); };
                if (c.Geo == null || c.Geo.TimeOfLine(0) == null) return Missing();
                _geo = c.Geo;
                return i =>
                {
                    if (Place(i) is not { } p || p.CosZenith < 0.01) return 0;
                    var esd = 1.0 - 0.0167 * Math.Cos(2.0 * Math.PI * (p.Utc.DayOfYear - 3) / 365.0);
                    var v = (r(i) * esd * esd / p.CosZenith - min) / span;
                    return double.IsNaN(v) ? 0 : Math.Clamp(v, 0, 1);
                };
            }
            if (unit == "emissive_radiance")
            {
                if (c.Kelvin == null || c.Wavenumber <= 0) return Missing();
                var t = Sample(c, c.Kelvin());
                var nu = c.Wavenumber;
                return i =>
                {
                    var k = t(i);
                    if (double.IsNaN(k) || k <= 0) return 0;
                    var radiance = 1.1910427e-5 * nu * nu * nu / (Math.Exp(1.4387752 * nu / k) - 1);
                    return Math.Clamp((radiance - min) / span, 0, 1);
                };
            }
            if (unit == "equalized")
            {
                if (c.Raw == null) return Missing();
                return Sample(c, Equalized(c.Raw()));
            }
            var data = (c.Albedo ?? c.Raw)?.Invoke();
            if (data == null) return Missing();
            var s = Sample(c, data);
            return i => Math.Clamp((s(i) - min) / span, 0, 1);
        }

        private static float[] Equalized(float[] data)
        {
            var count = new int[65536];
            var used = 0;
            foreach (var v in data) if (v > 0) { count[(int)(Math.Min(1, v) * 65535)]++; used++; }
            var map = new float[65536];
            for (int k = 0, sum = 0; k < 65536; k++) { sum += count[k]; map[k] = used == 0 ? 0 : (float)sum / used; }
            return data.Select(v => v > 0 ? map[(int)(Math.Min(1, v) * 65535)] : 0).ToArray();
        }

        // ---- position of an output pixel, for the sun's angle and the maps underneath ----

        private readonly HashSet<string> _maps = new();
        private readonly Dictionary<string, PngReader.Picture> _mapPictures = new();
        private GeoRef? _geo;

        private (double Lat, double Lon, double CosZenith, DateTime Utc)? Place(int i)
        {
            var g = _geo!;
            var x = (i % Width + 0.5) * g.Width / Width - 0.5;
            var y = (i / Width + 0.5) * g.Height / Height - 0.5;
            if (g.Locate(x, y) is not { } p || g.TimeOfLine(y) is not { } utc) return null;
            return (p.Lat, p.Lon, AvhrrVisible.CosZenith(utc, p.Lat, p.Lon), utc);
        }

        private Func<int, double> Map(string name, Func<int, double> channel)
        {
            var map = _mapPictures[name];
            return i =>
            {
                var g = _geo;
                if (g == null) return 0;
                var x = (i % Width + 0.5) * g.Width / Width - 0.5;
                var y = (i / Width + 0.5) * g.Height / Height - 0.5;
                if (g.Locate(x, y) is not { } p) return 0;
                var mx = Math.Clamp((int)((p.Lon + 180) / 360 * map.Width), 0, map.Width - 1);
                var my = Math.Clamp((int)((90 - p.Lat) / 180 * map.Height), 0, map.Height - 1);
                var c = Math.Clamp((int)channel(i), 0, map.Channels - 1);
                return map.Samples[((long)my * map.Width + mx) * map.Channels + c];
            };
        }

        private Func<int, double> Identifier(string name)
        {
            if (_compiled.TryGetValue(name, out var f)) return f;
            if (_values.TryGetValue(name, out var source))
            {
                if (!_busy.Add(name)) throw new FormatException($"{name} refers to itself");
                var (text, at) = (_text, _at);
                _text = source;
                _at = 0;
                f = Ternary();
                (_text, _at) = (text, at);
                _busy.Remove(name);
                return _compiled[name] = f;
            }
            if (name.StartsWith("cch", StringComparison.Ordinal)) return Missing();
            if (name.StartsWith("ch", StringComparison.Ordinal) && name.Length > 2)
            {
                if (!_channels.TryGetValue(name[2..], out var c) || c.Raw == null || !Fit(c)) return Missing();
                return _compiled[name] = Sample(c, c.Raw());
            }
            throw new FormatException($"unknown name {name}");
        }

        private void Skip() { while (_at < _text.Length && char.IsWhiteSpace(_text[_at])) _at++; }

        private bool Take(string token)
        {
            Skip();
            if (_at + token.Length > _text.Length || string.CompareOrdinal(_text, _at, token, 0, token.Length) != 0) return false;
            _at += token.Length;
            return true;
        }

        private Func<int, double> Ternary()
        {
            var c = Or();
            if (!Take("?")) return c;
            var a = Ternary();
            if (!Take(":")) throw new FormatException("missing :");
            var b = Ternary();
            return i => c(i) != 0 ? a(i) : b(i);
        }

        private Func<int, double> Or()
        {
            var l = And();
            while (Take("||")) { var a = l; var b = And(); l = i => a(i) != 0 || b(i) != 0 ? 1 : 0; }
            return l;
        }

        private Func<int, double> And()
        {
            var l = Compare();
            while (Take("&&")) { var a = l; var b = Compare(); l = i => a(i) != 0 && b(i) != 0 ? 1 : 0; }
            return l;
        }

        private Func<int, double> Compare()
        {
            var l = Sum();
            while (true)
            {
                var a = l;
                if (Take("==")) { var b = Sum(); l = i => a(i) == b(i) ? 1 : 0; }
                else if (Take("!=")) { var b = Sum(); l = i => a(i) != b(i) ? 1 : 0; }
                else if (Take("<=")) { var b = Sum(); l = i => a(i) <= b(i) ? 1 : 0; }
                else if (Take(">=")) { var b = Sum(); l = i => a(i) >= b(i) ? 1 : 0; }
                else if (Take("<")) { var b = Sum(); l = i => a(i) < b(i) ? 1 : 0; }
                else if (Take(">")) { var b = Sum(); l = i => a(i) > b(i) ? 1 : 0; }
                else return l;
            }
        }

        private Func<int, double> Sum()
        {
            var l = Product();
            while (true)
            {
                var a = l;
                if (Take("+")) { var b = Product(); l = i => a(i) + b(i); }
                else if (Take("-")) { var b = Product(); l = i => a(i) - b(i); }
                else return l;
            }
        }

        private Func<int, double> Product()
        {
            var l = Unary();
            while (true)
            {
                var a = l;
                if (Take("*")) { var b = Unary(); l = i => a(i) * b(i); }
                else if (Take("/")) { var b = Unary(); l = i => { var d = b(i); return d == 0 ? 0 : a(i) / d; }; }
                else return l;
            }
        }

        private Func<int, double> Unary()
        {
            if (Take("-")) { var x = Unary(); return i => -x(i); }
            if (Take("+")) return Unary();
            var b = Atom();
            if (!Take("^")) return b;
            var e = Unary();
            return i => Math.Pow(Math.Max(0, b(i)), e(i));
        }

        private Func<int, double> Atom()
        {
            if (Take("("))
            {
                var inner = Ternary();
                if (!Take(")")) throw new FormatException("missing )");
                return inner;
            }
            Skip();
            var start = _at;
            if (_at < _text.Length && (char.IsDigit(_text[_at]) || _text[_at] == '.'))
            {
                while (_at < _text.Length && (char.IsDigit(_text[_at]) || _text[_at] == '.')) _at++;
                var v = Number(_text[start.._at]);
                return _ => v;
            }
            while (_at < _text.Length && (char.IsLetterOrDigit(_text[_at]) || _text[_at] == '_')) _at++;
            if (_at == start) throw new FormatException("unexpected end or symbol");
            var name = _text[start.._at];
            if (!Take("(")) return Identifier(name);
            var args = new List<Func<int, double>>();
            if (!Take(")"))
            {
                do args.Add(Ternary()); while (Take(","));
                if (!Take(")")) throw new FormatException("missing )");
            }
            if (_tables.TryGetValue(name, out var table) && args.Count == 3) return Table(table, args[0], args[1], args[2]);
            if (args.Count == 0) throw new FormatException($"{name} takes arguments");
            var a0 = args[0];
            if (_maps.Contains(name)) return Map(name, a0);
            return name switch
            {
                "min" => i => args.Min(f => f(i)),
                "max" => i => args.Max(f => f(i)),
                "cos" => i => Math.Cos(a0(i)),
                "sin" => i => Math.Sin(a0(i)),
                "ln" => i => a0(i) <= 0 ? 0 : Math.Log(a0(i)),
                "log" => i => a0(i) <= 0 ? 0 : Math.Log10(a0(i)),
                "exp" => i => Math.Exp(a0(i)),
                "sqrt" => i => Math.Sqrt(Math.Max(0, a0(i))),
                "abs" => i => Math.Abs(a0(i)),
                _ => throw new FormatException($"unknown function {name}"),
            };
        }

        private static Func<int, double> Table(PngReader.Picture t, Func<int, double> x, Func<int, double> y, Func<int, double> c) => i =>
        {
            double px = x(i), py = y(i);
            var tx = (int)(Math.Clamp(double.IsNaN(px) ? 0 : px, 0, 1) * (t.Width - 1));
            var ty = (int)(Math.Clamp(double.IsNaN(py) ? 0 : py, 0, 1) * (t.Height - 1));
            var ch = Math.Clamp((int)c(i), 0, t.Channels - 1);
            return t.Samples[((long)ty * t.Width + tx) * t.Channels + ch];
        };
    }
}
