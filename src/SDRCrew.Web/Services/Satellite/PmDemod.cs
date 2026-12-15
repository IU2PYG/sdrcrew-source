using System;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Phase modulation with a residual carrier (most deep-space and many science downlinks; SatDump's <c>pm_demod</c>): a phase loop locks to the carrier line and the
    /// quadrature part is the data, either directly as NRZ or on a subcarrier; that is then demodulated as BPSK.
    /// </summary>
    public static class PmDemod
    {
        /// <summary>Soft symbols, one per symbol time.</summary>
        public static float[] Demodulate(float[] re, float[] im, double fs, double baud, double rolloff, double subcarrierHz)
        {
            var n = re.Length; if (n < 4096) return Array.Empty<float>();
            var width = Math.Max(baud, subcarrierHz);
            var w = 2 * Math.PI * CarrierLine(re, im, fs) / fs;
            // the loop follows the carrier's drift but not the data or the subcarrier
            var bn = 2 * Math.PI * Math.Clamp(0.0015 * width, 8, 2000) / fs; const double zeta = 0.7071;
            var d = 1 + 2 * zeta * bn + bn * bn; var alpha = 4 * zeta * bn / d; var beta = 4 * bn * bn / d;
            var data = new float[n]; double theta = 0, freq = w, agc = 0;
            for (var k = 0; k < Math.Min(n, 10000); k++) agc += Math.Sqrt(re[k] * re[k] + im[k] * im[k]); agc /= Math.Min(n, 10000);
            for (var k = 0; k < n; k++)
            {
                double c = Math.Cos(theta), s = Math.Sin(theta);
                double yr = re[k] * c + im[k] * s, yi = im[k] * c - re[k] * s;
                var err = Math.Atan2(yi, yr);
                freq += beta * err; theta += freq + alpha * err;
                if (theta > Math.PI) theta -= 2 * Math.PI; else if (theta < -Math.PI) theta += 2 * Math.PI;
                data[k] = (float)(yi / (agc + 1e-12));
            }
            var quad = new float[n];
            if (subcarrierHz > 0)
            {   // bring the subcarrier to zero; the data is then an ordinary BPSK signal
                double ph = 0, step = -2 * Math.PI * subcarrierHz / fs;
                for (var k = 0; k < n; k++) { var v = data[k]; data[k] = (float)(v * Math.Cos(ph)); quad[k] = (float)(v * Math.Sin(ph)); ph += step; if (ph < -Math.PI) ph += 2 * Math.PI; }
            }
            var wanted = 8 * baud;
            if (fs > 1.2 * wanted) { (data, quad) = SbandReceiver.Resample(data, quad, fs, wanted); fs = wanted; }
            return BpskIq.Demodulate(data, quad, fs, baud, 0, rrcAlpha: rolloff);
        }

        /// <summary>Frequency of the strongest line of the spectrum (the residual carrier), averaged over the start of the piece.</summary>
        private static double CarrierLine(float[] re, float[] im, double fs)
        {
            const int N = 1 << 15; var blocks = Math.Clamp(re.Length / N, 1, 16); var p = new double[N]; var xr = new double[N]; var xi = new double[N];
            for (var b = 0; b < blocks; b++)
            {
                for (var i = 0; i < N; i++)
                {
                    var j = b * N + i; var win = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N);
                    xr[i] = j < re.Length ? re[j] * win : 0; xi[i] = j < im.Length ? im[j] * win : 0;
                }
                SatIqPostDecoder.Fft(xr, xi);
                for (var i = 0; i < N; i++) p[i] += xr[i] * xr[i] + xi[i] * xi[i];
            }
            var best = 0; for (var i = 1; i < N; i++) if (p[i] > p[best]) best = i;
            double l = p[(best + N - 1) % N], m = p[best], r = p[(best + 1) % N]; var d = (r - l) / Math.Max(1e-30, l + m + r);
            return ((best < N / 2 ? best : best - N) + d) * fs / N;
        }
    }
}
