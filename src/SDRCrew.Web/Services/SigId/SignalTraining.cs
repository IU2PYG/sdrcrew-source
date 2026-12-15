using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>
    /// Makes simulated signals of each family (random parameters, noise, offsets), measures them like a real signal and trains the classifier:
    /// `SDRCrew.Web.exe --sigid-train model.json [perClass]`. The simulation works directly at the 128 kS/s the measurer uses.
    /// </summary>
    public static class SignalTraining
    {
        private const double Fs = SignalAnalysis.Rate;
        private const int Samples = 330_000;           // 2.6 s

        private static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

        /// <summary>Low-pass filtered noise (a stand-in for speech), roughly <paramref name="cutoffHz"/> wide, unit variance, with a syllable-like slow envelope.</summary>
        private static double[] Speechlike(Random r, int n, double lowHz, double highHz)
        {
            var x = new double[n];
            double a1 = 0, a2 = 0, b1 = 0, b2 = 0;
            var ahi = Math.Exp(-2 * Math.PI * highHz / Fs); var alo = Math.Exp(-2 * Math.PI * lowHz / Fs);
            for (var i = 0; i < n; i++)
            {
                var g = Gauss(r);
                a1 = ahi * a1 + (1 - ahi) * g; a2 = ahi * a2 + (1 - ahi) * a1;          // low-pass at the top of the voice band
                b1 = alo * b1 + (1 - alo) * a2; b2 = alo * b2 + (1 - alo) * b1;
                x[i] = a2 - b2;                                                          // minus a low-passed copy: a band-pass
            }
            var sd = Math.Sqrt(x.Average(v => v * v)) + 1e-12;
            // syllables: slow random gain 3-8 Hz, between 0.1 and 1
            var env = new double[n]; double e = 0.5, tgt = 0.5; var next = 0;
            for (var i = 0; i < n; i++)
            {
                if (i >= next) { tgt = r.NextDouble() < 0.25 ? 0.05 : 0.3 + 0.7 * r.NextDouble(); next = i + (int)(Fs / (3 + 5 * r.NextDouble())); }
                e += 0.002 * (tgt - e) + 0.01 * (tgt - e);
                env[i] = e;
            }
            for (var i = 0; i < n; i++) x[i] = x[i] / sd * env[i] * 1.4;
            return x;
        }

        private static Complex[] Synth(string key, Random r, out double snrDb)
        {
            var n = Samples; var s = new Complex[n];
            snrDb = 14 + 28 * r.NextDouble();
            var offset = (r.NextDouble() - 0.5) * 5000;          // the user tunes close, not exactly
            var amp = 1.0; double ph = 0;
            void Put(int i, double a, double dphi) { ph += dphi; s[i] = new Complex(a * Math.Cos(ph), a * Math.Sin(ph)); }
            var w0 = 2 * Math.PI * offset / Fs;

            switch (key)
            {
                case "am":
                {
                    var v = Speechlike(r, n, 250, 2500 + 800 * r.NextDouble()); var depth = 0.3 + 0.6 * r.NextDouble();
                    for (var i = 0; i < n; i++) Put(i, amp * Math.Max(1 + depth * Math.Clamp(v[i], -1.1, 1.1), 0), w0);
                    break;
                }
                case "nfm":
                {
                    var v = Speechlike(r, n, 250, 2500 + 800 * r.NextDouble()); var dev = 1500 + 3500 * r.NextDouble();
                    for (var i = 0; i < n; i++) Put(i, amp, w0 + 2 * Math.PI * dev * Math.Clamp(v[i], -2, 2) / Fs);
                    break;
                }
                case "wfm":
                {
                    var v = Speechlike(r, n, 50, 12000 + 3000 * r.NextDouble()); var dev = 30000 + 40000 * r.NextDouble();
                    for (var i = 0; i < n; i++) Put(i, amp, w0 + 2 * Math.PI * dev * Math.Clamp(v[i], -1.5, 1.5) / Fs);
                    break;
                }
                case "ssb":
                {
                    // one sideband of speech: complex noise low-passed around +/-1.4 kHz (the voice band on one side of the carrier), with syllable-like gain
                    var sign = r.Next(2) == 0 ? 1 : -1; var width = 2000 + 600 * r.NextDouble();
                    var k = 1 - Math.Exp(-2 * Math.PI * width / 2 / Fs);
                    var env = Speechlike(r, n, 1, 8);                      // only used for its slow syllable envelope
                    double fr = 0, fi = 0, gr = 0, gi = 0, hr = 0, hi = 0;
                    for (var i = 0; i < n; i++)
                    {
                        fr += k * (Gauss(r) - fr); fi += k * (Gauss(r) - fi);
                        gr += k * (fr - gr); gi += k * (fi - gi);
                        hr += k * (gr - hr); hi += k * (gi - hi);
                        var g = Math.Min(Math.Abs(env[i]) * 2.5 + 0.05, 1.5);
                        s[i] = new Complex(hr, hi) * g * Complex.FromPolarCoordinates(1, 2 * Math.PI * (offset + sign * (200 + width / 2)) * i / Fs);
                    }
                    var sd = Math.Sqrt(s.Average(c => c.Real * c.Real + c.Imaginary * c.Imaginary)) + 1e-12;
                    for (var i = 0; i < n; i++) s[i] = s[i] / sd;
                    break;
                }
                case "carrier":
                    for (var i = 0; i < n; i++) Put(i, amp, w0 + 2 * Math.PI * 0.3 * Gauss(r) / Fs);
                    break;
                case "morse":
                {
                    var unit = (int)(Fs * (0.04 + 0.08 * r.NextDouble())); var i = 0; var on = false;
                    while (i < n)
                    {
                        var len = unit * (on ? (r.NextDouble() < 0.4 ? 3 : 1) : (r.NextDouble() < 0.2 ? 3 : 1));
                        for (var j = 0; j < len && i < n; j++, i++) Put(i, on ? amp : 0, w0);
                        on = !on;
                    }
                    break;
                }
                case "beacon":
                {
                    var period = (int)(Fs * (0.25 + 0.9 * r.NextDouble())); var duty = 0.2 + 0.6 * r.NextDouble();
                    for (var i = 0; i < n; i++) Put(i, i % period < period * duty ? amp : 0, w0);
                    break;
                }
                case "fsk_slow":
                {
                    var baud = new[] { 45.45, 50, 75, 100, 110, 150, 200 }[r.Next(7)]; var shift = new[] { 85.0, 170, 200, 425, 450, 850 }[r.Next(6)];
                    var sym = (int)(Fs / baud); var bit = false;
                    for (var i = 0; i < n; i++) { if (i % sym == 0) bit = r.Next(2) == 1; Put(i, amp, w0 + 2 * Math.PI * (bit ? shift / 2 : -shift / 2) / Fs); }
                    break;
                }
                case "fsk_fast":
                {
                    var baud = new[] { 1200.0, 2400, 4800, 9600 }[r.Next(4)]; var dev = baud * (0.35 + 0.25 * r.NextDouble());
                    var sym = Fs / baud; double level = 0, cur = 0; var lp = 1 - Math.Exp(-2 * Math.PI * baud * 0.75 / Fs);   // gaussian-ish filtering of the data
                    var four = r.Next(3) == 0;
                    for (var i = 0; i < n; i++)
                    {
                        if (i % (int)sym == 0) level = four ? new[] { -3.0, -1, 1, 3 }[r.Next(4)] / 3 : (r.Next(2) == 1 ? 1 : -1);
                        cur += lp * (level - cur);
                        Put(i, amp, w0 + 2 * Math.PI * dev * cur / Fs);
                    }
                    break;
                }
                case "psk":
                {
                    var baud = new[] { 31.25, 62.5, 125 }[r.Next(3)]; var sym = Fs / baud; var level = 1.0; var prev = 1.0;
                    var next = 0.0;
                    for (var i = 0; i < n; i++)
                    {
                        if (i >= next) { next += sym; prev = level; level = r.Next(2) == 1 ? level : -level; }
                        var t = 1 - (next - i) / sym;               // position inside the symbol, 0..1
                        var shape = prev + (level - prev) * (0.5 - 0.5 * Math.Cos(Math.PI * Math.Clamp(t * 1.0, 0, 1)));  // raised-cosine transition between the two phases
                        Put(i, amp * shape, w0);
                    }
                    break;
                }
                case "multicarrier":
                {
                    var carriers = 12 + r.Next(50); var spacing = new[] { 50.0, 100, 150, 250, 500, 1000 }[r.Next(6)];
                    var sym = (int)(Fs / spacing * 1.25); var phases = new double[carriers];
                    for (var i = 0; i < n; i++)
                    {
                        if (i % sym == 0) for (var c = 0; c < carriers; c++) phases[c] = r.Next(4) * Math.PI / 2 + Math.PI / 4;
                        var re = 0.0; var im = 0.0;
                        for (var c = 0; c < carriers; c++) { var a = 2 * Math.PI * (c - carriers / 2) * spacing * i / Fs + phases[c]; re += Math.Cos(a); im += Math.Sin(a); }
                        s[i] = new Complex(re, im) / Math.Sqrt(carriers) * Complex.FromPolarCoordinates(1, w0 * i);
                    }
                    break;
                }
                default: throw new ArgumentException(key);
            }

            // noise: set the signal power (over the samples where it is on) against white noise in the 128 kHz span, then express SNR in a 100 Hz bandwidth
            var sigPow = s.Where(c => c != Complex.Zero).Select(c => c.Real * c.Real + c.Imaginary * c.Imaginary).DefaultIfEmpty(1).Average();
            var bwFactor = Fs / 100;                                    // the noise in 100 Hz is 1/1280 of the total
            var noiseSd = Math.Sqrt(sigPow / (Math.Pow(10, snrDb / 10) * bwFactor) / 2);
            for (var i = 0; i < n; i++) s[i] += new Complex(Gauss(r), Gauss(r)) * noiseSd;
            return s;
        }

        /// <summary>The measurement of one simulated signal of the family, or null if the measurer saw nothing (a rare weak case).</summary>
        public static SignalMeasurement? MeasureSimulated(string key, int seed)
        {
            var r = new Random(seed);
            var x = Synth(key, r, out _);
            var m = new SignalMeasurer(0);
            m.AddBaseband(x);
            return m.Result();
        }

        public static string Run(string outFile, int perClass)
        {
            var keys = SignalClasses.Keys;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var data = new List<(double[] f, int y, bool test)>();
            var lockObj = new object(); var skipped = 0;
            Parallel.For(0, keys.Length * perClass, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, idx =>
            {
                var cls = idx % keys.Length; var k = idx / keys.Length;
                var m = MeasureSimulated(keys[cls], 1000 + idx * 7 + cls);
                if (m?.Traits == null || m.Bandwidth99Hz <= 0) { lock (lockObj) skipped++; return; }
                lock (lockObj) data.Add((SignalClassifier.Features(m), cls, k >= perClass * 0.75));
            });
            var train = data.Where(d => !d.test).ToArray(); var test = data.Where(d => d.test).ToArray();
            var json = SignalClassifier.Train(train.Select(d => d.f).ToArray(), train.Select(d => d.y).ToArray(), keys.Length, keys, 24, 400, new Random(5), out var trainAcc);
            var clf = SignalClassifier.FromJson(json);
            File.WriteAllText(outFile, json, new UTF8Encoding(false));

            var sb = new StringBuilder();
            sb.AppendLine($"{data.Count} simulated signals ({skipped} not measurable), {train.Length} for training, {test.Length} held out, {sw.Elapsed.TotalSeconds:0} s");
            sb.AppendLine($"training accuracy {trainAcc:P1}");
            sb.AppendLine(Confusion(clf, test, keys));
            return sb.ToString();
        }

        public static string Confusion(SignalClassifier clf, (double[] f, int y, bool test)[] test, string[] keys)
        {
            var sb = new StringBuilder();
            var m = new int[keys.Length, keys.Length]; var sure = 0; var sureOk = 0; var ok = 0;
            foreach (var t in test)
            {
                var p = clf.Probabilities(t.f); var best = Array.IndexOf(p, p.Max());
                m[t.y, best]++; if (best == t.y) ok++;
                if (p[best] >= SignalClassifier.MinConfidence) { sure++; if (best == t.y) sureOk++; }
            }
            sb.AppendLine($"held-out accuracy {ok / (double)Math.Max(test.Length, 1):P1}; with confidence ≥ {SignalClassifier.MinConfidence:P0}: {sure} of {test.Length} answered, {sureOk / (double)Math.Max(sure, 1):P1} right");
            sb.Append("true \\ guess".PadRight(14)); foreach (var k in keys) sb.Append(k[..Math.Min(5, k.Length)].PadLeft(6)); sb.AppendLine();
            for (var i = 0; i < keys.Length; i++)
            {
                sb.Append(keys[i].PadRight(14));
                for (var j = 0; j < keys.Length; j++) sb.Append(m[i, j].ToString().PadLeft(6));
                sb.AppendLine();
            }
            return sb.ToString();
        }
    }
}
