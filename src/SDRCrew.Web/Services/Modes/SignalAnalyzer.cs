using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Signal analyser for the modes nobody decodes for free (STANAG 4285, MIL-STD-188-110, PACTOR 2/3, CLOVER, Coquelet, CIS...): every four
    /// seconds it measures what can be measured from the audio alone - the occupied bandwidth and centre, the tone lines, and the symbol rate
    /// (a line at the baud rate shows up in the spectrum of the signal's envelope for PSK/QAM, and in that of the frequency jumps for FSK) -
    /// and lists the modes that fit those numbers. It does not decode anything: the answer is a hint at what is on the air, not a certainty.
    /// </summary>
    public sealed class SignalAnalyzer : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const int N = 32768;                  // 4.096 s
        private const int SpecN = 4096;               // 1.95 Hz bins for the averaged spectrum

        private readonly short[] _buf = new short[N];
        private int _fill;

        public event Action<string>? Text;
        public event Action<string>? Info;

        public SignalAnalyzer()
        {
            Info?.Invoke(Loc.T("Analisi del segnale: ogni 4 secondi misura banda, toni e velocità di simbolo", "Signal analysis: every 4 seconds it measures bandwidth, tones and symbol rate"));
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            while (pcm.Length > 0)
            {
                var n = Math.Min(pcm.Length, N - _fill);
                pcm[..n].CopyTo(_buf.AsSpan(_fill));
                _fill += n; pcm = pcm[n..];
                if (_fill < N) continue;
                _fill = 0;
                try { Analyse((short[])_buf.Clone()); } catch { /* an odd block must not stop the analysis */ }
            }
        }

        public void Dispose() { }

        private void Analyse(short[] x)
        {
            // ---- averaged power spectrum
            var win = ModeDsp.Hann(SpecN);
            var power = new double[SpecN / 2];
            var re = new double[SpecN]; var im = new double[SpecN];
            var blocks = 0;
            for (var s = 0; s + SpecN <= N; s += SpecN / 2)
            {
                for (var i = 0; i < SpecN; i++) { re[i] = x[s + i] * win[i]; im[i] = 0; }
                ModeDsp.Fft(re, im);
                for (var k = 0; k < SpecN / 2; k++) power[k] += re[k] * re[k] + im[k] * im[k];
                blocks++;
            }
            for (var k = 0; k < power.Length; k++) power[k] /= blocks;
            var binHz = (double)Fs / SpecN;
            var lo = (int)(150 / binHz); var hi = (int)(3800 / binHz);
            // noise floor: a low quantile of the band (a wide signal fills most of it, so the median would be the signal itself)
            var sorted = new double[hi - lo]; Array.Copy(power, lo, sorted, 0, sorted.Length); Array.Sort(sorted);
            var floor = sorted[(int)(sorted.Length * 0.12)] * 1.6 + 1e-9;

            // smoothed (+-3 bins) copy, to find the occupied region around the strongest part
            var sm = new double[power.Length];
            for (var k = 3; k < power.Length - 3; k++) { double a = 0; for (var d = -3; d <= 3; d++) a += power[k + d]; sm[k] = a / 7; }
            var peak = 0; double peakVal = 0;
            for (var k = lo; k < hi; k++) if (sm[k] > peakVal) { peakVal = sm[k]; peak = k; }
            // a narrow signal stands out above the median of the band; a wide one (a modem filling the passband) does not, and is
            // recognised only by its symbol-rate line (checked below)
            var median = ModeDsp.Median(power, lo, hi) + 1e-9;
            var narrow = peakVal >= median * 30;
            // region: bins above floor + 8 dB, allowing gaps of up to 60 Hz (FSK tones, carriers of a multi-tone modem); for a wide
            // signal: bins above 30 % of the peak
            var thr = narrow ? floor * 6.3 : peakVal * 0.3;
            var gap = (int)(60 / binHz);
            int first = peak, last = peak;
            for (var k = peak - 1; k >= lo; k--) { if (sm[k] > thr) first = k; else if (first - k > gap) break; }
            for (var k = peak + 1; k < hi; k++) { if (sm[k] > thr) last = k; else if (k - last > gap) break; }
            var bw = (last - first + 1) * binHz;
            var centre = (first + last) / 2.0 * binHz;
            var snr = 10 * Math.Log10(peakVal / (narrow ? floor : median));

            // tone lines inside the region: strong narrow peaks
            var lines = new List<double>();
            for (var k = Math.Max(first, 3); k <= Math.Min(last, power.Length - 4); k++)
            {
                if (power[k] < floor * 30) continue;
                var isMax = true;
                for (var d = -4; d <= 4 && isMax; d++) if (d != 0 && power[k + d] > power[k]) isMax = false;
                if (isMax && (lines.Count == 0 || k * binHz - lines[^1] > 25)) lines.Add(k * binHz);
            }

            // ---- symbol rate
            var (baud, ratio, kind) = SymbolRate(x, first * binHz - 40, last * binHz + 40, bw);
            if (Environment.GetEnvironmentVariable("ANALYZER_DEBUG") == "1") Console.Error.WriteLine($"[analyzer] narrow={narrow} baud={baud:0.0} ratio={ratio:0.0} bw={bw:0}");
            // mains hum (50 Hz and its harmonics) modulates the envelope of a flat noise floor: such lines need to be much stronger to count
            if (!narrow && baud > 0 && baud <= 410 && Math.Abs(baud / 50 - Math.Round(baud / 50)) * 50 < 0.7 && ratio < 200) ratio = 0;
            if (!narrow && ratio < 30)
            {
                Text?.Invoke(Time() + Loc.T("nessun segnale riconoscibile (rumore, o un segnale senza una velocità di simbolo chiara)", "no recognisable signal (noise, or a signal without a clear symbol rate)") + "\n");
                return;
            }
            if (ratio < (narrow ? 15 : 30)) baud = 0;

            var sb = new StringBuilder();
            sb.Append(Time());
            sb.Append(string.Format(CultureInfo.InvariantCulture, Loc.T("banda {0:0} Hz (da {1:0} a {2:0}), SNR circa {3:0} dB", "bandwidth {0:0} Hz ({1:0} to {2:0}), SNR about {3:0} dB"), bw, first * binHz, last * binHz, snr));
            if (lines.Count > 0 && lines.Count <= 12) sb.Append(" · " + string.Format(CultureInfo.InvariantCulture, Loc.T("{0} toni: ", "{0} tones: "), lines.Count) + string.Join(" ", lines.Select(f => f.ToString("0", CultureInfo.InvariantCulture))));
            else if (lines.Count > 12) sb.Append(" · " + string.Format(CultureInfo.InvariantCulture, Loc.T("{0} righe spettrali", "{0} spectral lines"), lines.Count));
            if (baud > 0) sb.Append(" · " + string.Format(CultureInfo.InvariantCulture, Loc.T("velocità di simbolo ≈ {0:0.#} baud ({1})", "symbol rate ≈ {0:0.#} baud ({1})"), baud, kind));
            else sb.Append(" · " + Loc.T("velocità di simbolo non misurabile", "symbol rate not measurable"));
            var guess = Guess(bw, centre, lines, baud);
            if (guess.Length > 0) sb.Append("\n    → " + Loc.T("compatibile con: ", "fits: ") + guess);
            Text?.Invoke(sb.ToString() + "\n");
        }

        private static string Time() => DateTime.UtcNow.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC · ";

        /// <summary>Symbol rate from the band-limited signal: line in the spectrum of the envelope (PSK/QAM/OFDM) or of the frequency jumps (FSK).</summary>
        private static (double Baud, double Ratio, string Kind) SymbolRate(short[] x, double fLo, double fHi, double bw)
        {
            fLo = Math.Max(fLo, 50); fHi = Math.Min(fHi, 3950);
            // analytic signal of the band: FFT, keep the positive frequencies inside the band, inverse FFT
            var re = new double[N]; var im = new double[N];
            for (var i = 0; i < N; i++) re[i] = x[i];
            ModeDsp.Fft(re, im);
            var b0 = (int)(fLo / Fs * N); var b1 = (int)(fHi / Fs * N);
            for (var k = 0; k < N; k++)
            {
                if (k < b0 || k > b1) { re[k] = 0; im[k] = 0; }
            }
            // inverse FFT via conjugation
            for (var k = 0; k < N; k++) im[k] = -im[k];
            ModeDsp.Fft(re, im);
            var zr = new double[N]; var zi = new double[N];
            for (var i = 0; i < N; i++) { zr[i] = re[i] / N; zi[i] = -im[i] / N; }

            // envelope power
            var env = new double[N];
            double mean = 0;
            for (var i = 0; i < N; i++) { env[i] = zr[i] * zr[i] + zi[i] * zi[i]; mean += env[i]; }
            mean /= N;
            var maxBaud = Math.Min(3300, Math.Max(80, bw * 1.15));
            var (b1r, b1v) = Line(env.Select(v => v - mean).ToArray(), maxBaud);

            // frequency jumps: |change of the instantaneous frequency|, smoothed a little
            var jump = new double[N];
            double prev = 0;
            for (var i = 1; i < N; i++)
            {
                var f = Math.Atan2(zi[i] * zr[i - 1] - zr[i] * zi[i - 1], zr[i] * zr[i - 1] + zi[i] * zi[i - 1]);
                jump[i] = Math.Abs(f - prev); prev = f;
            }
            double jm = jump.Average();
            var (b2r, b2v) = Line(jump.Select(v => v - jm).ToArray(), Math.Min(3300, Math.Max(80, bw * 1.6)));

            if (Math.Max(b1r, b2r) < 5) return (0, 0, "");
            return b1r >= b2r ? (b1v, b1r, Loc.T("inviluppo: PSK / QAM / OFDM", "envelope: PSK / QAM / OFDM")) : (b2v, b2r, Loc.T("salti di frequenza: FSK", "frequency jumps: FSK"));
        }

        /// <summary>Strongest narrow line between 20 and 3300 Hz of the spectrum of <paramref name="v"/>: (ratio to the local median, frequency).</summary>
        private static (double Ratio, double Hz) Line(double[] v, double maxHz)
        {
            var re = (double[])v.Clone(); var im = new double[N];
            ModeDsp.Fft(re, im);
            var p = new double[N / 2];
            for (var k = 0; k < p.Length; k++) p[k] = re[k] * re[k] + im[k] * im[k];
            var hz = (double)Fs / N;
            double best = 0, bestHz = 0;
            var from = (int)(20 / hz); var to = (int)(maxHz / hz);
            var win = (int)(60 / hz);
            for (var k = from; k < to; k++)
            {
                if (p[k] < p[k - 1] || p[k] < p[k + 1]) continue;
                var a = Math.Max(0, k - win); var b = Math.Min(p.Length, k + win);
                var near = new double[b - a]; Array.Copy(p, a, near, 0, near.Length); Array.Sort(near);
                var med = near[near.Length / 2] + 1e-12;
                var line = (p[k - 1] + p[k] + p[k + 1]) / 3;
                var ratio = line / med;
                if (ratio > best) { best = ratio; bestHz = k * hz; }
            }
            // refine with a parabola on the peak
            return (best, bestHz);
        }

        private static string Guess(double bw, double centre, List<double> lines, double baud)
        {
            var g = new List<string>();
            bool Near(double a, double b, double tol) => Math.Abs(a - b) <= tol;
            bool BaudIs(double b, double tol = 0.08) => baud > 0 && Math.Abs(baud - b) <= b * tol;
            if (BaudIs(2400) && bw > 2000 && bw < 3300) g.Add(Loc.T("STANAG 4285 / MIL-STD-188-110A (PSK, 2400 baud, portante 1800 Hz) - prova la voce \"STANAG 4285\"", "STANAG 4285 / MIL-STD-188-110A (PSK, 2400 baud, 1800 Hz carrier) - try the \"STANAG 4285\" mode"));
            if (BaudIs(2400) && Near(centre, 1800, 250) && bw < 2000) g.Add("STANAG 4539 / MIL-STD-188-110B");
            if (BaudIs(2400) && bw > 2000 && !g.Any()) g.Add(Loc.T("modem seriale a 2400 baud (STANAG 4285 / 4481, MIL-STD-110, Link-22?)", "serial-tone modem at 2400 baud (STANAG 4285 / 4481, MIL-STD-110, Link-22?)"));
            if (BaudIs(100, 0.15) && bw < 500 && lines.Count is 1 or 2) g.Add("PACTOR 1 / 2 (AMTOR, SITOR, RTTY 100)");
            if (BaudIs(100, 0.1) && bw > 150 && bw < 400) g.Add("NAVTEX / SITOR-B / AMTOR / PACTOR 1");
            if (baud is > 0 && (BaudIs(45.45) || BaudIs(50) || BaudIs(75)) && bw < 1100) g.Add(Loc.T("RTTY (telescrivente)", "RTTY (teleprinter)"));
            if (BaudIs(125, 0.06) && bw > 150 && bw < 3000) g.Add(Loc.T("ALE 2G (8 toni, 125 baud): usa la modalità ALE", "2G ALE (8 tones, 125 baud): use the ALE mode"));
            if (BaudIs(31.25, 0.06) && bw < 120) g.Add("PSK31 / BPSK31");
            if (BaudIs(62.5, 0.06) && bw < 200) g.Add("PSK63");
            if (BaudIs(15.625, 0.06) && bw < 400) g.Add("MFSK16 / DominoEX 16 / Olivia");
            if (BaudIs(300, 0.1) && bw < 900) g.Add(Loc.T("Packet HF 300 baud", "HF packet 300 baud"));
            if (BaudIs(1200, 0.1) && bw > 1000 && bw < 2400) g.Add(Loc.T("packet AFSK 1200 (APRS) / VHF DSC", "AFSK 1200 packet (APRS) / VHF DSC"));
            if (bw > 8000 || (bw > 5500 && lines.Count > 10)) g.Add(Loc.T("segnale largo: DRM (OFDM 10 kHz) o broadcast digitale", "wide signal: DRM (10 kHz OFDM) or digital broadcast"));
            if (lines.Count >= 4 && lines.Count <= 8 && bw > 400 && bw < 3000 && baud is >= 20 and <= 200 && !g.Any(s => s.StartsWith("ALE")))
                g.Add(Loc.T("modem a più toni (CLOVER / PACTOR 3 / Coquelet / CIS)", "multi-tone modem (CLOVER / PACTOR 3 / Coquelet / CIS)"));
            return string.Join("; ", g);
        }
    }
}
