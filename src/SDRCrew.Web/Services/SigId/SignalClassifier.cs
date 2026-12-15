using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>The families of signal the classifier tells apart. The order is the order of the model's outputs.</summary>
    public static class SignalClasses
    {
        public static readonly string[] Keys = { "am", "nfm", "wfm", "ssb", "carrier", "morse", "beacon", "fsk_slow", "fsk_fast", "psk", "multicarrier" };

        public static string Name(string key) => key switch
        {
            "am" => Loc.T("AM (voce)", "AM (voice)"),
            "nfm" => Loc.T("FM stretta (voce)", "narrow FM (voice)"),
            "wfm" => Loc.T("FM larga", "wide FM"),
            "ssb" => Loc.T("SSB (voce)", "SSB (voice)"),
            "carrier" => Loc.T("portante fissa", "steady carrier"),
            "morse" => Loc.T("telegrafia (CW)", "Morse (CW)"),
            "beacon" => Loc.T("faro / impulsi periodici", "beacon / periodic pulses"),
            "fsk_slow" => Loc.T("FSK lento (RTTY e simili)", "slow FSK (RTTY and similar)"),
            "fsk_fast" => Loc.T("FSK/GMSK veloce (dati, pacchetti)", "fast FSK/GMSK (data, packets)"),
            "psk" => Loc.T("PSK (es. PSK31)", "PSK (e.g. PSK31)"),
            "multicarrier" => Loc.T("più portanti (OFDM/multitono)", "multi-carrier (OFDM/multi-tone)"),
            _ => key,
        };

        /// <summary>Words to look for in the modulation / name fields of the signal database for each family (see <see cref="SigIdSearch"/>).</summary>
        public static string[] DatabaseWords(string key) => key switch
        {
            "am" => new[] { "AM" },
            "nfm" => new[] { "NFM", "FM" },
            "wfm" => new[] { "WFM", "FM" },
            "ssb" => new[] { "SSB", "USB", "LSB" },
            "carrier" => new[] { "CW", "CARRIER" },
            "morse" => new[] { "CW", "OOK" },
            "beacon" => new[] { "CW", "OOK", "PULSE" },
            "fsk_slow" => new[] { "FSK", "RTTY" },
            "fsk_fast" => new[] { "FSK", "GMSK", "GFSK" },
            "psk" => new[] { "PSK" },
            "multicarrier" => new[] { "OFDM", "COFDM", "QAM", "MFSK" },
            _ => Array.Empty<string>(),
        };
    }

    public sealed record ClassGuess(string Key, double Probability);

    /// <summary>
    /// A small neural network (one hidden layer) that guesses the family of a measured signal from about fifteen numbers: bandwidth, SNR, envelope and
    /// frequency statistics, symbol rate, keying period. It is trained on simulated signals (see <see cref="SignalTraining"/>) and ships as a JSON file inside
    /// the program. It proposes, it never decides: under <see cref="MinConfidence"/> the answer is "don't know".
    /// </summary>
    public sealed class SignalClassifier
    {
        public const double MinConfidence = 0.6;

        private sealed class Model
        {
            public string[] Classes { get; set; } = Array.Empty<string>();
            public double[] Mean { get; set; } = Array.Empty<double>();
            public double[] Std { get; set; } = Array.Empty<double>();
            public double[][] W1 { get; set; } = Array.Empty<double[]>();     // [hidden][input]
            public double[] B1 { get; set; } = Array.Empty<double>();
            public double[][] W2 { get; set; } = Array.Empty<double[]>();     // [class][hidden]
            public double[] B2 { get; set; } = Array.Empty<double>();
            public string Trained { get; set; } = "";
        }

        private readonly Model _m;
        private SignalClassifier(Model m) { _m = m; }
        public string Trained => _m.Trained;

        private static SignalClassifier? _shared;
        private static bool _tried;

        /// <summary>Forget the loaded model so the next use reads the newest one (after a ModelHub download).</summary>
        public static void Reload() { _tried = false; _shared = null; }

        /// <summary>The model shipped with the program, or null when the resource is missing.</summary>
        public static SignalClassifier? Shared
        {
            get
            {
                if (_tried) return _shared;
                _tried = true;
                try
                {
                    // a newer model downloaded through the ModelHub wins over the one built into the program (a broken file falls back to it)
                    if (Neural.ModelHub.OverridePath("sigid", "sigid_model.json") is { } over)
                    {
                        try { _shared = FromJson(File.ReadAllText(over)); return _shared; }
                        catch { /* unreadable: use the built-in model below */ }
                    }
                    var asm = typeof(SignalClassifier).Assembly;
                    var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("sigid_model.json", StringComparison.OrdinalIgnoreCase));
                    if (name == null) return null;
                    using var s = asm.GetManifestResourceStream(name)!;
                    using var r = new StreamReader(s);
                    _shared = FromJson(r.ReadToEnd());
                }
                catch { _shared = null; }
                return _shared;
            }
        }

        public static SignalClassifier FromJson(string json) =>
            new(JsonSerializer.Deserialize<Model>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidDataException("empty model"));

        public const int FeatureCount = 15;

        /// <summary>The numbers the network looks at. Everything is a plain measurement of the signal; nothing here depends on the model.</summary>
        public static double[] Features(SignalMeasurement m)
        {
            var t = m.Traits;
            double L(double v) => Math.Log10(Math.Max(v, 1));
            var bw = Math.Max(m.Bandwidth99Hz, 1);
            return new[]
            {
                L(m.Bandwidth99Hz), L(m.Bandwidth20dBHz), Math.Min(m.SnrDb, 60) / 10, Math.Min(m.Peaks, 8), L(m.ToneSpacingHz), Math.Log10(Math.Max(m.Crest, 1)),
                t?.EnvelopeCv ?? 0, Math.Clamp(t?.Skew ?? 0, -3, 3), Math.Min((t?.FreqSpreadHz ?? 0) / bw, 3), t?.TwoLevel == true ? 1 : 0, t?.MidShare ?? 0,
                L(t?.BaudHz ?? 0), t != null && t.PeriodSec > 0 ? 1 : 0, t?.DutyCycle ?? 1, L((t?.AnyPeriodSec ?? 0) * 1000),
            };
        }

        public double[] Probabilities(double[] features)
        {
            var x = new double[features.Length];
            for (var i = 0; i < x.Length; i++) x[i] = (features[i] - _m.Mean[i]) / (_m.Std[i] > 1e-9 ? _m.Std[i] : 1);
            var h = new double[_m.B1.Length];
            for (var j = 0; j < h.Length; j++) { var a = _m.B1[j]; for (var i = 0; i < x.Length; i++) a += _m.W1[j][i] * x[i]; h[j] = Math.Tanh(a); }
            var o = new double[_m.B2.Length];
            for (var k = 0; k < o.Length; k++) { var a = _m.B2[k]; for (var j = 0; j < h.Length; j++) a += _m.W2[k][j] * h[j]; o[k] = a; }
            var max = o.Max(); var e = o.Select(v => Math.Exp(v - max)).ToArray(); var sum = e.Sum();
            return e.Select(v => v / sum).ToArray();
        }

        /// <summary>The families in order of likelihood; empty when the measurement found no signal.</summary>
        public ClassGuess[] Classify(SignalMeasurement m)
        {
            if (m.Traits == null || m.Bandwidth99Hz <= 0) return Array.Empty<ClassGuess>();
            var p = Probabilities(Features(m));
            return p.Select((v, i) => new ClassGuess(_m.Classes[i], v)).OrderByDescending(g => g.Probability).ToArray();
        }

        /// <summary>One line for the user: the best guess with its confidence, or "not sure".</summary>
        public static string Describe(ClassGuess[] guesses)
        {
            if (guesses.Length == 0) return "";
            var g = guesses[0];
            if (g.Probability < MinConfidence)
                return Loc.T($"Classificatore: non sono sicuro (al massimo {SignalClasses.Name(g.Key)} al {g.Probability:P0}).", $"Classifier: not sure (at best {SignalClasses.Name(g.Key)} at {g.Probability:P0}).");
            var second = guesses.Length > 1 && guesses[1].Probability >= 0.15 ? $", {SignalClasses.Name(guesses[1].Key)} {guesses[1].Probability:P0}" : "";
            return Loc.T($"Classificatore: probabilmente {SignalClasses.Name(g.Key)} ({g.Probability:P0}{second}). Addestrato su segnali simulati.", $"Classifier: probably {SignalClasses.Name(g.Key)} ({g.Probability:P0}{second}). Trained on simulated signals.");
        }

        // ------------------------------------------------------------------ training

        internal static string Train(double[][] x, int[] y, int classes, string[] names, int hidden, int epochs, Random rng, out double trainAccuracy)
        {
            var n = x.Length; var d = x[0].Length;
            var mean = new double[d]; var std = new double[d];
            for (var i = 0; i < d; i++) { mean[i] = x.Average(r => r[i]); std[i] = Math.Sqrt(x.Average(r => (r[i] - mean[i]) * (r[i] - mean[i]))); if (std[i] < 1e-9) std[i] = 1; }
            var xs = x.Select(r => r.Select((v, i) => (v - mean[i]) / std[i]).ToArray()).ToArray();

            double Gauss() => Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
            var w1 = Enumerable.Range(0, hidden).Select(_ => Enumerable.Range(0, d).Select(__ => Gauss() * Math.Sqrt(1.0 / d)).ToArray()).ToArray();
            var b1 = new double[hidden];
            var w2 = Enumerable.Range(0, classes).Select(_ => Enumerable.Range(0, hidden).Select(__ => Gauss() * Math.Sqrt(1.0 / hidden)).ToArray()).ToArray();
            var b2 = new double[classes];

            // Adam on mini-batches
            var mw1 = Zero(w1); var vw1 = Zero(w1); var mb1 = new double[hidden]; var vb1 = new double[hidden];
            var mw2 = Zero(w2); var vw2 = Zero(w2); var mb2 = new double[classes]; var vb2 = new double[classes];
            const double lr = 0.01, b1m = 0.9, b2m = 0.999, eps = 1e-8, l2 = 1e-4; var step = 0;
            var order = Enumerable.Range(0, n).ToArray();
            for (var ep = 0; ep < epochs; ep++)
            {
                for (var i = n - 1; i > 0; i--) { var j = rng.Next(i + 1); (order[i], order[j]) = (order[j], order[i]); }
                for (var s = 0; s < n; s += 32)
                {
                    var cnt = Math.Min(32, n - s);
                    var gw1 = Zero(w1); var gb1 = new double[hidden]; var gw2 = Zero(w2); var gb2 = new double[classes];
                    for (var q = 0; q < cnt; q++)
                    {
                        var xi = xs[order[s + q]]; var yi = y[order[s + q]];
                        var h = new double[hidden];
                        for (var j = 0; j < hidden; j++) { var a = b1[j]; for (var i = 0; i < d; i++) a += w1[j][i] * xi[i]; h[j] = Math.Tanh(a); }
                        var o = new double[classes];
                        for (var k = 0; k < classes; k++) { var a = b2[k]; for (var j = 0; j < hidden; j++) a += w2[k][j] * h[j]; o[k] = a; }
                        var mx = o.Max(); var e = o.Select(v => Math.Exp(v - mx)).ToArray(); var sum = e.Sum();
                        var dO = e.Select(v => v / sum).ToArray(); dO[yi] -= 1;
                        var dH = new double[hidden];
                        for (var k = 0; k < classes; k++) { gb2[k] += dO[k]; for (var j = 0; j < hidden; j++) { gw2[k][j] += dO[k] * h[j]; dH[j] += dO[k] * w2[k][j]; } }
                        for (var j = 0; j < hidden; j++) { var dA = dH[j] * (1 - h[j] * h[j]); gb1[j] += dA; for (var i = 0; i < d; i++) gw1[j][i] += dA * xi[i]; }
                    }
                    step++;
                    var c1 = 1 - Math.Pow(b1m, step); var c2 = 1 - Math.Pow(b2m, step);
                    void Upd(ref double w, ref double m, ref double v, double g)
                    {
                        g = g / cnt + l2 * w; m = b1m * m + (1 - b1m) * g; v = b2m * v + (1 - b2m) * g * g;
                        w -= lr * (m / c1) / (Math.Sqrt(v / c2) + eps);
                    }
                    for (var j = 0; j < hidden; j++) { Upd(ref b1[j], ref mb1[j], ref vb1[j], gb1[j]); for (var i = 0; i < d; i++) Upd(ref w1[j][i], ref mw1[j][i], ref vw1[j][i], gw1[j][i]); }
                    for (var k = 0; k < classes; k++) { Upd(ref b2[k], ref mb2[k], ref vb2[k], gb2[k]); for (var j = 0; j < hidden; j++) Upd(ref w2[k][j], ref mw2[k][j], ref vw2[k][j], gw2[k][j]); }
                }
            }
            var model = new Model { Classes = names, Mean = mean, Std = std, W1 = w1, B1 = b1, W2 = w2, B2 = b2, Trained = DateTime.UtcNow.ToString("yyyy-MM-dd") };
            var clf = new SignalClassifier(model);
            trainAccuracy = Enumerable.Range(0, n).Average(i => Array.IndexOf(clf.Probabilities(x[i]), clf.Probabilities(x[i]).Max()) == y[i] ? 1.0 : 0.0);
            return JsonSerializer.Serialize(model, new JsonSerializerOptions { WriteIndented = false });

            static double[][] Zero(double[][] a) => a.Select(r => new double[r.Length]).ToArray();
        }
    }
}
