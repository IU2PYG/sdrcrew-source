using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>One amateur digital mode that the bundled fldigi can decode.</summary>
    internal sealed record FldigiMode(string Id, string Name, int ModemId, double BandwidthHz, string Group, string DescriptionIt, string DescriptionEn);

    /// <summary>
    /// The catalogue of the modes fldigi used to decode (MFSK, Olivia, Contestia, MT63, Throb, THOR, QPSK, PSK-R, 8PSK, OFDM, DominoEX, IFKP, FSQ, SCAMP) and the carrier
    /// search shared by the native receivers. fldigi itself is no longer shipped or started: every mode listed here has a native decoder (see StreamDecoder.cs).
    /// </summary>
    internal static class FldigiDecoder
    {
        private const int Fs = ModeCatalog.InputRate;

        public static double FindCarrierPublic(short[] audio, double bandwidth) => FindCarrier(audio, bandwidth);

        /// <summary>Middle of the strongest band of the given width in the average spectrum of the block (0 = nothing that looks like a signal).</summary>
        private static double FindCarrier(short[] audio, double bandwidth)
        {
            const int n = 4096;
            var re = new double[n]; var im = new double[n]; var win = ModeDsp.Hann(n);
            var power = new double[n / 2];
            var count = 0;
            for (var start = 0; start + n <= audio.Length; start += n / 2)
            {
                for (var i = 0; i < n; i++) { re[i] = audio[start + i] * win[i]; im[i] = 0; }
                ModeDsp.Fft(re, im);
                for (var k = 0; k < n / 2; k++) power[k] += re[k] * re[k] + im[k] * im[k];
                count++;
            }
            if (count == 0) return 0;
            return FindCarrierInPower(power, n, bandwidth);
        }

        /// <summary>The same search on an average power spectrum that is already there (4096-point FFT of 8 kHz audio, half of it).</summary>
        public static double FindCarrierInPower(double[] power, int n, double bandwidth, double minRatio = 6.0)
        {
            var binHz = (double)Fs / n;
            var lo = (int)(250 / binHz); var hi = (int)(3300 / binHz);
            var width = Math.Max(2, (int)Math.Round(bandwidth / binHz));
            double run = 0, best = 0; var bestStart = 0;
            for (var k = lo; k < hi + width && k < power.Length; k++)
            {
                run += power[k]; if (k - lo >= width) run -= power[k - width];
                if (k - lo >= width - 1 && run > best) { best = run; bestStart = k - width + 1; }
            }
            // the noise floor: the median of the passband, unless the signal itself fills most of the passband (the 1000 and 2000 Hz modes)
            var median = ModeDsp.Median(power, lo, hi) + 1e-9;
            if (bandwidth >= 1000) { var sorted = new double[hi - lo]; Array.Copy(power, lo, sorted, 0, sorted.Length); Array.Sort(sorted); median = sorted[sorted.Length / 10] + 1e-9; }
            if (best / width < median * minRatio) return 0;
            // a flat band (Olivia, MT63...): the middle between its two edges; otherwise the centroid, so a few strong tones do not pull the estimate away
            var thr = Math.Max(median * 4, 0.12 * best / width);
            int first = -1, last = -1;
            for (var k = Math.Max(lo, bestStart - width / 2); k < Math.Min(power.Length - 2, bestStart + width + width / 2); k++)
            {
                var sm = (power[k] + power[k + 1] + power[k + 2]) / 3;
                if (sm > thr) { if (first < 0) first = k; last = k + 2; }
            }
            if (first >= 0 && last - first >= 0.6 * width && last - first <= 1.5 * width) return (first + last) / 2.0 * binHz;
            // centroid of the band, so a few strong tones do not pull the estimate away from the middle
            double sum = 0, wsum = 0;
            for (var k = bestStart; k < bestStart + width && k < power.Length; k++) { var w = Math.Max(0, power[k] - median * 2); sum += w * k; wsum += w; }
            return wsum > 0 ? sum / wsum * binHz : (bestStart + width / 2.0) * binHz;
        }

        internal static readonly IReadOnlyList<FldigiMode> Modes = BuildModes();

        private static List<FldigiMode> BuildModes()
        {
            var l = new List<FldigiMode>();
            void Add(string id, string name, int modem, double bw, string group, string it, string en) => l.Add(new FldigiMode(id, name, modem, bw, group, it, en));
            // modem numbers are fldigi's own (enum in src/include/globals.h of 4.2.13)
            (string n, int id, double bw)[] mfsk = { ("4", 41, 130), ("8", 38, 250), ("11", 42, 175), ("16", 39, 250), ("22", 43, 350), ("31", 44, 500), ("32", 40, 500), ("64", 45, 1000), ("128", 46, 2000) };
            foreach (var (n, id, bw) in mfsk)
                Add("mfsk" + n, "MFSK" + n, id, bw, "MFSK", $"MFSK{n}: 16 toni con correzione degli errori, molto usato per i collegamenti radioamatoriali.", $"MFSK{n}: 16 tones with error correction, popular on the amateur bands.");
            (int a, int b, int id)[] olivia = { (4, 125, 92), (4, 250, 93), (4, 500, 94), (4, 1000, 95), (4, 2000, 96), (8, 125, 97), (8, 250, 98), (8, 500, 99), (8, 1000, 100), (8, 2000, 101),
                                                (16, 500, 102), (16, 1000, 103), (16, 2000, 104), (32, 1000, 105), (32, 2000, 106), (64, 500, 107), (64, 1000, 108), (64, 2000, 109) };
            foreach (var (a, b, id) in olivia)
                Add($"olivia{a}-{b}", $"Olivia {a}/{b}", id, b, "MFSK", $"Olivia {a} toni, larghezza {b} Hz: decodifica anche sotto il rumore.", $"Olivia {a} tones, {b} Hz wide: decodes even below the noise.");
            (int a, int b, int id)[] contestia = { (4, 125, 3), (4, 250, 4), (4, 500, 5), (4, 1000, 6), (4, 2000, 7), (8, 125, 8), (8, 250, 9), (8, 500, 10), (8, 1000, 11), (8, 2000, 12),
                                                   (16, 250, 13), (16, 500, 14), (16, 1000, 15), (16, 2000, 16), (32, 1000, 17), (32, 2000, 18), (64, 500, 19), (64, 1000, 20), (64, 2000, 21) };
            foreach (var (a, b, id) in contestia)
                Add($"contestia{a}-{b}", $"Contestia {a}/{b}", id, b, "MFSK", $"Contestia {a} toni, larghezza {b} Hz (derivato da Olivia, pensato per i contest).", $"Contestia {a} tones, {b} Hz wide (an Olivia relative made for contests).");
            (string n, int id, double bw)[] mt63 = { ("500S", 53, 500), ("500L", 54, 500), ("1000S", 55, 1000), ("1000L", 56, 1000), ("2000S", 57, 2000), ("2000L", 58, 2000) };
            foreach (var (n, id, bw) in mt63)
                Add("mt63-" + n.ToLowerInvariant(), "MT63 " + n, id, bw, "MFSK", $"MT63 {n}: 64 toni, molto robusto contro i disturbi (S = interleave corto, L = lungo).", $"MT63 {n}: 64 tones, very robust against interference (S = short interleave, L = long).");
            (string n, int id, double bw)[] throb = { ("1", 132, 80), ("2", 133, 80), ("4", 134, 80), ("X1", 135, 160), ("X2", 136, 160), ("X4", 137, 160) };
            foreach (var (n, id, bw) in throb)
                Add("throb" + n.ToLowerInvariant(), "Throb" + (n.StartsWith("X") ? "X " + n[1..] : " " + n), id, bw, "MFSK", "Throb: impulsi di uno o due toni su 9 (o 11) frequenze, ricorda un battito.", "Throb: pulses of one or two tones out of 9 (or 11) frequencies, like a heartbeat.");
            (int n, int id, double bw)[] thor = { (4, 118, 80), (5, 119, 100), (8, 120, 140), (11, 121, 200), (16, 122, 280), (22, 123, 400) };
            foreach (var (n, id, bw) in thor)
                Add("thor" + n, "THOR " + n, id, bw, "MFSK", $"THOR {n}: variante di DominoEX con correzione degli errori.", $"THOR {n}: a DominoEX variant with error correction.");
            (string n, int id, double bw)[] thorFast = { ("25x4", 128, 1800), ("50x1", 129, 900), ("50x2", 130, 1800), ("100", 131, 1800) };
            foreach (var (n, id, bw) in thorFast)
                Add("thor" + n, "THOR " + n, id, bw, "MFSK", $"THOR {n}: THOR veloce con codice a lunghezza 15 e interleaver lungo.", $"THOR {n}: fast THOR with a constraint-length-15 code and a long interleaver.");
            (int n, int id, double bw)[] qpsk = { (31, 72, 50), (63, 73, 100), (125, 74, 200), (250, 75, 400), (500, 76, 800) };
            foreach (var (n, id, bw) in qpsk)
                Add("qpsk" + n, "QPSK" + n, id, bw, "PSK", $"QPSK{n}: PSK a quattro fasi con correzione degli errori.", $"QPSK{n}: four-phase PSK with error correction.");
            // --- further fldigi modems (ids = fldigi 4.2.13 enum); only checked to start and run, not on real signals
            (string id, string name, int modem, double bw, string it, string en)[] extra =
            {
                ("bpsk63f", "BPSK63F", 61, 120, "PSK63F: PSK63 con correzione degli errori (FEC).", "PSK63F: PSK63 with forward error correction."),
                ("bpsk500", "BPSK500", 64, 700, "PSK a 500 baud.", "PSK at 500 baud."),
                ("bpsk1000", "BPSK1000", 65, 1400, "PSK a 1000 baud.", "PSK at 1000 baud."),
                ("pskr125", "PSK125R", 138, 170, "PSK125R: PSK robusto con correzione degli errori.", "PSK125R: robust PSK with error correction."),
                ("pskr250", "PSK250R", 139, 330, "PSK250R: PSK robusto con correzione degli errori.", "PSK250R: robust PSK with error correction."),
                ("pskr500", "PSK500R", 140, 650, "PSK500R: PSK robusto con correzione degli errori.", "PSK500R: robust PSK with error correction."),
                ("pskr1000", "PSK1000R", 141, 1300, "PSK1000R: PSK robusto con correzione degli errori.", "PSK1000R: robust PSK with error correction."),
                ("8psk125", "8PSK125", 77, 200, "8PSK a 125 baud.", "8PSK at 125 baud."),
                ("8psk125fl", "8PSK125FL", 78, 200, "8PSK a 125 baud con FEC (K=13).", "8PSK at 125 baud with FEC (K=13)."),
                ("8psk125f", "8PSK125F", 79, 200, "8PSK a 125 baud con FEC.", "8PSK at 125 baud with FEC."),
                ("8psk250", "8PSK250", 80, 350, "8PSK a 250 baud.", "8PSK at 250 baud."),
                ("8psk250fl", "8PSK250FL", 81, 350, "8PSK a 250 baud con FEC (K=13).", "8PSK at 250 baud with FEC (K=13)."),
                ("8psk250f", "8PSK250F", 82, 350, "8PSK a 250 baud con FEC.", "8PSK at 250 baud with FEC."),
                ("8psk500", "8PSK500", 83, 700, "8PSK a 500 baud.", "8PSK at 500 baud."),
                ("8psk500f", "8PSK500F", 84, 700, "8PSK a 500 baud con FEC.", "8PSK at 500 baud with FEC."),
                ("8psk1000", "8PSK1000", 85, 1400, "8PSK a 1000 baud.", "8PSK at 1000 baud."),
                ("8psk1000f", "8PSK1000F", 86, 1400, "8PSK a 1000 baud con FEC.", "8PSK at 1000 baud with FEC."),
                ("8psk1200f", "8PSK1200F", 87, 1700, "8PSK a 1200 baud con FEC.", "8PSK at 1200 baud with FEC."),
                ("ofdm500f", "OFDM 500F", 88, 500, "OFDM a 500 Hz con FEC (modo dati di fldigi).", "500 Hz OFDM with FEC (fldigi data mode)."),
                ("ofdm750f", "OFDM 750F", 89, 750, "OFDM a 750 Hz con FEC.", "750 Hz OFDM with FEC."),
                ("ofdm2000f", "OFDM 2000F", 90, 2000, "OFDM a 2000 Hz con FEC (8 portanti).", "2000 Hz OFDM with FEC (8 carriers)."),
                ("ofdm2000", "OFDM 2000", 91, 2000, "OFDM a 2000 Hz senza FEC (4 portanti).", "2000 Hz OFDM without FEC (4 carriers)."),
                ("mfsk64l", "MFSK64L", 47, 1000, "MFSK64 con interleaver lungo.", "MFSK64 with long interleaver."),
                ("mfsk128l", "MFSK128L", 48, 2000, "MFSK128 con interleaver lungo.", "MFSK128 with long interleaver."),
                ("domino44", "DominoEX 44", 30, 800, "DominoEX 44.", "DominoEX 44."),
                ("domino88", "DominoEX 88", 31, 1600, "DominoEX 88.", "DominoEX 88."),
                ("fsq", "FSQ", 162, 350, "FSQ (Fast Simple QSO): chat a toni per radioamatori, con CRC.", "FSQ (Fast Simple QSO): amateur tone chat with CRC."),
                ("ifkp", "IFKP", 163, 400, "IFKP (Incremental Frequency Keying Plus): testo e immagini a bassa velocità.", "IFKP (Incremental Frequency Keying Plus): text and images at low speed."),
            };
            foreach (var sc in ScampParams.All) Add(sc.Id, sc.Name, sc.Modem, sc.Bandwidth, "MFSK", sc.DescIt, sc.DescEn);
            foreach (var (id, name, modem, bw, it, en) in extra)
                Add(id, name, modem, bw, id.StartsWith("bpsk") || id.StartsWith("pskr") || id.StartsWith("8psk") ? "PSK" : "MFSK", it, en);
            return l;
        }
    }
}
