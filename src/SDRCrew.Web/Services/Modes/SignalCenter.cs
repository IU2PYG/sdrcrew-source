using System;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Finds where in the audio passband the wanted signal sits: an averaged power spectrum, the noise level (median), and the strongest group of bins well above it (groups closer than 220 Hz are one
    /// signal, so the two tones of an FSK pair count together). The centre of that group is where the signal is; the receiver can then be retuned to bring it to the frequency the decoder expects.
    /// A signal as wide as the whole passband (STANAG 4285 at 2400 baud) has no usable centre here: its own decoder measures the carrier instead.
    /// </summary>
    public static class SignalCenter
    {
        public sealed record Result(double CenterHz, double BandwidthHz, double ExcessDb);

        public static Result? Find(short[] pcm8k, double lowHz = 300, double highHz = 3300)
        {
            const int nfft = 4096; const double rate = 8000; const double binHz = rate / nfft;
            if (pcm8k.Length < 2 * nfft) return null;
            var fft = new Ftx.MixedFft(nfft); var win = new double[nfft];
            for (var i = 0; i < nfft; i++) win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (i + 0.5) / nfft);
            var acc = new double[nfft / 2]; var inp = new Complex[nfft]; var outp = new Complex[nfft]; var count = 0;
            for (var start = 0; start + nfft <= pcm8k.Length; start += nfft / 2)
            {
                for (var i = 0; i < nfft; i++) inp[i] = pcm8k[start + i] * win[i];
                fft.Forward(inp, outp);
                for (var k = 0; k < acc.Length; k++) { var c = outp[k]; acc[k] += c.Real * c.Real + c.Imaginary * c.Imaginary; }
                count++;
            }
            var k0 = (int)Math.Ceiling(lowHz / binHz); var k1 = Math.Min(acc.Length - 3, (int)(highHz / binHz));
            if (k1 - k0 < 20) return null;
            // smoothed, in dB
            var db = new double[k1 - k0 + 1];
            for (var k = k0; k <= k1; k++) { double s = 0; for (var d = -2; d <= 2; d++) s += acc[k + d]; db[k - k0] = 10 * Math.Log10(Math.Max(s / (5.0 * count), 1e-9)); }
            var floor = db.OrderBy(v => v).ElementAt(db.Length / 2);
            var thr = floor + 6;
            // groups above the threshold, merged when the gap is below 220 Hz
            var gapBins = (int)(220 / binHz); (int From, int To, double Power)? best = null;
            int gs = -1, ge = -1; double gp = 0;
            void Close() { if (gs >= 0 && (best == null || gp > best.Value.Power)) best = (gs, ge, gp); gs = -1; }
            for (var i = 0; i < db.Length; i++)
            {
                if (db[i] < thr) { if (gs >= 0 && i - ge > gapBins) Close(); continue; }
                if (gs < 0) { gs = i; gp = 0; }
                ge = i; gp += Math.Pow(10, (db[i] - floor) / 10);
            }
            Close();
            if (best == null) return null;
            var (from, to, _) = best.Value; double wsum = 0, wf = 0, peak = double.MinValue;
            for (var i = from; i <= to; i++)
            {
                var w = Math.Max(0, Math.Pow(10, (db[i] - floor) / 10) - 3);                 // power above the noise
                wsum += w; wf += w * (k0 + i) * binHz; peak = Math.Max(peak, db[i]);
            }
            if (wsum <= 0 || peak - floor < 8) return null;
            return new Result(wf / wsum, (to - from + 1) * binHz, peak - floor);
        }
    }
}
