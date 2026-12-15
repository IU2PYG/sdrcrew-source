using System;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Decoder of the Codec 2 vocoder at 3200 bit/s (the voice codec of M17): 64 bits in, 160 samples of 8 kHz audio out. C# port, decoder only, of the algorithms of the Codec 2 reference
    /// implementation (David Rowe, https://github.com/drowe67/codec2, GNU Lesser General Public License 2.1, copyright (C) 2010 David Rowe): scalar LSP-difference decoding, interpolation of the
    /// two 10 ms sub-frames, LSP to LPC conversion, LPC post filter, zero-phase harmonic synthesis with a rule based excitation, and overlap-add synthesis. Codec 2 is an open codec without patents.
    /// </summary>
    public sealed class Codec2Decoder
    {
        private const int Ns = 80, Fft = 512, LpcOrd = 10, MaxAmp = 160;
        private const double Pi = 3.141592654, TwoPi = 6.283185307;
        private const float WoMin = (float)(TwoPi / 160), WoMax = (float)(TwoPi / 20);
        private const float PostBeta = 0.2f, PostGamma = 0.5f;

        private sealed class Model { public float Wo; public int L; public bool Voiced; public readonly float[] A = new float[MaxAmp + 1], Phi = new float[MaxAmp + 1]; }

        private readonly Model _prev = new(); private float _prevE = 1; private readonly float[] _prevLsp = new float[LpcOrd];
        private readonly float[] _sn = new float[2 * Ns], _pn = new float[2 * Ns]; private float _exPhase, _bgEst; private ulong _rand = 1;
        private static readonly float[] CosTab = new float[Fft], SinTab = new float[Fft];

        static Codec2Decoder() { for (var i = 0; i < Fft; i++) { CosTab[i] = (float)Math.Cos(2 * Math.PI * i / Fft); SinTab[i] = (float)Math.Sin(2 * Math.PI * i / Fft); } }

        public Codec2Decoder()
        {
            const int tw = 40;                       // trapezoidal synthesis window, 5 ms overlap
            float win = 0;
            for (var i = Ns / 2 - tw; i < Ns / 2 + tw; win += 1.0f / (2 * tw), i++) _pn[i] = win;
            for (var i = Ns / 2 + tw; i < 3 * Ns / 2 - tw; i++) _pn[i] = 1;
            win = 1;
            for (var i = 3 * Ns / 2 - tw; i < 3 * Ns / 2 + tw; win -= 1.0f / (2 * tw), i++) _pn[i] = win;
            _prev.Wo = WoMin; _prev.L = (int)(Pi / _prev.Wo); _prev.Voiced = false;
            for (var i = 0; i < LpcOrd; i++) _prevLsp[i] = (float)(i * Pi / (LpcOrd + 1));
        }

        /// <summary>The last number of frames that had to be treated as undecodable (reserved for callers that want a quality figure).</summary>
        public int Frames { get; private set; }
        /// <summary>Parameters of the last decoded frame (for diagnostics): fundamental frequency in Hz, voicing of the two 10 ms halves, energy index.</summary>
        public float LastPitchHz { get; private set; }
        public bool LastVoiced0 { get; private set; }
        public bool LastVoiced1 { get; private set; }
        public int LastEnergyIndex { get; private set; }

        private int Rand() { _rand = unchecked(_rand * 1103515245UL + 12345UL); return (int)((uint)(_rand / 65536) % 32768); }

        // the fields are Gray coded (single bit errors change a parameter by one step): read MSB first, then convert to binary
        private static int Unpack(ReadOnlySpan<byte> bits, ref int at, int n)
        {
            var v = 0; for (var i = 0; i < n; i++, at++) v = (v << 1) | ((bits[at >> 3] >> (7 - (at & 7))) & 1);
            var t = v ^ (v >> 8); t ^= t >> 4; t ^= t >> 2; t ^= t >> 1; return t;
        }

        /// <summary>Decodes one 64-bit frame (8 bytes, first bit = most significant bit of byte 0) into 160 samples (20 ms).</summary>
        public short[] Decode(ReadOnlySpan<byte> bits)
        {
            var model = new[] { new Model(), new Model() }; var lsps = new float[2][]; lsps[0] = new float[LpcOrd]; lsps[1] = new float[LpcOrd]; var e = new float[2]; var at = 0;
            model[0].Voiced = Unpack(bits, ref at, 1) != 0; model[1].Voiced = Unpack(bits, ref at, 1) != 0;
            var woIndex = Unpack(bits, ref at, 7);
            model[1].Wo = WoMin + (WoMax - WoMin) / 128 * woIndex; model[1].L = (int)(Pi / model[1].Wo);
            var eIndex = Unpack(bits, ref at, 5);
            e[1] = (float)Math.Exp(2.302585092994046 * ((-10.0f + (40.0f - -10.0f) / 32 * eIndex) / 10.0));
            float hz = 0;
            for (var i = 0; i < LpcOrd; i++)
            {
                var idx = Unpack(bits, ref at, 5); hz += Codec2Tables.Lspd[i][idx];            // sum of the differences (k = 1)
                lsps[1][i] = (float)(Pi / 4000.0 * hz);
            }
            LastPitchHz = model[1].Wo * 8000 / (float)TwoPi; LastVoiced0 = model[0].Voiced; LastVoiced1 = model[1].Voiced; LastEnergyIndex = eIndex;
            // interpolate the centre 10 ms frame
            InterpWo(model[0], _prev, model[1]);
            e[0] = MathF.Sqrt(_prevE * e[1]);
            for (var i = 0; i < LpcOrd; i++) lsps[0][i] = (1.0f - 0.5f) * _prevLsp[i] + 0.5f * lsps[1][i];

            var pcm = new short[2 * Ns];
            for (var f = 0; f < 2; f++)
            {
                var ak = LspToLpc(lsps[f]); var aw = new float[2 * (Fft / 2 + 1)];
                AksToM2(ak, model[f], e[f], aw);
                if (model[f].Wo < (float)(Pi * 150.0 / 4000)) model[f].A[1] *= 0.032f;
                SynthesiseOneFrame(pcm, f * Ns, model[f], aw);
            }
            _prev.Wo = model[1].Wo; _prev.L = model[1].L; _prev.Voiced = model[1].Voiced; Array.Copy(model[1].A, _prev.A, MaxAmp + 1); _prevE = e[1];
            Array.Copy(lsps[1], _prevLsp, LpcOrd); Frames++;
            return pcm;
        }

        private static void InterpWo(Model interp, Model prev, Model next)
        {
            const float weight = 0.5f;
            if (interp.Voiced && !prev.Voiced && !next.Voiced) interp.Voiced = false;
            if (interp.Voiced)
            {
                if (prev.Voiced && next.Voiced) interp.Wo = (1.0f - weight) * prev.Wo + weight * next.Wo;
                if (!prev.Voiced && next.Voiced) interp.Wo = next.Wo;
                if (prev.Voiced && !next.Voiced) interp.Wo = prev.Wo;
            }
            else interp.Wo = WoMin;
            interp.L = (int)(Pi / interp.Wo);
        }

        // LSP frequencies (radians) -> LPC coefficients ak[0..order] by cascading second order sections
        private static float[] LspToLpc(float[] lsp)
        {
            const int order = LpcOrd; var freq = new float[order]; for (var i = 0; i < order; i++) freq[i] = MathF.Cos(lsp[i]);
            var wp = new float[order * 4 + 2]; var ak = new float[order + 1]; float xin1 = 1, xin2 = 1;
            for (var j = 0; j <= order; j++)
            {
                for (var i = 0; i < order / 2; i++)
                {
                    var n1 = i * 4; var n2 = n1 + 1; var n3 = n2 + 1; var n4 = n3 + 1;
                    var xout1 = xin1 - 2 * freq[2 * i] * wp[n1] + wp[n2];
                    var xout2 = xin2 - 2 * freq[2 * i + 1] * wp[n3] + wp[n4];
                    wp[n2] = wp[n1]; wp[n4] = wp[n3]; wp[n1] = xin1; wp[n3] = xin2; xin1 = xout1; xin2 = xout2;
                }
                var last = (order / 2 - 1) * 4 + 3;
                var o1 = xin1 + wp[last + 1]; var o2 = xin2 - wp[last + 2];
                ak[j] = (o1 + o2) * 0.5f; wp[last + 1] = xin1; wp[last + 2] = xin2; xin1 = 0; xin2 = 0;
            }
            return ak;
        }

        // DFT bins 0..256 of the (short) coefficient sequence, written as re, im pairs
        private static void Dft(float[] x, int len, float[] outRi)
        {
            for (var k = 0; k <= Fft / 2; k++)
            {
                double re = 0, im = 0;
                for (var n = 0; n < len; n++) { var idx = (k * n) % Fft; re += x[n] * CosTab[idx]; im -= x[n] * SinTab[idx]; }
                outRi[2 * k] = (float)re; outRi[2 * k + 1] = (float)im;
            }
        }

        // spectral amplitudes from the LPC filter, with the LPC post filter; also leaves the filter's spectrum in aw (for the phases)
        private static void AksToM2(float[] ak, Model model, float energy, float[] aw)
        {
            Dft(ak, LpcOrd + 1, aw);
            var pw = new float[Fft / 2];
            for (var i = 0; i < Fft / 2; i++) pw[i] = 1.0f / (aw[2 * i] * aw[2 * i] + aw[2 * i + 1] * aw[2 * i + 1] + 1e-6f);
            // post filter
            var x = new float[LpcOrd + 1]; x[0] = ak[0]; var coeff = PostGamma; for (var i = 1; i <= LpcOrd; i++) { x[i] = ak[i] * coeff; coeff *= PostGamma; }
            var ww = new float[2 * (Fft / 2 + 1)]; Dft(x, LpcOrd + 1, ww);
            var rw = new float[Fft / 2];
            for (var i = 0; i < Fft / 2; i++) { var w2 = ww[2 * i] * ww[2 * i] + ww[2 * i + 1] * ww[2 * i + 1]; rw[i] = MathF.Sqrt(w2 * pw[i]); }
            float before = 1e-4f; for (var i = 0; i < Fft / 2; i++) before += pw[i];
            float after = 1e-4f;
            for (var i = 0; i < Fft / 2; i++) { var pfw = MathF.Pow(rw[i], PostBeta); pw[i] *= pfw * pfw; after += pw[i]; }
            var gain = before / after; gain *= energy;
            for (var i = 0; i < Fft / 2; i++) pw[i] *= gain;
            for (var i = 0; i < Fft / 8; i++) pw[i] *= 1.4f * 1.4f;                                   // 3 dB bass boost
            // magnitudes from P(w)
            var r = (float)(TwoPi / Fft);
            for (var m = 1; m <= model.L; m++)
            {
                var am = (int)((m - 0.5f) * model.Wo / r + 0.5f); var bm = (int)((m + 0.5f) * model.Wo / r + 0.5f);
                if (bm > Fft / 2) bm = Fft / 2;
                float em = 0; for (var i = am; i < bm; i++) em += pw[i];
                model.A[m] = MathF.Sqrt(em);
            }
        }

        private void SynthesiseOneFrame(short[] speech, int offset, Model model, float[] aw)
        {
            // phases: those of the synthesis filter 1/A excited by a pulse train (rule based, no phase information is sent)
            var r = (float)(TwoPi / Fft); var hre = new float[MaxAmp + 1]; var him = new float[MaxAmp + 1];
            for (var m = 1; m <= model.L; m++) { var b = (int)(m * model.Wo / r + 0.5f); hre[m] = aw[2 * b]; him[m] = -aw[2 * b + 1]; }
            _exPhase += model.Wo * Ns; _exPhase -= (float)TwoPi * MathF.Floor(_exPhase / (float)TwoPi + 0.5f);
            for (var m = 1; m <= model.L; m++)
            {
                float exr, exi;
                if (model.Voiced) { exr = MathF.Cos(_exPhase * m); exi = MathF.Sin(_exPhase * m); }
                else { var phi = (float)TwoPi * Rand() / 32767; exr = MathF.Cos(phi); exi = MathF.Sin(phi); }
                var ar = hre[m] * exr - him[m] * exi; var ai = him[m] * exr + hre[m] * exi;
                model.Phi[m] = MathF.Atan2(ai, ar + 1e-12f);
            }
            // background noise post filter: harmonics below the noise estimate get random phases
            float e = 1e-12f; for (var m = 1; m <= model.L; m++) e += model.A[m] * model.A[m];
            e = 10.0f * MathF.Log10(e / model.L);
            if (e < 40.0f && !model.Voiced) _bgEst = _bgEst * (1.0f - 0.1f) + e * 0.1f;
            var thresh = MathF.Exp(2.302585092994046f * ((_bgEst + 6.0f) / 20.0f));
            if (model.Voiced) for (var m = 1; m <= model.L; m++) if (model.A[m] < thresh) model.Phi[m] = (float)(TwoPi / 32767) * Rand();
            // synthesis by overlap-add
            for (var i = 0; i < Ns - 1; i++) _sn[i] = _sn[i + Ns];
            _sn[Ns - 1] = 0;
            var sre = new float[Fft / 2 + 1]; var sim = new float[Fft / 2 + 1];
            for (var l = 1; l <= model.L; l++)
            {
                var b = (int)(l * model.Wo * Fft / (float)TwoPi + 0.5f); if (b > Fft / 2 - 1) b = Fft / 2 - 1;
                sre[b] = model.A[l] * MathF.Cos(model.Phi[l]); sim[b] = model.A[l] * MathF.Sin(model.Phi[l]);
            }
            float Sw(int n) { double acc = 0; for (var k = 1; k < Fft / 2; k++) { if (sre[k] == 0 && sim[k] == 0) continue; var idx = (k * n) % Fft; acc += sre[k] * CosTab[idx] - sim[k] * SinTab[idx]; } return (float)(2 * acc); }
            for (var i = 0; i < Ns - 1; i++) _sn[i] += Sw(Fft - Ns + 1 + i) * _pn[i];
            for (var i = Ns - 1; i < 2 * Ns; i++) _sn[i] = Sw(i - (Ns - 1)) * _pn[i];
            // protection against loud bursts (bit errors)
            float max = 0; for (var i = 0; i < Ns; i++) if (_sn[i] > max) max = _sn[i];
            var over = max / 30000.0f;
            if (over > 1.0f) { var g = 1.0f / (over * over); for (var i = 0; i < Ns; i++) _sn[i] *= g; }
            for (var i = 0; i < Ns; i++) speech[offset + i] = _sn[i] > 32767f ? (short)32767 : _sn[i] < -32767f ? (short)-32767 : (short)_sn[i];
        }
    }
}
