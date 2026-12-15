using System;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Whisper.Native
{
    /// <summary>
    /// The log-mel spectrogram Whisper takes as input: 16 kHz audio padded (or cut) to 30 s, 400 point Hann windows every 160 samples (reflect padding at both ends),
    /// power spectrum, 80 Slaney-scale mel filters (Slaney normalisation), log10, floor 8 below the maximum, then (x + 4) / 4. The result is 80 x 3000 values, row per mel band.
    /// </summary>
    public static class WhisperMel
    {
        public const int SampleRate = 16000, NFft = 400, Hop = 160, Mels = 80, ChunkSamples = 480000, Frames = 3000, Bins = NFft / 2 + 1;

        private static readonly Lazy<float[]> Filters = new(BuildFilters);                // Mels x Bins
        private static readonly Lazy<(float[] Cos, float[] Sin)> Dft = new(BuildDft);      // Bins x NFft
        private static readonly float[] Window = BuildWindow();

        private static double HzToMel(double f) => f >= 1000 ? 15 + Math.Log(f / 1000) * (27 / Math.Log(6.4)) : 3 * f / 200;
        private static double MelToHz(double m) => m >= 15 ? 1000 * Math.Exp((m - 15) / (27 / Math.Log(6.4))) : 200 * m / 3;

        private static float[] BuildWindow() { var w = new float[NFft]; for (var i = 0; i < NFft; i++) w[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / NFft)); return w; }

        private static float[] BuildFilters()
        {
            var pts = new double[Mels + 2]; var lo = HzToMel(0); var hi = HzToMel(SampleRate / 2.0);
            for (var i = 0; i < pts.Length; i++) pts[i] = MelToHz(lo + (hi - lo) * i / (Mels + 1));
            var fb = new float[Mels * Bins];
            for (var m = 0; m < Mels; m++)
            {
                var enorm = 2.0 / (pts[m + 2] - pts[m]);
                for (var b = 0; b < Bins; b++)
                {
                    var f = SampleRate / 2.0 * b / (Bins - 1);
                    var down = -(pts[m] - f) / (pts[m + 1] - pts[m]); var up = (pts[m + 2] - f) / (pts[m + 2] - pts[m + 1]);
                    fb[m * Bins + b] = (float)(Math.Max(0, Math.Min(down, up)) * enorm);
                }
            }
            return fb;
        }

        private static (float[], float[]) BuildDft()
        {
            var c = new float[Bins * NFft]; var s = new float[Bins * NFft];
            for (var k = 0; k < Bins; k++) for (var n = 0; n < NFft; n++) { var a = 2 * Math.PI * ((long)k * n % NFft) / NFft; c[k * NFft + n] = (float)Math.Cos(a); s[k * NFft + n] = (float)Math.Sin(a); }
            return (c, s);
        }

        /// <summary>Spectrogram of up to 30 s of 16 kHz mono audio in the range -1..1 (shorter audio is padded with silence, longer audio is cut).</summary>
        public static float[] Compute(ReadOnlySpan<float> audio)
        {
            var x = new float[ChunkSamples]; audio[..Math.Min(audio.Length, ChunkSamples)].CopyTo(x);
            // reflect padding of NFft/2 at both ends
            var half = NFft / 2; var p = new float[ChunkSamples + NFft];
            Array.Copy(x, 0, p, half, ChunkSamples);
            for (var i = 0; i < half; i++) { p[half - 1 - i] = x[i + 1]; p[half + ChunkSamples + i] = x[ChunkSamples - 2 - i]; }

            var (cos, sin) = Dft.Value; var filters = Filters.Value;
            var logmel = new float[Mels * Frames];
            Parallel.For(0, Frames, () => (Frame: new float[NFft], Power: new float[Bins]), (t, _, st) =>
            {
                var fr = st.Frame; var pw = st.Power; var o = t * Hop;
                for (var i = 0; i < NFft; i++) fr[i] = p[o + i] * Window[i];
                var vw = System.Numerics.Vector<float>.Count;
                for (var k = 0; k < Bins; k++)
                {
                    var vr = System.Numerics.Vector<float>.Zero; var vi = System.Numerics.Vector<float>.Zero; var b = k * NFft; var n = 0;
                    for (; n + vw <= NFft; n += vw)
                    {
                        var f = new System.Numerics.Vector<float>(fr, n);
                        vr += f * new System.Numerics.Vector<float>(cos, b + n); vi += f * new System.Numerics.Vector<float>(sin, b + n);
                    }
                    var re = System.Numerics.Vector.Sum(vr); var im = System.Numerics.Vector.Sum(vi);
                    for (; n < NFft; n++) { re += fr[n] * cos[b + n]; im += fr[n] * sin[b + n]; }
                    pw[k] = re * re + im * im;
                }
                for (var m = 0; m < Mels; m++)
                {
                    var acc = 0f; var fo = m * Bins; for (var k = 0; k < Bins; k++) acc += filters[fo + k] * pw[k];
                    logmel[m * Frames + t] = (float)Math.Log10(Math.Max(acc, 1e-10f));
                }
                return st;
            }, _ => { });

            var max = float.MinValue; foreach (var v in logmel) if (v > max) max = v;
            for (var i = 0; i < logmel.Length; i++) logmel[i] = (Math.Max(logmel[i], max - 8f) + 4f) / 4f;
            return logmel;
        }
    }
}
