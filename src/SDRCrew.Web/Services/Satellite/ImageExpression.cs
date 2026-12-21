using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Small expression language for picture channels, evaluated pixel by pixel over whole pictures: <c>(ch2 - ch1) / (ch2 + ch1)</c>, <c>1 - ch5</c>, <c>clamp(ch2 * 1.4, 0, 1)</c>.
    /// Variables are channel names (values 0..1), numbers are constants. Operators + - * / ^ with the usual precedence, unary minus, parentheses, and the functions
    /// min, max, clamp, abs, sqrt, log, exp, pow, sin, cos, sq, gamma(x, g), inv(x) = 1 - x, if(cond, a, b) (cond &gt; 0 chooses a).
    /// </summary>
    public sealed class ImageExpression
    {
        private abstract class Node { public abstract float[] Eval(IReadOnlyDictionary<string, float[]> v, int n); }
        private sealed class Num : Node { public float V; public override float[] Eval(IReadOnlyDictionary<string, float[]> v, int n) { var a = new float[n]; Array.Fill(a, V); return a; } }
        private sealed class Var : Node
        {
            public string Name = "";
            public override float[] Eval(IReadOnlyDictionary<string, float[]> v, int n) => v.TryGetValue(Name, out var a) ? a : throw new KeyNotFoundException(Name);
        }
        private sealed class Bin : Node
        {
            public char Op; public Node L = null!, R = null!;
            public override float[] Eval(IReadOnlyDictionary<string, float[]> v, int n)
            {
                var a = L.Eval(v, n); var b = R.Eval(v, n); var o = new float[n];
                for (var i = 0; i < n; i++) o[i] = Op switch { '+' => a[i] + b[i], '-' => a[i] - b[i], '*' => a[i] * b[i], '/' => b[i] == 0 ? 0 : a[i] / b[i], '<' => a[i] < b[i] ? 1 : 0, '>' => a[i] > b[i] ? 1 : 0, 'l' => a[i] <= b[i] ? 1 : 0, 'g' => a[i] >= b[i] ? 1 : 0, _ => (float)Math.Pow(Math.Max(0, a[i]), b[i]) };
                return o;
            }
        }
        private sealed class Neg : Node { public Node X = null!; public override float[] Eval(IReadOnlyDictionary<string, float[]> v, int n) { var a = X.Eval(v, n); var o = new float[n]; for (var i = 0; i < n; i++) o[i] = -a[i]; return o; } }
        private sealed class Fn : Node
        {
            public string Name = ""; public List<Node> Args = new();
            public override float[] Eval(IReadOnlyDictionary<string, float[]> v, int n)
            {
                var a = Args.Select(x => x.Eval(v, n)).ToArray(); var o = new float[n];
                for (var i = 0; i < n; i++)
                    o[i] = Name switch
                    {
                        "min" => Math.Min(a[0][i], a[1][i]), "max" => Math.Max(a[0][i], a[1][i]), "clamp" => Math.Clamp(a[0][i], a[1][i], a[2][i]), "abs" => Math.Abs(a[0][i]),
                        "sqrt" => (float)Math.Sqrt(Math.Max(0, a[0][i])), "log" => a[0][i] <= 0 ? 0 : (float)Math.Log(a[0][i]), "exp" => (float)Math.Exp(a[0][i]), "pow" => (float)Math.Pow(Math.Max(0, a[0][i]), a[1][i]),
                        "sin" => (float)Math.Sin(a[0][i]), "cos" => (float)Math.Cos(a[0][i]), "sq" => a[0][i] * a[0][i], "gamma" => (float)Math.Pow(Math.Clamp(a[0][i], 0, 1), 1 / Math.Max(1e-6, a[1][i])),
                        "inv" => 1 - a[0][i], "if" => a[0][i] > 0 ? a[1][i] : a[2][i], _ => 0
                    };
                return o;
            }
        }

        private static readonly Dictionary<string, int> Arity = new()
        {
            ["min"] = 2, ["max"] = 2, ["clamp"] = 3, ["abs"] = 1, ["sqrt"] = 1, ["log"] = 1, ["exp"] = 1, ["pow"] = 2, ["sin"] = 1, ["cos"] = 1, ["sq"] = 1, ["gamma"] = 2, ["inv"] = 1, ["if"] = 3,
        };

        private readonly Node _root; public string Source { get; }
        private readonly HashSet<string> _vars = new();
        /// <summary>The channel names the expression reads.</summary>
        public IReadOnlyCollection<string> Variables => _vars;

        private ImageExpression(string src, Node root) { Source = src; _root = root; Collect(root); }
        private void Collect(Node n)
        {
            switch (n) { case Var v: _vars.Add(v.Name); break; case Bin b: Collect(b.L); Collect(b.R); break; case Neg g: Collect(g.X); break; case Fn f: foreach (var a in f.Args) Collect(a); break; }
        }

        public static ImageExpression Parse(string text)
        {
            var p = new Parser(text); var root = p.ParseTop(); p.End(); return new ImageExpression(text, root);
        }

        /// <summary>Evaluates over pictures of <paramref name="n"/> pixels (every variable an array of that length).</summary>
        public float[] Evaluate(IReadOnlyDictionary<string, float[]> channels, int n) => _root.Eval(channels, n);

        private sealed class Parser
        {
            private readonly string _s; private int _i;
            public Parser(string s) { _s = s; }
            private void Ws() { while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++; }
            public void End() { Ws(); if (_i < _s.Length) throw new FormatException($"unexpected '{_s[_i]}' at {_i}"); }
            /// <summary>Lowest precedence: <c>cond ? a : b</c>, with the comparisons &lt; &gt; &lt;= &gt;= inside the condition.</summary>
            public Node ParseTop()
            {
                var c = ParseCompare(); Ws();
                if (_i < _s.Length && _s[_i] == '?')
                {
                    _i++; var a = ParseTop(); Ws();
                    if (_i >= _s.Length || _s[_i] != ':') throw new FormatException("missing : in ?");
                    _i++; var o = ParseTop(); var f = new Fn { Name = "if" }; f.Args.Add(c); f.Args.Add(a); f.Args.Add(o); return f;
                }
                return c;
            }
            private Node ParseCompare()
            {
                var l = ParseExpr();
                while (true)
                {
                    Ws(); if (_i >= _s.Length || (_s[_i] != '<' && _s[_i] != '>')) return l;
                    var lt = _s[_i++] == '<'; var eq = _i < _s.Length && _s[_i] == '='; if (eq) _i++;
                    l = new Bin { Op = lt ? (eq ? 'l' : '<') : (eq ? 'g' : '>'), L = l, R = ParseExpr() };
                }
            }
            public Node ParseExpr()
            {
                var l = ParseTerm();
                while (true) { Ws(); if (_i < _s.Length && (_s[_i] == '+' || _s[_i] == '-')) { var op = _s[_i++]; l = new Bin { Op = op, L = l, R = ParseTerm() }; } else return l; }
            }
            private Node ParseTerm()
            {
                var l = ParseUnary();
                while (true) { Ws(); if (_i < _s.Length && (_s[_i] == '*' || _s[_i] == '/')) { var op = _s[_i++]; l = new Bin { Op = op, L = l, R = ParseUnary() }; } else return l; }
            }
            private Node ParseUnary()
            {
                Ws(); if (_i < _s.Length && _s[_i] == '-') { _i++; return new Neg { X = ParseUnary() }; }
                if (_i < _s.Length && _s[_i] == '+') { _i++; return ParseUnary(); }
                return ParsePower();
            }
            private Node ParsePower()
            {
                var b = ParseAtom(); Ws();
                if (_i < _s.Length && _s[_i] == '^') { _i++; return new Bin { Op = '^', L = b, R = ParseUnary() }; } // right-associative
                return b;
            }
            private Node ParseAtom()
            {
                Ws(); if (_i >= _s.Length) throw new FormatException("unexpected end");
                var c = _s[_i];
                if (c == '(') { _i++; var e = ParseTop(); Ws(); if (_i >= _s.Length || _s[_i] != ')') throw new FormatException("missing )"); _i++; return e; }
                if (char.IsDigit(c) || c == '.')
                {
                    var st = _i; while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.')) _i++;
                    return new Num { V = float.Parse(_s.AsSpan(st, _i - st), NumberStyles.Float, CultureInfo.InvariantCulture) };
                }
                if (char.IsLetter(c) || c == '_')
                {
                    var st = _i; while (_i < _s.Length && (char.IsLetterOrDigit(_s[_i]) || _s[_i] == '_')) _i++;
                    var name = _s.Substring(st, _i - st).ToLowerInvariant(); Ws();
                    if (_i < _s.Length && _s[_i] == '(')
                    {
                        if (!Arity.TryGetValue(name, out var ar)) throw new FormatException($"unknown function {name}");
                        _i++; var f = new Fn { Name = name };
                        Ws(); if (_i < _s.Length && _s[_i] != ')') { while (true) { f.Args.Add(ParseTop()); Ws(); if (_i < _s.Length && _s[_i] == ',') { _i++; continue; } break; } }
                        Ws(); if (_i >= _s.Length || _s[_i] != ')') throw new FormatException("missing )"); _i++;
                        if (f.Args.Count != ar) throw new FormatException($"{name} takes {ar} arguments");
                        return f;
                    }
                    return name switch { "pi" => new Num { V = (float)Math.PI }, _ => new Var { Name = name } };
                }
                throw new FormatException($"unexpected '{c}' at {_i}");
            }
        }
    }

    /// <summary>Named colour composites: three expressions for red, green and blue over the channels of an instrument, with a contrast stretch.</summary>
    public static class ColorComposites
    {
        public sealed record Preset(string Id, string Name, string Red, string Green, string Blue, bool Stretch = true);

        /// <summary>MSU-MR (Meteor-M LRPT): ch1 0.5-0.7 um, ch2 0.7-1.1, ch3 1.6-1.8, ch4 3.5-4.1, ch5 10.5-11.5, ch6 11.5-12.5.</summary>
        public static readonly Preset[] MsuMr =
        {
            new("221", "221 (vegetazione / vegetation)", "ch2", "ch2", "ch1"),
            new("321", "321 (neve e nuvole / snow and cloud)", "ch3", "ch2", "ch1"),
            new("124", "124 (nuvole fredde in blu / cold cloud in blue)", "ch1", "ch2", "1 - ch4"),          // more counts = warmer: the thermal channel is turned over
            new("125", "125 (termico 11 um / 11 um thermal)", "ch1", "ch2", "1 - ch5"),
            new("ndvi", "NDVI (grigio)", "(ch2 - ch1) / (ch2 + ch1) * 0.5 + 0.5", "(ch2 - ch1) / (ch2 + ch1) * 0.5 + 0.5", "(ch2 - ch1) / (ch2 + ch1) * 0.5 + 0.5"),
            new("split", "Finestra divisa / split window (ch5 - ch6)", "clamp(0.5 + (ch5 - ch6) * 4, 0, 1)", "clamp(0.5 + (ch5 - ch6) * 4, 0, 1)", "clamp(0.5 + (ch5 - ch6) * 4, 0, 1)"),
        };

        /// <summary>Builds an RGB picture from <paramref name="channels"/> (8-bit pictures of the same size, named ch1..chN); null if a needed channel is missing.</summary>
        public static byte[]? Build(Preset p, IReadOnlyDictionary<string, byte[]> channels, int width, int height)
        {
            var n = width * height; var f = new Dictionary<string, float[]>();
            ImageExpression r, g, b;
            try { r = ImageExpression.Parse(p.Red); g = ImageExpression.Parse(p.Green); b = ImageExpression.Parse(p.Blue); } catch { return null; }
            foreach (var v in r.Variables.Concat(g.Variables).Concat(b.Variables).Distinct())
            {
                if (!channels.TryGetValue(v, out var px) || px.Length < n) return null;
                var a = new float[n]; for (var i = 0; i < n; i++) a[i] = px[i] / 255f; f[v] = a;
            }
            var planes = new[] { r.Evaluate(f, n), g.Evaluate(f, n), b.Evaluate(f, n) }; var o = new byte[n * 3];
            // where no channel has data the picture stays black, also when a channel is used turned over; those pixels do not count for the stretch either
            for (var i = 0; i < n; i++) if (f.Values.All(a => a[i] == 0)) planes[0][i] = planes[1][i] = planes[2][i] = float.NaN;
            for (var c = 0; c < 3; c++)
            {
                float lo = 0, hi = 1;
                if (p.Stretch)
                {
                    // ignore black fill (no data) and take the 1 % and 99 % points
                    var plane = planes[c]; float min = float.MaxValue, max = float.MinValue; var count = 0;
                    foreach (var x in plane) if (!float.IsNaN(x)) { if (x < min) min = x; if (x > max) max = x; count++; }
                    if (count > 0)
                    {
                        // percentiles from a histogram: sorting millions of pixels took many seconds
                        var bins = new int[65536]; var scale = max > min ? 65535.0 / (max - min) : 0;
                        foreach (var x in plane) if (!float.IsNaN(x)) bins[(int)((x - min) * scale)]++;
                        float At(int rank) { var seen = 0; for (var k = 0; k < bins.Length; k++) if ((seen += bins[k]) > rank) return scale > 0 ? (float)(min + k / scale) : min; return max; }
                        lo = At((int)(count * 0.01)); hi = At(Math.Min(count - 1, (int)(count * 0.99))); if (hi <= lo) hi = lo + 1e-3f;
                    }
                }
                for (var i = 0; i < n; i++) o[i * 3 + c] = (byte)Math.Clamp((planes[c][i] - lo) / (hi - lo) * 255, 0, 255);
            }
            return o;
        }
    }
}
