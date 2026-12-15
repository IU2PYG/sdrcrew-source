using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Rtl433Native
{
    /// <summary>
    /// What the settings page and its "extra arguments" box ask of the receiver, in rtl_433's own words: the frequency (with "@rate", or several to hop between), -s, -H, -Y minsnr/minlevel/autolevel,
    /// -A, -R (protocol numbers of "rtl_433 -R help"), -X (flex decoder specs), -f and -p/-g (the settings page has them too). Anything else is reported and ignored.
    /// </summary>
    internal sealed class Rtl433Options
    {
        public readonly List<long> Frequencies = new();
        public int? SampleRate; public int HopSeconds = 600;
        public PulseTuning Tuning = new(); public bool Analyze;
        public readonly HashSet<int> Enable = new(), Disable = new();
        public readonly List<string> FlexSpecs = new();
        public readonly List<string> Ignored = new();
        public int? Ppm; public string? Gain;

        public static long ParseFrequency(string text)
        {
            text = text.Trim(); var mult = 1.0;
            if (text.EndsWith("M", StringComparison.OrdinalIgnoreCase)) { mult = 1e6; text = text[..^1]; }
            else if (text.EndsWith("k", StringComparison.OrdinalIgnoreCase)) { mult = 1e3; text = text[..^1]; }
            else if (text.EndsWith("G", StringComparison.OrdinalIgnoreCase)) { mult = 1e9; text = text[..^1]; }
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (long)(v * mult) : 433_920_000;
        }

        private static int ParseRate(string text)
        {
            text = text.Trim(); var mult = 1.0;
            if (text.EndsWith("k", StringComparison.OrdinalIgnoreCase)) { mult = 1e3; text = text[..^1]; }
            else if (text.EndsWith("M", StringComparison.OrdinalIgnoreCase)) { mult = 1e6; text = text[..^1]; }
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (int)(v * mult) : 0;
        }

        /// <summary>Words of a command line, with 'single' and "double" quotes kept together.</summary>
        internal static List<string> Tokenize(string text)
        {
            var l = new List<string>(); var sb = new StringBuilder(); char q = '\0'; var any = false;
            foreach (var c in text ?? "")
            {
                if (q != '\0') { if (c == q) q = '\0'; else sb.Append(c); }
                else if (c == '\'' || c == '"') { q = c; any = true; }
                else if (char.IsWhiteSpace(c)) { if (sb.Length > 0 || any) { l.Add(sb.ToString()); sb.Clear(); any = false; } }
                else sb.Append(c);
            }
            if (sb.Length > 0 || any) l.Add(sb.ToString());
            return l;
        }

        public static Rtl433Options Parse(Rtl433Settings s, string frequency)
        {
            var o = new Rtl433Options();
            // the frequency box: "433.92M", "868.95M@1200k", or several separated by commas/spaces to hop between
            foreach (var part in (frequency ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var f = part.Split('@', 2); o.Frequencies.Add(ParseFrequency(f[0]));
                if (f.Length > 1 && ParseRate(f[1]) is var r && r > 0) o.SampleRate = r;
            }
            if (o.Frequencies.Count == 0) o.Frequencies.Add(433_920_000);
            if (s.HighSensitivity) { o.Tuning.MinSnrDb = 3; o.Tuning.AutoLevel = true; }     // "-Y autolevel -Y minsnr=3"
            if (s.EnablePulseAnalyzer) o.Analyze = true;
            if (s.PpmError != 0) o.Ppm = s.PpmError;
            if (!string.IsNullOrWhiteSpace(s.Gain) && !s.Gain.Equals("auto", StringComparison.OrdinalIgnoreCase)) o.Gain = s.Gain;

            var tok = Tokenize(s.ExtraArguments ?? "");
            for (var i = 0; i < tok.Count; i++)
            {
                var w = tok[i];
                // "-s1024k" and "-s 1024k" are the same in rtl_433's option parser
                string Val() => w.Length > 2 ? w[2..] : i + 1 < tok.Count ? tok[++i] : "";
                if (!w.StartsWith('-') || w.Length < 2) { o.Ignored.Add(w); continue; }
                switch (w[1])
                {
                    case 's': { var r = ParseRate(Val()); if (r >= 100_000 && r <= 3_200_000) o.SampleRate = r; else o.Ignored.Add("-s"); break; }
                    case 'H': { var v = Val(); if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var h) && h >= 1) o.HopSeconds = (int)h; break; }
                    case 'f': { var v = Val(); o.Frequencies.Add(ParseFrequency(v)); break; }
                    case 'p': { if (int.TryParse(Val(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)) o.Ppm = p; break; }
                    case 'g': { var v = Val(); if (v.Length > 0) o.Gain = v; break; }
                    case 'A': o.Analyze = true; break;
                    case 'Y':
                        {
                            var v = Val();
                            var t = PulseTuning.Parse(v);
                            if (v.StartsWith("minsnr", StringComparison.OrdinalIgnoreCase)) o.Tuning.MinSnrDb = t.MinSnrDb;
                            else if (v.StartsWith("minlevel", StringComparison.OrdinalIgnoreCase)) o.Tuning.MinLevelDb = t.MinLevelDb;
                            else if (v.StartsWith("autolevel", StringComparison.OrdinalIgnoreCase)) o.Tuning.AutoLevel = t.AutoLevel;
                            else o.Ignored.Add("-Y " + v);
                            break;
                        }
                    case 'R': { if (int.TryParse(Val(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) { if (n < 0) o.Disable.Add(-n); else o.Enable.Add(n); } break; }
                    case 'X': { var v = Val(); if (v.Length > 0) o.FlexSpecs.Add(v); break; }
                    // output, input and logging options of rtl_433 that mean nothing here
                    case 'F': case 'M': case 'd': case 'v': case 'q': case 'C': case 'T': case 'E': case 'D': case 'w': case 'W': case 'r': case 'c': case 'G': case 'l': case 'a': case 'z': case 'n': case 'S': case 'K': case 'u': case 'm': case 't': case 'L':
                        if ("FMdCTEcKGlnLtw".IndexOf(w[1]) >= 0 && w.Length == 2 && i + 1 < tok.Count) i++;       // these take a value
                        o.Ignored.Add(w); break;
                    default: o.Ignored.Add(w); break;
                }
            }
            return o;
        }

        // rtl_433's own sample rate for a few families that need more than 250 kS/s
        public int RateFor(long hz)
        {
            if (SampleRate is { } r) return r;
            if (hz >= 868_900_000 && hz <= 869_000_000) return 1_200_000;
            if (hz >= 868_200_000 && hz <= 868_500_000) return 1_024_000;
            if (hz >= 912_500_000 && hz <= 912_700_000) return 2_400_000;
            if (hz >= 902_000_000 && hz <= 928_000_000) return 1_000_000;
            return 250_000;
        }

        // ---- protocol numbers ("-R 40") -> our decoders, by name ----
        private static Dictionary<int, string>? _table;
        private static Dictionary<int, string> Table()
        {
            if (_table != null) return _table;
            var d = new Dictionary<int, string>();
            try
            {
                var asm = typeof(Rtl433Options).Assembly; using var st = asm.GetManifestResourceStream("SDRCrew.Web.Services.Rtl433Native.protocols.txt");
                if (st != null) using (var r = new StreamReader(st)) { string? line; while ((line = r.ReadLine()) != null) { var k = line.IndexOf('|'); if (k > 0 && int.TryParse(line[..k], out var n)) d[n] = line[(k + 1)..]; } }
            }
            catch { }
            return _table = d;
        }

        private static string Norm(string s) => new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

        /// <summary>The decoders for one protocol number: same name as rtl_433 gives it, or one of our shorter names that starts it.</summary>
        internal static IEnumerable<DeviceDef> ForProtocol(int number, IEnumerable<DeviceDef> all)
        {
            if (!Table().TryGetValue(number, out var name)) return Enumerable.Empty<DeviceDef>();
            var n = Norm(name);
            return all.Where(d => { var dn = Norm(d.Name); return dn == n || (dn.Length >= 5 && n.StartsWith(dn, StringComparison.Ordinal)); });
        }

        /// <summary>The decoders to run: the usual set (or all of them), narrowed or widened by -R, plus the -X flex specs.</summary>
        public List<DeviceDef> BuildDevices(bool allDecoders, List<string> notes)
        {
            var list = (allDecoders ? Rtl433Devices.EverythingOn : Rtl433Devices.All).Select(d => d.Clone()).ToList();
            if (Enable.Count > 0)
            {
                foreach (var d in list) d.Disabled = true;
                foreach (var n in Enable)
                {
                    var found = ForProtocol(n, list).ToList();
                    if (found.Count == 0) notes.Add(Loc.T($"-R {n}: protocollo non disponibile nel decoder nativo", $"-R {n}: protocol not available in the native decoder"));
                    foreach (var d in found) d.Disabled = false;
                }
            }
            foreach (var n in Disable) foreach (var d in ForProtocol(n, list)) d.Disabled = true;
            foreach (var spec in FlexSpecs)
            {
                DeviceDef? d = null; try { d = FlexDecoder.FromSpec(spec); } catch { }
                if (d == null) notes.Add(Loc.T($"-X: specifica flex non valida: {spec}", $"-X: invalid flex spec: {spec}"));
                else { d.Disabled = false; list.Add(d); }
            }
            return list;
        }
    }
}
