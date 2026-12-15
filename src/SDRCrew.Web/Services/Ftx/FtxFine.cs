using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Ftx
{
    /// <summary>
    /// Everything that works on one signal once the coarse search has found it: the transmitter model (Gaussian-filtered FSK, used to rebuild a decoded signal and to subtract it), the extraction of the signal
    /// into a narrow complex baseband (32 samples per symbol for FT8, 16 for FT4), the fine search of time and frequency on the Costas blocks, coherent tone amplitudes and the soft decisions from them.
    /// </summary>
    public sealed class FtxFine
    {
        public FtxProtocol Protocol { get; }
        /// <summary>Weight of each neighbouring symbol when the fitted amplitudes are smoothed before a signal is subtracted (0 = none, 0.25 = 1-2-1).</summary>
        public double SmoothSide { get; set; } = 0.0;
        /// <summary>Half width (in symbols) of the line fit to the phase of a signal being subtracted; 0 keeps one fixed phase per symbol.</summary>
        public int PhaseSmooth { get; set; } = int.Parse(Environment.GetEnvironmentVariable("FTX_PHSM") ?? "1");
        /// <summary>How many amplitude fits per symbol are used to follow the amplitude and phase of the signal being subtracted.</summary>
        public int SubWindows { get; set; } = 1;
        public int SampleRate { get; }
        public int Tones { get; }
        public int Symbols { get; }
        public double SymbolPeriod { get; }
        public double ToneSpacing => 1 / SymbolPeriod;
        public int Sps { get; }                         // baseband samples per symbol
        public int Decim { get; }                       // input samples per baseband sample
        public double BasebandRate => (double)SampleRate / Decim;
        private readonly double _bt;
        private readonly double[] _kernel; private readonly int _half;

        public FtxFine(FtxProtocol protocol, int sampleRate)
        {
            Protocol = protocol; SampleRate = sampleRate;
            if (protocol == FtxProtocol.Ft8) { Tones = 8; Symbols = 79; SymbolPeriod = 0.16; Sps = 32; _bt = 2.0; }
            else { Tones = 4; Symbols = 105; SymbolPeriod = protocol == FtxProtocol.Ft2 ? 0.024 : 0.048; Sps = 16; _bt = 1.0; }
            Decim = (int)Math.Round(SampleRate * SymbolPeriod / Sps);
            // low-pass for the extraction: flat over the tone band plus a margin, Blackman windowed sinc
            var cut = (Tones * ToneSpacing) / 2 + 12; _half = 8 * Decim; _kernel = new double[2 * _half + 1];
            for (var i = -_half; i <= _half; i++)
            {
                var x = 2 * Math.PI * cut * i / SampleRate; var s = i == 0 ? 2 * cut / SampleRate : Math.Sin(x) / (Math.PI * i);
                var w = 0.42 + 0.5 * Math.Cos(Math.PI * i / _half) + 0.08 * Math.Cos(2 * Math.PI * i / _half);
                _kernel[i + _half] = s * w;
            }
            var sum = _kernel.Sum(); for (var i = 0; i < _kernel.Length; i++) _kernel[i] /= sum;
        }

        // ------------------------------------------------------------------ transmitter model

        private static double Erf(double x)
        {
            // Abramowitz & Stegun 7.1.26, error < 1.5e-7
            var s = x < 0 ? -1 : 1; x = Math.Abs(x); var t = 1 / (1 + 0.3275911 * x);
            var y = 1 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x);
            return s * y;
        }

        private double PulseExact(double u) { var c = Math.PI * _bt * Math.Sqrt(2 / Math.Log(2)); return 0.5 * (Erf(c * (u + 0.5)) - Erf(c * (u - 0.5))); }

        // the pulse tabulated over +-1.5 symbols (1/8192 of a symbol per entry) and interpolated: the error function is far too slow to evaluate three times per sample
        private const int PulseRes = 8192; private double[]? _pulseTab;
        private double Pulse(double u)
        {
            var tab = _pulseTab; if (tab == null) { tab = new double[3 * PulseRes + 2]; for (var i = 0; i < tab.Length; i++) tab[i] = PulseExact(-1.5 + i / (double)PulseRes); _pulseTab = tab; }
            var pos = (u + 1.5) * PulseRes; if (pos <= 0) return tab[0]; if (pos >= 3 * PulseRes) return tab[3 * PulseRes];
            var i0 = (int)pos; var fr = pos - i0; return tab[i0] + (tab[i0 + 1] - tab[i0]) * fr;
        }

        /// <summary>
        /// Phase (radians) of the transmitted signal at <paramref name="count"/> instants <c>t0 + i / rate</c>: tone 0 at <paramref name="f0"/>, the frequency following the tones with Gaussian smoothing.
        /// <paramref name="t0"/> is relative to the start of the first symbol, in seconds (negative = before it).
        /// </summary>
        public double[] Phase(byte[] tones, double f0, double t0, double rate, int count)
        {
            var phase = new double[count]; var dt = 1 / rate; double ph = 0; var df = ToneSpacing;
            for (var i = 0; i < count; i++)
            {
                var t = t0 + i * dt; var sc = (int)Math.Floor(t / SymbolPeriod); double dev = 0;
                for (var s = sc - 1; s <= sc + 1; s++)
                {
                    var tone = tones[Math.Clamp(s, 0, tones.Length - 1)];
                    dev += tone * Pulse((t - (s + 0.5) * SymbolPeriod) / SymbolPeriod);
                }
                if (sc + 1 < 0 || sc - 1 > tones.Length) dev = 0;
                ph += 2 * Math.PI * (f0 + df * dev) * dt; phase[i] = ph;
            }
            // the phase integral starts at t0; the constant does not matter
            return phase;
        }

        // ------------------------------------------------------------------ baseband

        /// <summary>The spectrum of a whole recording, computed once per pass: every candidate then needs only one short inverse transform (as WSJT-X does) instead of a long filter in the time domain.</summary>
        public sealed class Spectrum { public Complex[] X = Array.Empty<Complex>(); public int N2, NBig; }

        private static int SmoothAtLeast(int n) { for (; ; n++) { var m = n; foreach (var p in new[] { 2, 3, 5 }) while (m % p == 0) m /= p; if (m == 1) return n; } }

        /// <summary>Width of the flat part beyond the outer tones and of the transition, in tone spacings (diagnostics, tuned on real recordings).</summary>
        public static double BandMargin = double.Parse(Environment.GetEnvironmentVariable("FTX_BM") ?? "0.0", System.Globalization.CultureInfo.InvariantCulture), BandTaper = double.Parse(Environment.GetEnvironmentVariable("FTX_BT") ?? "1.0", System.Globalization.CultureInfo.InvariantCulture);

        public Spectrum Analyse(float[] x)
        {
            var n2 = SmoothAtLeast((int)Math.Ceiling(x.Length / (double)Decim) + (int)(0.5 * BasebandRate)); var nbig = n2 * Decim;
            var input = new Complex[nbig]; for (var i = 0; i < x.Length; i++) input[i] = x[i];
            var spec = new Complex[nbig]; new MixedFft(nbig).Forward(input, spec);
            return new Spectrum { X = spec, N2 = n2, NBig = nbig };
        }

        /// <summary>The centre frequency actually used by <see cref="ExtractFast"/>: the nearest bin of the spectrum.</summary>
        public double Snap(Spectrum sp, double fc) { var df = (double)SampleRate / sp.NBig; return Math.Round(fc / df) * df; }

        /// <summary>The same as <see cref="Extract"/> (centre <paramref name="fc"/> from <see cref="Snap"/>, <paramref name="start"/> a multiple of <see cref="Decim"/>) but cut out of a precomputed spectrum.</summary>
        public Complex[] ExtractFast(Spectrum sp, double fc, int start, int count)
        {
            var df = (double)SampleRate / sp.NBig; var lo = (Tones - 1) / 2.0 * ToneSpacing + BandMargin * ToneSpacing; var hi = lo + BandTaper * ToneSpacing;      // flat half a tone spacing beyond the outer tones, zero one spacing further (as WSJT-X)
            var i0 = (int)Math.Round(fc / df); var span = (int)Math.Ceiling(hi / df); var b = new Complex[sp.N2];
            for (var d = -span; d <= span; d++)
            {
                var k = i0 + d; if (k < 0 || k > sp.NBig / 2) continue;
                var g = Math.Abs(d * df); var gain = g <= lo ? 1.0 : g >= hi ? 0.0 : 0.5 * (1 + Math.Cos(Math.PI * (g - lo) / (hi - lo)));
                if (gain > 0) b[(d + sp.N2) % sp.N2] = Complex.Conjugate(sp.X[k]) * gain;      // conjugated: the forward transform then gives the conjugate of the inverse one
            }
            var t = new Complex[sp.N2]; new MixedFft(sp.N2).Forward(b, t);
            var y = new Complex[count]; var first = start / Decim; var scale = 1.0 / sp.NBig;
            for (var m = 0; m < count; m++) { var n = first + m; if (n >= 0 && n < sp.N2) y[m] = Complex.Conjugate(t[n]) * scale; }
            return y;
        }

        /// <summary>The signal around <paramref name="fc"/> as complex samples at <see cref="BasebandRate"/>: output m is centred on input sample <c>start + m * Decim</c>.</summary>
        public Complex[] Extract(float[] x, double fc, int start, int count)
        {
            var lo = start - _half; var hi = start + (count - 1) * Decim + _half;
            var n0 = Math.Max(lo, 0); var n1 = Math.Min(hi, x.Length - 1);
            var z = new Complex[Math.Max(0, hi - lo + 1)];
            var w = 2 * Math.PI * fc / SampleRate; var rot = Complex.FromPolarCoordinates(1, -w); var ph = Complex.FromPolarCoordinates(1, -w * n0);
            for (var n = n0; n <= n1; n++) { z[n - lo] = x[n] * ph; ph *= rot; if (((n - n0) & 1023) == 1023) ph /= ph.Magnitude; }
            var y = new Complex[count];
            for (var m = 0; m < count; m++)
            {
                var c = start + m * Decim - lo; double re = 0, im = 0;
                for (var j = -_half; j <= _half; j++) { var v = z[c + j]; var k = _kernel[j + _half]; re += v.Real * k; im += v.Imaginary * k; }
                y[m] = new Complex(re, im);
            }
            return y;
        }

        // ------------------------------------------------------------------ coherent tone amplitudes

        /// <summary>
        /// Complex amplitude of every tone in every symbol: <c>c[symbol][tone]</c>, for a frame whose first symbol starts <paramref name="eps"/> seconds after baseband sample <paramref name="m0"/> and whose tone 0 is at
        /// <paramref name="toneZeroHz"/> (relative to the baseband centre). The reference phase runs continuously from the start of the frame, so the amplitudes of consecutive symbols can be added coherently.
        /// </summary>
        public Complex[][] Amplitudes(Complex[] y, int m0, double eps, double toneZeroHz)
        {
            var rate = BasebandRate; var c = new Complex[Symbols][];
            for (var s = 0; s < Symbols; s++)
            {
                c[s] = new Complex[Tones]; var ms = m0 + s * Sps;
                for (var k = 0; k < Tones; k++)
                {
                    var f = toneZeroHz + k * ToneSpacing; var rot = Complex.FromPolarCoordinates(1, -2 * Math.PI * f / rate);
                    var ph = Complex.FromPolarCoordinates(1, -2 * Math.PI * f * (s * Sps / rate - eps)); Complex acc = 0;
                    for (var i = 0; i < Sps; i++) { var idx = ms + i; if (idx >= 0 && idx < y.Length) acc += y[idx] * ph; ph *= rot; }
                    c[s][k] = acc / Sps;
                }
            }
            return c;
        }

        private int[] SyncSymbols()
        {
            var l = new List<int>();
            if (Protocol == FtxProtocol.Ft8) { for (var m = 0; m < 3; m++) for (var k = 0; k < 7; k++) l.Add(36 * m + k); }
            else { for (var m = 0; m < 4; m++) for (var k = 0; k < 4; k++) l.Add(1 + 33 * m + k); }
            return l.ToArray();
        }

        private byte SyncTone(int symbol)
        {
            if (Protocol == FtxProtocol.Ft8) return FtxCodec.Ft8Costas[symbol % 36];
            var m = (symbol - 1) / 33; return FtxCodec.Ft4Costas[m][(symbol - 1) % 33];
        }

        /// <summary>
        /// Fine search of time and frequency on the synchronisation symbols only. <paramref name="y"/> is the baseband (centre = middle of the tone band); <paramref name="m0"/> is the nominal baseband sample of the first symbol.
        /// Returns the best (shift in baseband samples, frequency offset in Hz) and its score.
        /// </summary>
        /// <summary>
        /// The same search as <see cref="SearchSync"/> once the message is known: the energy of the tone that was really sent is added up over all the symbols, not only the synchronisation ones, which finds a weak signal
        /// much more reliably than the 21 synchronisation symbols alone.
        /// </summary>
        public (int Shift, double DfHz, double Score) SearchKnown(Complex[] y, byte[] tones, int m0, int maxShift, double maxDf, double dfStep, double dfCenter = 0)
        {
            var rate = BasebandRate; var tonesCentre = (Tones - 1) / 2.0 * ToneSpacing;
            var table = new Complex[Tones][];
            for (var k = 0; k < Tones; k++) { table[k] = new Complex[Sps]; var f = -tonesCentre + k * ToneSpacing; for (var i = 0; i < Sps; i++) table[k][i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * f * i / rate); }
            var best = (Shift: 0, Df: dfCenter, Score: double.MinValue); var yf = new Complex[y.Length];
            for (var df = dfCenter - maxDf; df <= dfCenter + maxDf + 1e-9; df += dfStep)
            {
                var rot = Complex.FromPolarCoordinates(1, -2 * Math.PI * df / rate); var ph = Complex.One;
                for (var i = 0; i < y.Length; i++) { yf[i] = y[i] * ph; ph *= rot; }
                for (var sh = -maxShift; sh <= maxShift; sh++)
                {
                    double score = 0;
                    for (var s = 0; s < tones.Length; s++) { var ms = m0 + sh + s * Sps; if (ms < 0 || ms + Sps > yf.Length) continue; score += Energy(yf, ms, table[tones[s]]); }
                    if (score > best.Score) best = (sh, df, score);
                }
            }
            return (best.Shift, best.Df, best.Score);
        }

        /// <summary>
        /// The same search once more, before the message is known: for every symbol the energy of the strongest tone is added up (the data symbols carry information too, and a weak signal is located far better with
        /// all 79 symbols than with the 21 synchronisation ones). Only used to polish an estimate that the synchronisation symbols already gave.
        /// </summary>
        public (int Shift, double DfHz, double Score) SearchBlind(Complex[] y, int m0, int maxShift, double maxDf, double dfStep, double dfCenter = 0)
        {
            var rate = BasebandRate; var tonesCentre = (Tones - 1) / 2.0 * ToneSpacing;
            var table = new Complex[Tones][];
            for (var k = 0; k < Tones; k++) { table[k] = new Complex[Sps]; var f = -tonesCentre + k * ToneSpacing; for (var i = 0; i < Sps; i++) table[k][i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * f * i / rate); }
            var best = (Shift: 0, Df: dfCenter, Score: double.MinValue); var yf = new Complex[y.Length];
            for (var df = dfCenter - maxDf; df <= dfCenter + maxDf + 1e-9; df += dfStep)
            {
                var rot = Complex.FromPolarCoordinates(1, -2 * Math.PI * df / rate); var ph = Complex.One;
                for (var i = 0; i < y.Length; i++) { yf[i] = y[i] * ph; ph *= rot; }
                for (var sh = -maxShift; sh <= maxShift; sh++)
                {
                    double score = 0;
                    for (var s = 0; s < Symbols; s++)
                    {
                        var ms = m0 + sh + s * Sps; if (ms < 0 || ms + Sps > yf.Length) continue;
                        double mx = 0; for (var k = 0; k < Tones; k++) { var e = Energy(yf, ms, table[k]); if (e > mx) mx = e; }
                        score += mx;
                    }
                    if (score > best.Score) best = (sh, df, score);
                }
            }
            return (best.Shift, best.Df, best.Score);
        }

        /// <summary>
        /// Synchronisation search as WSJT-X does it: every 7 symbol synchronisation array is correlated coherently with a phase-continuous reference of its seven tones, and the three correlation energies are added. Over seven
        /// symbols the phase is sensitive to a frequency error of a fraction of a hertz, so the frequency comes out much better than from the energy of single symbols. 
        /// </summary>
        public (int Shift, double DfHz, double Score) SearchSyncCoherent(Complex[] y, int m0, int maxShift, double maxDf, double dfStep, double dfCenter = 0)
        {
            var rate = BasebandRate; var tonesCentre = (Tones - 1) / 2.0 * ToneSpacing;
            // the synchronisation arrays: first symbol and length (FT8: three equal arrays of 7; FT4 and FT2: four arrays of 4, each with its own tone order)
            var arrays = new List<(int First, int Len, Complex[] Ref)>();
            var ft8 = Protocol == FtxProtocol.Ft8; var count = ft8 ? 3 : 4; var length = ft8 ? 7 : 4;
            for (var ar = 0; ar < count; ar++)
            {
                var first = ft8 ? 36 * ar : 1 + 33 * ar; var reference = new Complex[length * Sps]; double phi = 0;
                for (var i = 0; i < length; i++) { var f = -tonesCentre + SyncTone(first + i) * ToneSpacing; for (var n = 0; n < Sps; n++) { reference[i * Sps + n] = Complex.FromPolarCoordinates(1, -phi); phi += 2 * Math.PI * f / rate; } }
                arrays.Add((first, length * Sps, reference));
            }
            var best = (Shift: 0, Df: dfCenter, Score: double.MinValue); var yf = new Complex[y.Length];
            for (var df = dfCenter - maxDf; df <= dfCenter + maxDf + 1e-9; df += dfStep)
            {
                var rot = Complex.FromPolarCoordinates(1, -2 * Math.PI * df / rate); var ph = Complex.One;
                for (var i = 0; i < y.Length; i++) { yf[i] = y[i] * ph; ph *= rot; }
                for (var sh = -maxShift; sh <= maxShift; sh++)
                {
                    double score = 0;
                    foreach (var (first, len, reference) in arrays)
                    {
                        var ms = m0 + sh + first * Sps; if (ms < 0 || ms + len > yf.Length) continue;
                        Complex acc = 0; for (var n = 0; n < len; n++) acc += yf[ms + n] * reference[n];
                        score += acc.Real * acc.Real + acc.Imaginary * acc.Imaginary;
                    }
                    if (score > best.Score) best = (sh, df, score);
                }
            }
            return (best.Shift, best.Df, best.Score);
        }

        public (int Shift, double DfHz, double Score) SearchSync(Complex[] y, int m0, int maxShift, double maxDf, double dfStep, double dfCenter = 0)
        {
            var sync = SyncSymbols(); var rate = BasebandRate; var tonesCentre = (Tones - 1) / 2.0 * ToneSpacing;
            // local tone phasors (restarting at every symbol: only the energy of each symbol is used here)
            var table = new Complex[Tones][];
            for (var k = 0; k < Tones; k++) { table[k] = new Complex[Sps]; var f = -tonesCentre + k * ToneSpacing; for (var i = 0; i < Sps; i++) table[k][i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * f * i / rate); }
            var best = (Shift: 0, Df: 0.0, Score: double.MinValue);
            var yf = new Complex[y.Length];
            for (var df = dfCenter - maxDf; df <= dfCenter + maxDf + 1e-9; df += dfStep)
            {
                var rot = Complex.FromPolarCoordinates(1, -2 * Math.PI * df / rate); var ph = Complex.One;
                for (var i = 0; i < y.Length; i++) { yf[i] = y[i] * ph; ph *= rot; }
                for (var sh = -maxShift; sh <= maxShift; sh++)
                {
                    double score = 0;
                    foreach (var s in sync)
                    {
                        var ms = m0 + sh + s * Sps; if (ms < 0 || ms + Sps > yf.Length) continue;
                        var tone = SyncTone(s);
                        double sig = Energy(yf, ms, table[tone]), oth = 0; var no = 0;
                        if (tone > 0) { oth += Energy(yf, ms, table[tone - 1]); no++; }
                        if (tone < Tones - 1) { oth += Energy(yf, ms, table[tone + 1]); no++; }
                        score += sig - oth / no;
                    }
                    if (score > best.Score) best = (sh, df, score);
                }
            }
            return (best.Shift, best.Df, best.Score);
        }

        private static double Energy(Complex[] y, int ms, Complex[] phasors)
        {
            double re = 0, im = 0;
            for (var i = 0; i < phasors.Length; i++) { var v = y[ms + i]; var p = phasors[i]; re += v.Real * p.Real - v.Imaginary * p.Imaginary; im += v.Real * p.Imaginary + v.Imaginary * p.Real; }
            return re * re + im * im;
        }

        // ------------------------------------------------------------------ soft decisions

        /// <summary>ln I0(x), the logarithm of the modified Bessel function of order 0.</summary>
        private static double LnI0(double x)
        {
            x = Math.Abs(x);
            if (x < 3.75) { var t = x / 3.75; t *= t; return Math.Log(1 + t * (3.5156229 + t * (3.0899424 + t * (1.2067492 + t * (0.2659732 + t * (0.0360768 + t * 0.0045813)))))); }
            return x - 0.5 * Math.Log(2 * Math.PI * x) + Math.Log(1 + 1 / (8 * x) + 9 / (128 * x * x) + 225 / (3072 * x * x * x));
        }

        private static double LogSumExp(double a, double b) { var m = Math.Max(a, b); return m + Math.Log(Math.Exp(a - m) + Math.Exp(b - m)); }

        /// <summary>
        /// Log-likelihood ratios by the sum-product rule for non-coherent detection of orthogonal tones (Rician amplitude statistics, the signal amplitude and the noise power taken from the synchronisation symbols):
        /// <c>L(tone) = ln I0(A r / v)</c>, the bit ratio being the log of the sum over the tone hypotheses with the bit at 1 minus the same with the bit at 0.
        /// </summary>
        public float[] LlrExact(Complex[][] c, int nsym)
        {
            var sync = SyncSymbols(); double sigE = 0, noiE = 0; var nn = 0;
            foreach (var s in sync)
            {
                var t = SyncTone(s);
                for (var k = 0; k < Tones; k++) { var e = c[s][k].Real * c[s][k].Real + c[s][k].Imaginary * c[s][k].Imaginary; if (k == t) sigE += e; else { noiE += e; nn++; } }
            }
            sigE /= sync.Length; noiE /= Math.Max(1, nn);                      // noiE = 2v (mean power of a noise-only tone)
            var v = Math.Max(noiE / 2, 1e-30); var a2 = Math.Max(sigE - noiE, 0.05 * noiE); var amp = Math.Sqrt(a2);
            var llr = new float[FtxCodec.N]; var bps = Protocol == FtxProtocol.Ft8 ? 3 : 2; var data = DataSymbols(); var gray = Protocol == FtxProtocol.Ft8 ? FtxCodec.Ft8Gray : FtxCodec.Ft4Gray;
            var nbits = bps * nsym; var nt = 1 << nbits; var l = new double[nt];
            for (var d = 0; d + nsym <= data.Length; d += nsym)
            {
                for (var j = 0; j < nt; j++)
                {
                    Complex acc = 0;
                    for (var q = 0; q < nsym; q++) { var sym = (j >> (bps * (nsym - 1 - q))) & ((1 << bps) - 1); acc += c[data[d + q]][gray[sym]]; }
                    l[j] = LnI0(amp * acc.Magnitude / v);
                }
                for (var b = 0; b < nbits; b++)
                {
                    double m1 = double.NegativeInfinity, m0 = double.NegativeInfinity;
                    for (var j = 0; j < nt; j++) { if (((j >> (nbits - 1 - b)) & 1) != 0) m1 = LogSumExp(m1 == double.NegativeInfinity ? l[j] - 50 : m1, l[j]); else m0 = LogSumExp(m0 == double.NegativeInfinity ? l[j] - 50 : m0, l[j]); }
                    llr[d * bps + b] = (float)(m1 - m0);
                }
            }
            return llr;
        }

        /// <summary>Log-likelihood ratios (positive = 1) of the 174 code bits from the coherent amplitudes, adding <paramref name="nsym"/> (1, 2 or 3) symbols coherently.</summary>
        /// <summary>
        /// Soft decisions as the difference of the two strongest hypotheses divided by the strongest (WSJT-X's fourth set): every bit is judged against its own symbol, so a symbol made loud by a neighbouring signal
        /// is not trusted more than a quiet one. One symbol at a time.
        /// </summary>
        public float[] LlrRatio(Complex[][] c, int nsym = 1)
        {
            var llr = new float[FtxCodec.N]; var bps = Protocol == FtxProtocol.Ft8 ? 3 : 2; var data = DataSymbols(); var gray = Protocol == FtxProtocol.Ft8 ? FtxCodec.Ft8Gray : FtxCodec.Ft4Gray;
            var nbits = bps * nsym; var nt = 1 << nbits; var s2 = new double[nt];
            for (var d = 0; d + nsym <= data.Length; d += nsym)
            {
                for (var j = 0; j < nt; j++)
                {
                    Complex acc = 0;
                    for (var q = 0; q < nsym; q++) { var sym = (j >> (bps * (nsym - 1 - q))) & ((1 << bps) - 1); acc += c[data[d + q]][gray[sym]]; }
                    s2[j] = acc.Magnitude;
                }
                for (var b = 0; b < nbits; b++)
                {
                    double m1 = 0, m0 = 0;
                    for (var j = 0; j < nt; j++) { if (((j >> (nbits - 1 - b)) & 1) != 0) m1 = Math.Max(m1, s2[j]); else m0 = Math.Max(m0, s2[j]); }
                    var den = Math.Max(m1, m0); llr[d * bps + b] = den > 0 ? (float)((m1 - m0) / den) : 0f;
                }
            }
            double sum = 0, sum2 = 0; foreach (var v in llr) { sum += v; sum2 += v * v; }
            var variance = (sum2 - sum * sum / FtxCodec.N) / FtxCodec.N;
            if (variance > 1e-12) { var f = (float)Math.Sqrt(RatioVariance / variance); for (var i = 0; i < llr.Length; i++) llr[i] *= f; }
            return llr;
        }

        public static double RatioVariance = double.Parse(Environment.GetEnvironmentVariable("FTX_RVAR") ?? "24", System.Globalization.CultureInfo.InvariantCulture);

        public float[] Llr(Complex[][] c, int nsym)
        {
            var llr = new float[FtxCodec.N]; var bps = Protocol == FtxProtocol.Ft8 ? 3 : 2; var data = DataSymbols(); var gray = Protocol == FtxProtocol.Ft8 ? FtxCodec.Ft8Gray : FtxCodec.Ft4Gray;
            var nbits = bps * nsym; var nt = 1 << nbits; var s2 = new double[nt];
            for (var d = 0; d + nsym <= data.Length; d += nsym)
            {
                for (var j = 0; j < nt; j++)
                {
                    Complex acc = 0;
                    for (var q = 0; q < nsym; q++)
                    {
                        var sym = (j >> (bps * (nsym - 1 - q))) & ((1 << bps) - 1);        // the bits of symbol q of the hypothesis, first symbol in the high bits
                        acc += c[data[d + q]][gray[sym]];
                    }
                    s2[j] = acc.Magnitude;
                }
                for (var b = 0; b < nbits; b++)
                {
                    double m1 = double.MinValue, m0 = double.MinValue;
                    for (var j = 0; j < nt; j++) { if (((j >> (nbits - 1 - b)) & 1) != 0) m1 = Math.Max(m1, s2[j]); else m0 = Math.Max(m0, s2[j]); }
                    llr[d * bps + b] = (float)(m1 - m0);
                }
            }
            double sum = 0, sum2 = 0; foreach (var v in llr) { sum += v; sum2 += v * v; }
            var variance = (sum2 - sum * sum / FtxCodec.N) / FtxCodec.N;
            if (variance > 1e-12) { var f = (float)Math.Sqrt(24.0 / variance); for (var i = 0; i < llr.Length; i++) llr[i] *= f; }
            return llr;
        }

        private int[]? _data;
        private int[] DataSymbols()
        {
            if (_data != null) return _data;
            var l = new List<int>();
            if (Protocol == FtxProtocol.Ft8) { for (var k = 0; k < 58; k++) l.Add(k + (k < 29 ? 7 : 14)); }
            else { for (var k = 0; k < 87; k++) l.Add(k + (k < 29 ? 5 : k < 58 ? 9 : 13)); }
            return _data = l.ToArray();
        }

        /// <summary>How many of the synchronisation symbols have their strongest tone where the Costas pattern says it should be.</summary>
        public int SyncMatches(Complex[][] c) => SyncMatches(c, out _);

        /// <summary>The same, also telling how many synchronisation symbols were inside the recorded audio (a signal that starts before the slot loses its first symbols).</summary>
        public int SyncMatches(Complex[][] c, out int present)
        {
            var n = 0; present = 0;
            foreach (var s in SyncSymbols()) { if (c[s].All(v => v == Complex.Zero)) continue; present++; var best = 0; for (var k = 1; k < Tones; k++) if (c[s][k].Magnitude > c[s][best].Magnitude) best = k; if (best == SyncTone(s)) n++; }
            return n;
        }

        /// <summary>Signal to noise ratio in a 2500 Hz bandwidth from the coherent amplitudes of a decoded message (its tones are known).</summary>
        public double Snr(Complex[][] c, byte[] tones)
        {
            // signal: the tone that was sent; noise: the tone half the alphabet away (where nothing was sent and the sidelobes of the signal are weakest), as WSJT-X does
            double sig = 0, noise = 0;
            for (var s = 0; s < Symbols; s++)
            {
                var t = tones[s]; var o = (t + Tones / 2) % Tones;
                sig += c[s][t].Real * c[s][t].Real + c[s][t].Imaginary * c[s][t].Imaginary; noise += c[s][o].Real * c[s][o].Real + c[s][o].Imaginary * c[s][o].Imaginary;
            }
            var ratio = sig / Math.Max(noise, 1e-30) - 1; if (ratio < 1e-3) ratio = 1e-3;
            return 10 * Math.Log10(ratio) - 10 * Math.Log10(2500.0 / ToneSpacing);
        }

        // ------------------------------------------------------------------ subtraction

        /// <summary>
        /// Refines time and frequency of a signal whose tones are known (coherent matched filter on the baseband) and returns the best (time of the first symbol in seconds relative to the extraction start, frequency of tone 0 relative to the
        /// baseband centre).
        /// </summary>
        public (double T0, double F0) RefineKnown(Complex[] y, byte[] tones, double t0Guess, double f0Guess)
        {
            var rate = BasebandRate; var span = (int)Math.Ceiling((Symbols + 1) * SymbolPeriod * rate); var best = (T: t0Guess, F: f0Guess, S: double.MinValue);
            for (var pass = 0; pass < 2; pass++)
            {
                var tStep = pass == 0 ? 0.0005 : 0.0001; var tRange = pass == 0 ? 0.004 : 0.0005; var fStep = pass == 0 ? 0.05 : 0.01; var fRange = pass == 0 ? 0.2 : 0.04;
                var tc = best.S == double.MinValue ? t0Guess : best.T; var fcn = best.S == double.MinValue ? f0Guess : best.F;
                for (var dt = -tRange; dt <= tRange + 1e-12; dt += tStep)
                {
                    // tone phase at baseband instants: frame start tc + dt (seconds from the extraction start) -> instants i/rate - (tc+dt)
                    var ph = Phase(tones, 0, -(tc + dt), rate, Math.Min(y.Length, (int)((tc + dt + (Symbols + 1) * SymbolPeriod) * rate)));
                    var z = new Complex[ph.Length]; for (var i = 0; i < ph.Length; i++) z[i] = y[i] * new Complex(Math.Cos(-ph[i]), Math.Sin(-ph[i]));      // the tone phase taken out once per time offset
                    for (var df = -fRange; df <= fRange + 1e-12; df += fStep)
                    {
                        var f = fcn + df; var w = 2 * Math.PI * f / rate; var rot = Complex.FromPolarCoordinates(1, -w); var p = Complex.One; Complex acc = 0;
                        for (var i = 0; i < z.Length; i++) { acc += z[i] * p; p *= rot; if ((i & 255) == 255) p /= p.Magnitude; }
                        var s = acc.Magnitude; if (s > best.S) best = (tc + dt, f, s);
                    }
                }
            }
            return (best.T, best.F);
        }

        /// <summary>Subtracts a decoded signal (tone 0 at <paramref name="f0"/> Hz, first symbol at <paramref name="start"/> s, both in the time base of <paramref name="x"/>) from <paramref name="x"/>.</summary>
        public double Subtract(float[] x, byte[] tones, double f0, double start)
        {
            var rate = SampleRate; var first = (int)Math.Max(0, Math.Floor((start - SymbolPeriod) * rate)); var last = (int)Math.Min(x.Length - 1, Math.Ceiling((start + (Symbols + 1) * SymbolPeriod) * rate));
            var count = last - first + 1; if (count <= 0) return 0;
            var ph = Phase(tones, f0, first / (double)rate - start, rate, count);
            var spsFull = SymbolPeriod * rate; var k = Math.Max(1, SubWindows); var nw = Symbols * k; var wlen = spsFull / k; var amp = new Complex[nw]; var present = 0; double fullPower = 0;
            for (var w = 0; w < nw; w++)
            {
                var a = (int)Math.Round(start * rate + w * wlen) - first; var b = (int)Math.Round(start * rate + (w + 1) * wlen) - first; a = Math.Max(a, 0); b = Math.Min(b, count);
                Complex acc = 0; var n = 0; for (var i = a; i < b; i++) { acc += x[first + i] * new Complex(Math.Cos(-ph[i]), Math.Sin(-ph[i])); n++; }
                amp[w] = n > 0 ? 2 * acc / n : 0;
                if (n >= wlen * 0.9) { present++; fullPower += amp[w].Real * amp[w].Real + amp[w].Imaginary * amp[w].Imaginary; }     // a signal that starts before the recording (or ends after it) is only there for part of its symbols
            }
            var power = fullPower / (2 * Math.Max(present, 1));      // mean power of the signal over the symbols that are there (an amplitude A is a power A^2 / 2)
            // optional smoothing over neighbours, then linear interpolation between window centres
            var sm = new Complex[nw];
            for (var w = 0; w < nw; w++) { var l = amp[Math.Max(0, w - 1)]; var r = amp[Math.Min(nw - 1, w + 1)]; sm[w] = SmoothSide * l + (1 - 2 * SmoothSide) * amp[w] + SmoothSide * r; }
            if (PhaseSmooth > 0 && k == 1)
            {
                // the phase of the amplitudes drifts smoothly (a transmitter that is not exactly on the frequency or that drifts): fit a straight line to it over a few neighbouring symbols, so that the subtracted signal turns inside every symbol
                // as the real one does instead of staying at the average phase, which leaves a residual of about -11 dB for a frequency error of 1 Hz. Few degrees of freedom: a weak neighbour is not absorbed.
                var phase = new double[nw]; var wt = new double[nw]; double prev = 0;
                for (var w = 0; w < nw; w++) { var ang = Math.Atan2(amp[w].Imaginary, amp[w].Real); if (w > 0) { while (ang - prev > Math.PI) ang -= 2 * Math.PI; while (ang - prev < -Math.PI) ang += 2 * Math.PI; } phase[w] = ang; prev = ang; wt[w] = amp[w].Real * amp[w].Real + amp[w].Imaginary * amp[w].Imaginary; }
                var phs = new double[nw]; var slope = new double[nw];
                for (var w = 0; w < nw; w++)
                {
                    double sw = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
                    for (var q = Math.Max(0, w - PhaseSmooth); q <= Math.Min(nw - 1, w + PhaseSmooth); q++) { var x1 = q - w; var ww = wt[q]; sw += ww; sx += ww * x1; sy += ww * phase[q]; sxx += ww * x1 * x1; sxy += ww * x1 * phase[q]; }
                    var det = sw * sxx - sx * sx; if (sw <= 0 || det <= 1e-12 * sw * sw) { phs[w] = phase[w]; slope[w] = 0; continue; }
                    slope[w] = (sw * sxy - sx * sy) / det; phs[w] = phase[w];
                }
                for (var i = 0; i < count; i++)
                {
                    var pos = ((first + i) / (double)rate - start) / SymbolPeriod; var sy0 = (int)Math.Floor(pos); if (sy0 < 0 || sy0 >= nw) continue;
                    var u = pos - (sy0 + 0.5); var ang = phs[sy0] + slope[sy0] * u; var mag = amp[sy0].Magnitude;
                    x[first + i] -= (float)(mag * (Math.Cos(ang) * Math.Cos(ph[i]) - Math.Sin(ang) * Math.Sin(ph[i])));
                }
                return power;
            }
            for (var i = 0; i < count; i++)
            {
                var pos = ((first + i) / (double)rate - start) / (SymbolPeriod / k) - 0.5; var s0 = (int)Math.Floor(pos); var fr = pos - s0;
                var a0 = sm[Math.Clamp(s0, 0, nw - 1)]; var a1 = sm[Math.Clamp(s0 + 1, 0, nw - 1)]; var a = a0 * (1 - fr) + a1 * fr;
                var inside = pos > -1.0 && pos < nw;
                if (inside) x[first + i] -= (float)(a.Real * Math.Cos(ph[i]) - a.Imaginary * Math.Sin(ph[i]));
            }
            return power;
        }
    }
}
