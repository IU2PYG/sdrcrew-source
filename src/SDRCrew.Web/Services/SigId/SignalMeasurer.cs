using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>Byte = (dB over the median bin + BelowMedianDb) * 255 / RangeDb, so the noise floor sits at BelowMedianDb/RangeDb of the scale.</summary>
    public sealed record SpectrogramSummary(int Rows, int Cols, double SpanHz, double RangeDb, double BelowMedianDb, byte[] Data);

    /// <summary>What was measured on the signal around the tuned frequency.</summary>
    public sealed record SignalMeasurement(double SnrDb, double PeakOffsetHz, double Bandwidth99Hz, double Bandwidth20dBHz, int Peaks, double ToneSpacingHz, string Shape, SignalTraits? Traits = null, double Crest = 0)
    {
        public string Describe()
        {
            string Hz(double v) => v >= 1000 ? (v / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " kHz" : v.ToString("0", CultureInfo.InvariantCulture) + " Hz";
            var text = Loc.T($"Misurato: SNR {SnrDb:0} dB, banda occupata {Hz(Bandwidth99Hz)} (a −20 dB {Hz(Bandwidth20dBHz)}), forma: {Shape}.",
                             $"Measured: SNR {SnrDb:0} dB, occupied bandwidth {Hz(Bandwidth99Hz)} ({Hz(Bandwidth20dBHz)} at −20 dB), shape: {Shape}.");
            if (Traits != null)
            {
                text += " " + Loc.T("Modulazione probabile: ", "Likely modulation: ") + Traits.Modulation + ".";
                if (Traits.BaudHz > 0) text += " " + Loc.T($"Velocità dei simboli ≈ {Traits.BaudHz.ToString("0.#", CultureInfo.InvariantCulture)} baud.", $"Symbol rate ≈ {Traits.BaudHz.ToString("0.#", CultureInfo.InvariantCulture)} baud.");
                if (SignalClassifier.Shared is { } clf) text += " " + SignalClassifier.Describe(clf.Classify(this));
                if (Traits.PeriodSec > 0) text += " " + Loc.T($"Si ripete ogni {Traits.PeriodSec.ToString("0.00", CultureInfo.InvariantCulture)} s (acceso {Traits.DutyCycle:P0}).", $"Repeats every {Traits.PeriodSec.ToString("0.00", CultureInfo.InvariantCulture)} s (on {Traits.DutyCycle:P0}).");
            }
            return text;
        }
    }

    /// <summary>
    /// Measures the signal at a given offset from the centre of the raw IQ stream (unsigned 8-bit, 2.048 MS/s): mixes it to zero, decimates to 128 kS/s,
    /// averages a 16384-point spectrum (7.8 Hz bins) and reads off bandwidth and shape. Plain signal processing, no model: it narrows the search in the
    /// signal database, it does not decide what the signal is.
    /// </summary>
    public sealed class SignalMeasurer
    {
        private const int Decim = 16, Fft = 16384, Hop = Fft / 2;
        private const double InRate = 2_048_000, Rate = InRate / Decim, BinHz = Rate / Fft;
        private readonly double _step;
        private double _phase;
        private readonly List<Complex> _out = new();
        // two cascaded boxcar stages (CIC-2): sums over Decim samples, each output feeds the next
        private Complex _acc1; private int _n1;
        private Complex _acc2; private int _n2;
        private Complex _prev; private bool _hasPrev;

        public double SecondsCollected => _out.Count / Rate;

        public SignalMeasurer(double offsetHz) { _step = -2 * Math.PI * offsetHz / InRate; }

        public void Add(byte[] iq, int samples)
        {
            // the dongle's own DC offset would sit exactly on the centre frequency: take each block's mean out first
            double mi = 0, mq = 0;
            for (var i = 0; i < samples; i++) { mi += iq[i * 2]; mq += iq[i * 2 + 1]; }
            mi /= samples; mq /= samples;
            for (var i = 0; i < samples; i++)
            {
                var re = (iq[i * 2] - mi) / 127.5; var im = (iq[i * 2 + 1] - mq) / 127.5;
                var rot = new Complex(Math.Cos(_phase), Math.Sin(_phase)); _phase += _step;
                if (_phase < -Math.PI) _phase += 2 * Math.PI;
                _acc1 += new Complex(re, im) * rot;
                if (++_n1 < Decim) continue;
                // stage 1 gives one sample per Decim inputs at 128 kS/s; stage 2 smooths those with a moving average of 2 (zeros of the images)
                var s1 = _acc1 / Decim; _acc1 = 0; _n1 = 0;
                _out.Add(_hasPrev ? (_prev + s1) / 2 : s1); _prev = s1; _hasPrev = true;
            }
        }

        /// <summary>Feeds samples that are already at 128 kS/s and centred on the signal (simulation and training).</summary>
        internal void AddBaseband(Complex[] x) => _out.AddRange(x);

        /// <summary>A coarse picture of the signal: power per time row and frequency column, quantised to bytes. Rows are about 0.1 s and columns 250 Hz
        /// wide, over ±16 kHz around the tuned frequency: enough to compare shapes, far too coarse to rebuild any sound. null when too little was collected.</summary>
        public SpectrogramSummary? Summary()
        {
            const int n = 1024, rows = 48, cols = 128, rangeDb = 70, aboveMedianDb = 60;
            var blocks = _out.Count / n;
            if (blocks < rows) return null;
            var per = blocks / rows;
            var win = new double[n]; for (var i = 0; i < n; i++) win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
            var db = new double[rows * cols];
            var buf = new Complex[n]; var acc = new double[n];
            for (var r = 0; r < rows; r++)
            {
                Array.Clear(acc);
                for (var b = 0; b < per; b++)
                {
                    var start = (r * per + b) * n;
                    for (var i = 0; i < n; i++) buf[i] = _out[start + i] * win[i];
                    SDRCrew.Web.Services.Fft.Forward(buf);
                    for (var i = 0; i < n; i++) acc[i] += buf[i].Real * buf[i].Real + buf[i].Imaginary * buf[i].Imaginary;
                }
                // fftshift, keep the 256 bins around the centre (±16 kHz at 125 Hz per bin), add them in pairs
                for (var c = 0; c < cols; c++)
                {
                    double p = 0;
                    for (var k = 0; k < 2; k++) p += acc[(n / 2 - 128 + c * 2 + k + n / 2) % n];
                    db[r * cols + c] = 10 * Math.Log10(Math.Max(p / (2 * per), 1e-18));
                }
            }
            var sorted = db.OrderBy(x => x).ToArray(); var median = sorted[sorted.Length / 2];
            var data = new byte[rows * cols];
            for (var i = 0; i < data.Length; i++) data[i] = (byte)Math.Clamp(Math.Round((db[i] - median + (rangeDb - aboveMedianDb)) * 255.0 / rangeDb), 0, 255);
            return new SpectrogramSummary(rows, cols, 32_000, rangeDb, rangeDb - aboveMedianDb, data);
        }

        /// <summary>null until about a second of signal was collected.</summary>
        public SignalMeasurement? Result()
        {
            if (_out.Count < Fft * 3) return null;
            var psd = new double[Fft]; var segs = 0;
            var win = new double[Fft]; for (var i = 0; i < Fft; i++) win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Fft - 1));
            var buf = new Complex[Fft];
            for (var start = 0; start + Fft <= _out.Count; start += Hop)
            {
                for (var i = 0; i < Fft; i++) buf[i] = _out[start + i] * win[i];
                SDRCrew.Web.Services.Fft.Forward(buf);
                for (var i = 0; i < Fft; i++) psd[i] += buf[i].Real * buf[i].Real + buf[i].Imaginary * buf[i].Imaginary;
                segs++;
            }
            // fftshift: index 0 = -Rate/2
            var p = new double[Fft];
            for (var i = 0; i < Fft; i++) p[(i + Fft / 2) % Fft] = psd[i] / segs;
            // smooth over 5 bins (~40 Hz)
            var sm = new double[Fft];
            for (var i = 0; i < Fft; i++) { double a = 0; var c = 0; for (var k = -2; k <= 2; k++) { var j = i + k; if (j >= 0 && j < Fft) { a += p[j]; c++; } } sm[i] = a / c; }

            var centre = Fft / 2;
            var floorSet = sm.Skip(centre - (int)(60_000 / BinHz)).Take((int)(120_000 / BinHz)).OrderBy(x => x).ToArray();
            var floor = Math.Max(floorSet[(int)(floorSet.Length * 0.30)], 1e-18);

            var searchHalf = (int)(10_000 / BinHz);
            var pk = centre; for (var i = centre - searchHalf; i <= centre + searchHalf; i++) if (sm[i] > sm[pk]) pk = i;
            var peak = sm[pk];
            var snr = 10 * Math.Log10(Math.Max(peak / floor, 1e-3));
            if (snr < 10) return new SignalMeasurement(snr, (pk - centre) * BinHz, 0, 0, 0, 0, Loc.T("nessun segnale distinguibile dal rumore", "no signal distinguishable from the noise"));

            // contiguous region above 3 dB over the floor, allowing short gaps (150 Hz)
            var thr = floor * 2; var gap = (int)(150 / BinHz);
            int lo = pk, hi = pk;
            for (int i = pk, miss = 0; i > 0 && miss <= gap; i--) { if (sm[i] > thr) { lo = i; miss = 0; } else miss++; }
            for (int i = pk, miss = 0; i < Fft - 1 && miss <= gap; i++) { if (sm[i] > thr) { hi = i; miss = 0; } else miss++; }

            // occupied bandwidth: the middle 99 % of the power above the floor inside the region
            double total = 0; for (var i = lo; i <= hi; i++) total += Math.Max(p[i] - floor, 0);
            double acc = 0; int a99 = lo, b99 = hi;
            for (var i = lo; i <= hi; i++) { acc += Math.Max(p[i] - floor, 0); if (acc >= total * 0.005) { a99 = i; break; } }
            acc = 0; for (var i = hi; i >= lo; i--) { acc += Math.Max(p[i] - floor, 0); if (acc >= total * 0.005) { b99 = i; break; } }
            var bw99 = Math.Max(b99 - a99 + 1, 1) * BinHz;

            // width at -20 dB below the peak (never narrower than the region test allows)
            var t20 = Math.Max(peak / 100, thr);
            int l20 = pk, h20 = pk; while (l20 > lo && sm[l20 - 1] > t20) l20--; while (h20 < hi && sm[h20 + 1] > t20) h20++;
            var bw20 = (h20 - l20 + 1) * BinHz;

            // peaks within 10 dB of the maximum, at least 60 Hz apart
            var minSep = (int)(60 / BinHz); var peaks = new List<int>();
            for (var i = lo + 1; i < hi; i++)
                if (sm[i] >= peak / 10 && sm[i] >= sm[i - 1] && sm[i] > sm[i + 1] && !peaks.Any(q => Math.Abs(q - i) < minSep)) peaks.Add(i);
            peaks = peaks.OrderByDescending(i => sm[i]).Take(8).OrderBy(i => i).ToList();
            var spacing = peaks.Count >= 2 ? (peaks[^1] - peaks[0]) * BinHz / (peaks.Count - 1) : 0;
            var mean = Enumerable.Range(lo, hi - lo + 1).Average(i => sm[i]); var crest = peak / mean;

            string shape;
            if (bw99 < 300) shape = Loc.T("portante stretta (CW, tono o beacon)", "narrow carrier (CW, tone or beacon)");
            else if (peaks.Count == 2 && spacing >= 60) shape = Loc.T($"due toni a {spacing:0} Hz (tipo FSK/RTTY)", $"two tones {spacing:0} Hz apart (FSK/RTTY-like)");
            else if (peaks.Count >= 4 && crest < 4) shape = Loc.T("più portanti regolari (multitono/OFDM)", "several regular carriers (multi-tone/OFDM)");
            else if (bw99 > 3000 && crest < 2.5) shape = Loc.T("banda larga piatta (dati digitali a banda larga)", "flat wide band (wideband digital data)");
            else if (bw99 <= 4000) shape = Loc.T("banda singola stretta (voce SSB/AM o dati lenti)", "single narrow band (SSB/AM voice or slow data)");
            else shape = Loc.T("banda larga con picco (FM o dati)", "wide band with a peak (FM or data)");

            SignalTraits? traits = null;
            try { traits = SignalAnalysis.Analyze(_out, (pk - centre) * BinHz, Math.Max(bw99, 100)); } catch { /* the extra traits are optional */ }
            return new SignalMeasurement(snr, (pk - centre) * BinHz, bw99, bw20, peaks.Count, spacing, shape, traits, crest);
        }
    }
}
