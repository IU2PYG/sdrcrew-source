using System;
using System.Numerics;

namespace SDRCrew.Web.Services.Ftx
{
    /// <summary>
    /// Takes the Doppler shift out of one slot of audio before it goes to the FT8/FT4 decoder (satellite passes drift several Hz per second, more than the decoder tolerates).
    /// The audio is turned into its analytic signal (Hilbert transform by FFT), multiplied by exp(-j·φ(t)) with φ the integral of the shift, and the real part is kept.
    /// The shift is the frequency the signal has been moved UP by at time t (seconds from the first sample); the correction moves it back down.
    /// </summary>
    public static class DopplerCorrector
    {
        public static float[] Correct(ReadOnlySpan<float> audio, int sampleRate, Func<double, double> shiftHz)
        {
            var len = audio.Length; if (len == 0) return Array.Empty<float>();
            var n = 1; while (n < len) n <<= 1;
            var buf = new Complex[n]; for (var i = 0; i < len; i++) buf[i] = audio[i];
            Fft.Forward(buf);
            // analytic signal: keep DC and Nyquist, double the positive frequencies, drop the negative ones
            for (var k = 1; k < n / 2; k++) buf[k] *= 2;
            for (var k = n / 2 + 1; k < n; k++) buf[k] = Complex.Zero;
            // inverse transform with the conjugate trick
            for (var k = 0; k < n; k++) buf[k] = Complex.Conjugate(buf[k]);
            Fft.Forward(buf);
            var outp = new float[len]; double phase = 0, prev = shiftHz(0), dt = 1.0 / sampleRate;
            for (var i = 0; i < len; i++)
            {
                var cur = shiftHz(i * dt); phase += 2 * Math.PI * 0.5 * (prev + cur) * dt; prev = cur;
                var a = Complex.Conjugate(buf[i]) / n;                 // analytic sample
                outp[i] = (float)(a.Real * Math.Cos(phase) + a.Imaginary * Math.Sin(phase));   // real part of a·exp(-j·phase)
            }
            return outp;
        }

        /// <summary>Shift that goes linearly from <paramref name="startHz"/> to <paramref name="endHz"/> over <paramref name="seconds"/> (a good approximation over one 15 s slot).</summary>
        public static Func<double, double> Linear(double startHz, double endHz, double seconds) => t => startHz + (endHz - startHz) * Math.Clamp(t / seconds, 0, 1);
    }
}
