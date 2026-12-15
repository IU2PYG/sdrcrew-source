using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>Symbol rate, kind of modulation and keying period read off a band-limited baseband signal. Plain statistics, no model.</summary>
    public sealed record SignalTraits(double BaudHz, string Modulation, string ModulationKey, double PeriodSec, double DutyCycle, double EnvelopeCv = 0, double Skew = 0, double FreqSpreadHz = 0, bool TwoLevel = false, double MidShare = 0, double AnyPeriodSec = 0);

    /// <summary>
    /// Works on the 128 kS/s baseband the <see cref="SignalMeasurer"/> collects: filters it to the occupied band, then looks at the envelope and the
    /// instantaneous frequency. Symbol rate: the line in the spectrum of the smoothed absolute derivative of frequency and envelope (the changes happen
    /// on symbol edges). Modulation: constant-envelope or not, one frequency or two, keyed on/off or not. Period: autocorrelation of the power envelope.
    /// </summary>
    public static class SignalAnalysis
    {
        public const double Rate = 128_000;
        private static readonly double[] StandardBauds = { 45.45, 50, 75, 100, 110, 134.5, 150, 200, 300, 600, 1200, 1800, 2400, 4800, 9600 };

        public static SignalTraits? Analyze(IReadOnlyList<Complex> baseband, double peakOffsetHz, double bandwidthHz)
        {
            var n = 1 << 17;
            if (baseband.Count >= 1 << 18) n = 1 << 18;
            if (baseband.Count < n) return null;

            var spec = new Complex[n];
            for (var i = 0; i < n; i++) spec[i] = baseband[i];
            Fft.Forward(spec);
            var half = Math.Max(bandwidthHz * 0.8, 100);
            var bin = Rate / n;
            for (var k = 0; k < n; k++)
            {
                var f = (k < n / 2 ? k : k - n) * bin;
                if (Math.Abs(f - peakOffsetHz) > half) spec[k] = 0;
            }
            // inverse FFT through the conjugate; the carrier is moved to 0 Hz at the same time
            var shift = (int)Math.Round(peakOffsetHz / bin);
            var sh = new Complex[n];
            for (var k = 0; k < n; k++) sh[((k - shift) % n + n) % n] = spec[k];
            for (var k = 0; k < n; k++) sh[k] = Complex.Conjugate(sh[k]);
            Fft.Forward(sh);
            for (var k = 0; k < n; k++) sh[k] = Complex.Conjugate(sh[k]) / n;

            // envelope and instantaneous frequency (Hz), decimated by 4 to 32 kS/s with a box average
            const int D = 4; var m = n / D;
            var env = new double[m]; var frq = new double[m];
            for (var i = 0; i < m; i++)
            {
                double e = 0, fr = 0;
                for (var j = 0; j < D; j++)
                {
                    var s = sh[i * D + j]; e += s.Magnitude;
                    if (i * D + j > 0) fr += Math.Atan2((s * Complex.Conjugate(sh[i * D + j - 1])).Imaginary, (s * Complex.Conjugate(sh[i * D + j - 1])).Real);
                }
                env[i] = e / D; frq[i] = fr / D * Rate / (2 * Math.PI);
            }

            var meanEnv = env.Average();
            if (meanEnv < 1e-9) return null;
            var cv = Math.Sqrt(env.Select(v => (v - meanEnv) * (v - meanEnv)).Average()) / meanEnv;
            var skew = env.Select(v => Math.Pow((v - meanEnv) / (cv * meanEnv + 1e-12), 3)).Average();
            // frequency spread of the samples where the envelope is strong (the weak ones are noise)
            var strong = Enumerable.Range(0, m).Where(i => env[i] > meanEnv * 0.5).Select(i => frq[i]).ToArray();
            var fMean = strong.Length > 0 ? strong.Average() : 0;
            var fStd = strong.Length > 1 ? Math.Sqrt(strong.Select(v => (v - fMean) * (v - fMean)).Average()) : 0;
            // two frequency clusters: share of strong samples above / below the mean, and distance between their means
            var hi = strong.Where(v => v > fMean).ToArray(); var lo = strong.Where(v => v <= fMean).ToArray();
            var twoLevel = hi.Length > strong.Length * 0.2 && lo.Length > strong.Length * 0.2 && hi.Length > 0 && lo.Length > 0 && (hi.Average() - lo.Average()) > 3 * Math.Max(Math.Max(Spread(hi), Spread(lo)), 1);
            // on/off keying: the envelope sits in two clusters, near zero and near its maximum
            var sortedEnv = env.OrderBy(v => v).ToArray();
            var low = sortedEnv[(int)(m * 0.1)]; var high = sortedEnv[(int)(m * 0.9)];
            var mid = env.Count(v => v > high * 0.35 && v < high * 0.65) / (double)m;
            var keyed = high > 0 && low < high * 0.25 && mid < 0.15;
            var duty = keyed ? env.Count(v => v > (low + high) / 2) / (double)m : 1;

            string mod, key;
            if (keyed) { mod = Loc.T("on/off (CW, OOK o impulsi)", "on/off keying (CW, OOK or pulses)"); key = "ook"; }
            else if (cv < 0.5 && twoLevel) { mod = Loc.T("FSK a due frequenze", "two-frequency FSK"); key = "fsk"; }
            else if (cv < 0.3 && fStd > Math.Max(bandwidthHz * 0.1, 50)) { mod = Loc.T("inviluppo costante con frequenza che varia (FM/GMSK/FSK multilivello)", "constant envelope with varying frequency (FM/GMSK/multilevel FSK)"); key = "fm"; }
            else if (cv < 0.3) { mod = Loc.T("portante fissa (nessuna modulazione evidente)", "steady carrier (no visible modulation)"); key = "carrier"; }
            else if (cv > 0.4 && cv < 0.7 && bandwidthHz > 1500 && skew > 0.4) { mod = Loc.T("inviluppo tipo rumore (OFDM o banda larga multiportante)", "noise-like envelope (OFDM or wideband multicarrier)"); key = "ofdm"; }
            else { mod = Loc.T("inviluppo variabile (AM, SSB o PSK)", "varying envelope (AM, SSB or PSK)"); key = "am"; }

            var (period, _) = EstimatePeriod(env);
            // a keyed carrier that repeats regularly (beacon, radar) has lines everywhere in the spectrum of its edges: no symbol rate then
            var baud = key == "carrier" || (keyed && period > 0) ? 0 : EstimateBaud(env, frq, keyed);
            return new SignalTraits(baud, mod, key, keyed ? period : 0, duty, cv, skew, fStd, twoLevel, mid, period);
        }

        private static double Spread(double[] v) => v.Length < 2 ? 0 : Math.Sqrt(v.Select(x => x - v.Average()).Select(x => x * x).Average());

        /// <summary>Symbol rate in Hz, 0 when no line stands out. Snapped to the nearest standard rate within 4 %.</summary>
        private static double EstimateBaud(double[] env, double[] frq, bool keyed)
        {
            const double R = Rate / 4;
            var m = env.Length;
            // changes happen on symbol edges: absolute derivative of a lightly smoothed frequency (or envelope when keyed)
            var series = keyed ? env : frq;
            var sm = new double[m];
            const int W = 8;
            double acc = 0;
            for (var i = 0; i < m; i++) { acc += series[i]; if (i >= W) acc -= series[i - W]; sm[i] = acc / Math.Min(i + 1, W); }
            var d = new double[m];
            for (var i = 1; i < m; i++) d[i] = Math.Abs(sm[i] - sm[i - 1]);
            var mean = d.Average();
            var nfft = 1; while (nfft * 2 <= m) nfft <<= 1;      // largest power of two that fits
            var buf = new Complex[nfft];
            for (var i = 0; i < nfft; i++) buf[i] = (d[i] - mean) * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (nfft - 1)));
            Fft.Forward(buf);
            var df = R / nfft;
            int kLo = (int)(20 / df), kHi = (int)(Math.Min(9800, R / 2 - 100) / df);
            var p = new double[kHi - kLo];
            for (var k = kLo; k < kHi; k++) p[k - kLo] = buf[k].Real * buf[k].Real + buf[k].Imaginary * buf[k].Imaginary;
            // whiten: divide each bin by the median of its neighbourhood, so the slope of coloured noise does not look like a line
            var w = new double[p.Length];
            for (var i = 0; i < p.Length; i++)
            {
                var seg = new double[Math.Min(p.Length - 1, i + 50) - Math.Max(0, i - 50) + 1];
                Array.Copy(p, Math.Max(0, i - 50), seg, 0, seg.Length);
                Array.Sort(seg);
                w[i] = p[i] / Math.Max(seg[seg.Length / 2], 1e-30);
            }
            // a symbol clock shows up as a line at its rate and at the multiples: add up the first four
            double Line(double f)
            {
                double sum = 0;
                for (var h = 1; h <= 4; h++)
                {
                    var k = (int)Math.Round(f * h / df) - kLo;
                    if (k < 1 || k >= w.Length - 1) { sum += 1.4; continue; }
                    sum += Math.Max(w[k - 1], Math.Max(w[k], w[k + 1]));
                }
                return sum;
            }
            double bestF = 0, bestS = 0;
            for (var i = 1; i < (int)((3000 - 20) / df); i++)
            {
                var f = (kLo + i) * df; var sc = Line(f);
                if (sc > bestS) { bestS = sc; bestF = f; }
            }
            if (Environment.GetEnvironmentVariable("SDRCREW_SIGID_DEBUG") == "1") Console.Error.WriteLine($"[baud] best {bestF:0.0} Hz score {bestS:0}");
            if (bestS < 40) return 0;
            var f0 = bestF;
            // the first line can be the 2nd harmonic of the real clock when the fundamental is a little weaker: look at half the frequency
            var kh = (int)Math.Round(f0 / 2 / df) - kLo;
            var kf = (int)Math.Round(f0 / df) - kLo;
            var mainLine = kf >= 1 && kf < w.Length - 1 ? Math.Max(w[kf - 1], Math.Max(w[kf], w[kf + 1])) : 0;
            if (f0 / 2 >= 20 && kh >= 1 && kh < w.Length - 1 && Math.Max(w[kh - 1], Math.Max(w[kh], w[kh + 1])) >= Math.Max(8, 0.3 * mainLine)) f0 /= 2;
            foreach (var s in StandardBauds) if (Math.Abs(f0 - s) / s < 0.04) return s;
            return Math.Round(f0, 1);
        }

        private static (double Period, double Strength) EstimatePeriod(double[] env)
        {
            // power envelope at 500 S/s over about 2 s
            const int D = 64; var m = env.Length / D;
            if (m < 200) return (0, 0);
            var e = new double[m];
            for (var i = 0; i < m; i++) { double s = 0; for (var j = 0; j < D; j++) s += env[i * D + j] * env[i * D + j]; e[i] = s / D; }
            var mean = e.Average();
            for (var i = 0; i < m; i++) e[i] -= mean;
            var r0 = e.Sum(v => v * v);
            if (r0 <= 0) return (0, 0);
            double bestR = 0; var bestLag = 0;
            for (var lag = 10; lag < m / 2; lag++)
            {
                double r = 0; for (var i = 0; i + lag < m; i++) r += e[i] * e[i + lag];
                r /= r0 * (m - lag) / m;
                if (r > bestR) { bestR = r; bestLag = lag; }
            }
            return bestR > 0.5 ? (bestLag * D / (Rate / 4), bestR) : (0, 0);
        }
    }
}
