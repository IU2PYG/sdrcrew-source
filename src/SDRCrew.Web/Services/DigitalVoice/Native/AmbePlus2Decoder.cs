using System;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Decoder of the AMBE+2 3600x2450 half-rate vocoder used by DMR, NXDN (half rate) and YSF: a 72-bit frame in, 160 samples of 8 kHz audio out (20 ms).
    /// This is a C# port of the algorithms of the mbelib project (https://github.com/szechyjs/mbelib, ISC licence, copyright (C) 2010 mbelib Author; the licence notice is in MbeTables.cs):
    /// error correction (Golay), de-scrambling, parameter decoding (pitch, voiced/unvoiced decisions, spectral amplitudes) and multi-band-excitation speech synthesis.
    /// The vocoder is not defined by any ETSI standard: it follows the reverse-engineered description. The noise used for the unvoiced bands comes from our own generator,
    /// so the audio is not sample-identical to mbelib's (which uses the C library's rand()).
    /// </summary>
    public sealed partial class AmbePlus2Decoder
    {
        private sealed class Parms
        {
            public float W0; public int L, K; public readonly int[] Vl = new int[58]; public readonly float[] Ml = new float[58], Log2Ml = new float[58], Phil = new float[58], Psil = new float[58];    // one spare element: the interpolation reads index L+1 (mbelib reads the next struct member there)
            public float Gamma; public int Repeat;
            public void CopyFrom(Parms o)
            {
                W0 = o.W0; L = o.L; K = o.K; Gamma = o.Gamma; Repeat = o.Repeat; Ml[0] = 0;
                Array.Copy(o.Ml, Ml, 57); Array.Copy(o.Vl, Vl, 57); Array.Copy(o.Log2Ml, Log2Ml, 57); Array.Copy(o.Phil, Phil, 57); Array.Copy(o.Psil, Psil, 57);
            }
        }

        private readonly Parms _cur = new(), _prev = new(), _prevEnhanced = new();
        private uint _rng = 0x1234ABCDu;
        public int UvQuality { get; set; } = 3;
        /// <summary>When true (default) erased frames are repeated with a fade-out for up to <see cref="MaxRepeat"/> frames, and <see cref="Conceal"/> can fill frames that were never received. False = the original mbelib behaviour (3 repeats, then a hard cut).</summary>
        public bool ConcealErasures { get; set; } = true;
        public int MaxRepeat => ConcealErasures ? 6 : 3;

        /// <summary>Audio for a frame that was never received (its burst was missed): the previous frame repeated and faded. Returns 160 silent samples once the fade is over.</summary>
        public short[] Conceal()
        {
            _cur.CopyFrom(_prev); _cur.Repeat = _prev.Repeat + 1; LastStatus = 5; LastErrors = 0;
            var audio = new float[160];
            if (_cur.Repeat <= MaxRepeat && _cur.L > 0)
            {
                for (var l = 1; l <= _cur.L && l < 58; l++) _cur.Ml[l] *= 0.75f;
                _prev.CopyFrom(_cur); SpectralAmpEnhance(_cur); Synthesize(audio, _cur, _prevEnhanced); _prevEnhanced.CopyFrom(_cur);
            }
            var pcm = new short[160];
            for (var i = 0; i < 160; i++) { var a = 7 * audio[i]; pcm[i] = (short)Math.Clamp(a, -32760, 32760); }
            return pcm;
        }
        /// <summary>Errors corrected in the last frame (Golay), as reported by the first two codewords.</summary>
        public int LastErrors { get; private set; }
        /// <summary>Last frame: 0 normal, 2 erasure, 3 tone, 4 too many errors (previous frame repeated).</summary>
        public int LastStatus { get; private set; }

        public AmbePlus2Decoder() { InitParms(); }

        private void InitParms()
        {
            _prev.W0 = 0.09378f; _prev.L = 30; _prev.K = 10; _prev.Gamma = 0;
            for (var l = 0; l <= 56; l++) { _prev.Ml[l] = 0; _prev.Vl[l] = 0; _prev.Log2Ml[l] = 0; _prev.Phil[l] = 0; _prev.Psil[l] = MathF.PI / 2; }
            _prev.Repeat = 0; _cur.CopyFrom(_prev); _prevEnhanced.CopyFrom(_prev);
        }

        // ---- DMR frame arrangement: the 72 bits of a vocoder frame (36 dibits as sent) are spread over four codewords c0..c3 (24, 23, 11 and 14 bits)
        private static readonly int[] RW = { 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 2, 0, 2, 0, 2, 0, 2, 0, 2, 0, 2, 0, 2 };
        private static readonly int[] RX = { 23, 10, 22, 9, 21, 8, 20, 7, 19, 6, 18, 5, 17, 4, 16, 3, 15, 2, 14, 1, 13, 0, 12, 10, 11, 9, 10, 8, 9, 7, 8, 6, 7, 5, 6, 4 };
        private static readonly int[] RY = { 0, 2, 0, 2, 0, 2, 0, 2, 0, 3, 0, 3, 1, 3, 1, 3, 1, 3, 1, 3, 1, 3, 1, 3, 1, 3, 1, 3, 1, 3, 1, 3, 1, 3, 1, 3 };
        private static readonly int[] RZ = { 5, 3, 4, 2, 3, 1, 2, 0, 1, 13, 0, 12, 22, 11, 21, 10, 20, 9, 19, 8, 18, 7, 17, 6, 16, 5, 15, 4, 14, 3, 13, 2, 12, 1, 11, 0 };

        /// <summary>The 72 bits of a DMR vocoder frame (in the order they are sent) -> the four codewords.</summary>
        public static byte[,] Deinterleave(ReadOnlySpan<byte> bits72)
        {
            var f = new byte[4, 24];
            for (var i = 0; i < 36; i++) { f[RW[i], RX[i]] = bits72[2 * i]; f[RY[i], RZ[i]] = bits72[2 * i + 1]; }
            return f;
        }

        // ---- Golay (23,12) with the table of mbelib
        private static int GolayBlock(int block23)
        {
            var mask = 0x400000; var expected = 0;
            for (var i = 0; i < 12; i++) { if ((block23 & mask) != 0) expected ^= MbeTables.GolayGenerator[i]; mask >>= 1; }
            var syndrome = expected ^ (block23 & 0x7ff);
            return (block23 >> 11) ^ MbeTables.GolayMatrix[syndrome];
        }

        /// <summary>Corrects a Golay (23,12) word in place (bit 0 = first element); returns the number of corrected information bits.</summary>
        private static int Golay2312(byte[] word23)
        {
            var block = 0; for (var i = 22; i >= 0; i--) block = (block << 1) + word23[i];
            var data = GolayBlock(block);
            var errs = 0;
            for (var i = 22; i >= 11; i--) { var b = (byte)((data & 2048) >> 11); data <<= 1; if (word23[i] != b) errs++; word23[i] = b; }
            return errs;
        }

        /// <summary>Decodes one frame of 72 bits (as sent) and returns 160 samples (8 kHz, 16 bit).</summary>
        public short[] Decode(ReadOnlySpan<byte> bits72) => DecodeMatrix(Deinterleave(bits72));

        /// <summary>Same, from the four codewords already laid out (P25 phase 2 has its own interleaver). The matrix is corrected in place.</summary>
        public short[] DecodeMatrix(byte[,] fr)
        {
            // c0: Golay (23,12) on elements 1..23 (element 0 is the overall parity)
            var w = new byte[23]; for (var j = 0; j < 23; j++) w[j] = fr[0, j + 1];
            var errs = Golay2312(w); for (var j = 0; j < 23; j++) fr[0, j + 1] = w[j];
            // de-scramble c1 with a sequence seeded by the 12 information bits of c0
            uint foo = 0; for (var i = 23; i >= 12; i--) { foo <<= 1; foo |= fr[0, i]; }
            var pr = new uint[24]; pr[0] = 16 * foo;
            for (var i = 1; i < 24; i++) pr[i] = (173 * pr[i - 1] + 13849) & 0xFFFF;
            for (var i = 1; i < 24; i++) pr[i] /= 32768;
            var k = 1; for (var j = 22; j >= 0; j--) { fr[1, j] ^= (byte)pr[k]; k++; }
            var errs2 = errs;
            // the 49 data bits: c0 information, corrected c1 information, c2 and c3 as sent
            var d = new byte[49]; var n = 0;
            for (var j = 23; j > 11; j--) d[n++] = fr[0, j];
            var g = new byte[23]; for (var j = 0; j < 23; j++) g[j] = fr[1, j];
            errs2 += Golay2312(g);
            for (var j = 22; j > 10; j--) d[n++] = g[j];
            for (var j = 10; j >= 0; j--) d[n++] = fr[2, j];
            for (var j = 13; j >= 0; j--) d[n++] = fr[3, j];
            LastErrors = errs2;
            return Process(d, errs2);
        }

        private short[] Process(byte[] ambeD, int errs2, bool dstar = false)
        {
            var bad = DecodeParms(ambeD, dstar);
            var audio = new float[160];
            if (bad == 2 && ConcealErasures) { _cur.CopyFrom(_prev); _cur.Repeat++; LastStatus = 2; bad = 0; }   // erasure frame: repeated like a damaged one
            else if (bad == 2) { _cur.Repeat = 0; LastStatus = 2; }
            else if (bad == 3) { _cur.Repeat = 0; LastStatus = 3; }
            else if (errs2 > 3) { _cur.CopyFrom(_prev); _cur.Repeat++; LastStatus = 4; }
            else { _cur.Repeat = 0; LastStatus = 0; }

            if (bad == 0)
            {
                if (_cur.Repeat <= MaxRepeat)
                {
                    if (ConcealErasures && _cur.Repeat > 0) for (var l = 1; l <= _cur.L && l < 58; l++) _cur.Ml[l] *= 0.75f;   // fade out while the frames are repeated, instead of a hard cut
                    _prev.CopyFrom(_cur);
                    SpectralAmpEnhance(_cur);
                    Synthesize(audio, _cur, _prevEnhanced);
                    _prevEnhanced.CopyFrom(_cur);
                }
                else InitParms();                        // too many repeated frames: silence and restart
            }
            else InitParms();
            var pcm = new short[160];
            for (var i = 0; i < 160; i++) { var a = 7 * audio[i]; if (a > 32760) a = 32760; else if (a < -32760) a = -32760; pcm[i] = (short)a; }
            return pcm;
        }

        private int DecodeParms(byte[] d, bool dstar = false)
        {
            _cur.Repeat = _prev.Repeat;
            var b0 = dstar ? (d[0] << 6) | (d[1] << 5) | (d[2] << 4) | (d[3] << 3) | (d[4] << 2) | (d[5] << 1) | d[48] : (d[0] << 6) | (d[1] << 5) | (d[2] << 4) | (d[3] << 3) | (d[37] << 2) | (d[38] << 1) | d[39];
            var silence = false; float f0 = 0; int L;
            if (dstar) { if ((b0 & 0x7E) == 0x7E) return 3; }          // tone frame of the D-STAR vocoder
            else if (b0 >= 120 && b0 <= 123) return 2;                  // erasure
            if (!dstar && (b0 == 124 || b0 == 125))                                // silence
            {
                silence = true; _cur.W0 = 2 * MathF.PI / 32; f0 = 1f / 32; L = 14; _cur.L = 14;
                for (var l = 1; l <= L; l++) _cur.Vl[l] = 0;
            }
            else if (!dstar && (b0 == 126 || b0 == 127)) return 3;     // tone
            if (!silence) { f0 = dstar ? MathF.Pow(2, -4.311767578125f - 2.1336e-2f * (b0 + 0.5f)) : MbeTables.W0[b0]; _cur.W0 = f0 * 2 * MathF.PI; }
            var unvc = 0.2046f / MathF.Sqrt(_cur.W0);
            if (!silence) { L = (int)(dstar ? MbeTablesPlus.LTable[b0] : MbeTables.LTable[b0]); _cur.L = L; } else L = 14;

            var b1 = dstar ? (d[38] << 3) | (d[39] << 2) | (d[40] << 1) | d[41] : (d[4] << 4) | (d[5] << 3) | (d[6] << 2) | (d[7] << 1) | d[35];
            for (var l = 1; l <= L; l++)
            {
                var jl = (int)(l * 16.0f * f0);
                if (!silence) _cur.Vl[l] = dstar ? MbeTablesPlus.Vuv[b1 * 8 + jl] : MbeTables.Vuv[b1 * 8 + jl];
            }

            var b2 = dstar ? (d[6] << 5) | (d[7] << 4) | (d[8] << 3) | (d[9] << 2) | (d[42] << 1) | d[43] : (d[8] << 4) | (d[9] << 3) | (d[10] << 2) | (d[11] << 1) | d[36];
            _cur.Gamma = (dstar ? MbeTablesPlus.Dg[b2] : MbeTables.Dg[b2]) + 0.5f * _prev.Gamma;

            var gm = new float[9];
            var b3 = dstar ? (d[10] << 8) | (d[11] << 7) | (d[12] << 6) | (d[13] << 5) | (d[14] << 4) | (d[15] << 3) | (d[16] << 2) | (d[44] << 1) | d[45] : (d[12] << 8) | (d[13] << 7) | (d[14] << 6) | (d[15] << 5) | (d[16] << 4) | (d[17] << 3) | (d[18] << 2) | (d[19] << 1) | d[40];
            var p24 = dstar ? MbeTablesPlus.Prba24 : MbeTables.Prba24; var p58 = dstar ? MbeTablesPlus.Prba58 : MbeTables.Prba58;
            gm[2] = p24[b3 * 3]; gm[3] = p24[b3 * 3 + 1]; gm[4] = p24[b3 * 3 + 2];
            var b4 = dstar ? (d[17] << 6) | (d[18] << 5) | (d[19] << 4) | (d[20] << 3) | (d[21] << 2) | (d[46] << 1) | d[47] : (d[20] << 6) | (d[21] << 5) | (d[22] << 4) | (d[23] << 3) | (d[41] << 2) | (d[42] << 1) | d[43];
            gm[5] = p58[b4 * 4]; gm[6] = p58[b4 * 4 + 1]; gm[7] = p58[b4 * 4 + 2]; gm[8] = p58[b4 * 4 + 3];

            var ri = new float[9];
            for (var i = 1; i <= 8; i++)
            {
                float sum = 0;
                for (var m = 1; m <= 8; m++) { var am = m == 1 ? 1 : 2; sum += am * gm[m] * MathF.Cos(MathF.PI * (m - 1) * (i - 0.5f) / 8); }
                ri[i] = sum;
            }
            var cik = new float[5, 18];
            var rconst = 1f / (2 * MathF.Sqrt(2));
            cik[1, 1] = 0.5f * (ri[1] + ri[2]); cik[1, 2] = rconst * (ri[1] - ri[2]);
            cik[2, 1] = 0.5f * (ri[3] + ri[4]); cik[2, 2] = rconst * (ri[3] - ri[4]);
            cik[3, 1] = 0.5f * (ri[5] + ri[6]); cik[3, 2] = rconst * (ri[5] - ri[6]);
            cik[4, 1] = 0.5f * (ri[7] + ri[8]); cik[4, 2] = rconst * (ri[7] - ri[8]);

            var b5 = dstar ? (d[22] << 3) | (d[23] << 2) | (d[25] << 1) | d[26] : (d[24] << 4) | (d[25] << 3) | (d[26] << 2) | (d[27] << 1) | d[44];
            var b6 = dstar ? (d[27] << 3) | (d[28] << 2) | (d[29] << 1) | d[30] : (d[28] << 3) | (d[29] << 2) | (d[30] << 1) | d[45];
            var b7 = dstar ? (d[31] << 3) | (d[32] << 2) | (d[33] << 1) | d[34] : (d[31] << 3) | (d[32] << 2) | (d[33] << 1) | d[46];
            var b8 = dstar ? (d[35] << 3) | (d[36] << 2) | (d[37] << 1) : (d[34] << 2) | (d[47] << 1) | d[48];
            var ji = new int[5]; for (var i = 1; i <= 4; i++) ji[i] = (dstar ? MbeTablesPlus.Lmprbl : MbeTables.Lmprbl)[L * 4 + i - 1];
            var tabs = dstar ? new[] { null!, MbeTablesPlus.Hoc5, MbeTablesPlus.Hoc6, MbeTablesPlus.Hoc7, MbeTablesPlus.Hoc8 } : new[] { null!, MbeTables.Hoc5, MbeTables.Hoc6, MbeTables.Hoc7, MbeTables.Hoc8 }; var sel = new[] { 0, b5, b6, b7, b8 };
            for (var i = 1; i <= 4; i++)
                for (var k = 3; k <= ji[i]; k++) cik[i, k] = k > 6 ? 0 : tabs[i][sel[i] * 4 + k - 3];

            var tl = new float[58]; var ll = 1;
            for (var i = 1; i <= 4; i++)
            {
                var jj = ji[i];
                for (var j = 1; j <= jj; j++)
                {
                    float sum = 0;
                    for (var k = 1; k <= jj; k++) { var ak = k == 1 ? 1 : 2; sum += ak * cik[i, k] * MathF.Cos(MathF.PI * (k - 1) * (j - 0.5f) / jj); }
                    tl[ll] = sum; ll++;
                }
            }

            if (_cur.L > _prev.L)
                for (var l = _prev.L + 1; l <= _cur.L; l++) { _prev.Ml[l] = _prev.Ml[_prev.L]; _prev.Log2Ml[l] = _prev.Log2Ml[_prev.L]; }
            _prev.Log2Ml[0] = _prev.Log2Ml[1]; _prev.Ml[0] = _prev.Ml[1];

            var flokl = new float[58]; var intkl = new int[58]; var deltal = new float[58]; float sum43 = 0;
            for (var l = 1; l <= _cur.L; l++)
            {
                flokl[l] = (float)_prev.L / _cur.L * l; intkl[l] = (int)flokl[l]; deltal[l] = flokl[l] - intkl[l];
                sum43 += (1 - deltal[l]) * _prev.Log2Ml[intkl[l]] + deltal[l] * _prev.Log2Ml[intkl[l] + 1];
            }
            sum43 = 0.65f / _cur.L * sum43;
            float sum42 = 0; for (var l = 1; l <= _cur.L; l++) sum42 += tl[l];
            sum42 /= _cur.L;
            var bigGamma = _cur.Gamma - 0.5f * (MathF.Log(_cur.L) / MathF.Log(2)) - sum42;
            for (var l = 1; l <= _cur.L; l++)
            {
                var c1 = 0.65f * (1 - deltal[l]) * _prev.Log2Ml[intkl[l]]; var c2 = 0.65f * deltal[l] * _prev.Log2Ml[intkl[l] + 1];
                _cur.Log2Ml[l] = tl[l] + c1 + c2 - sum43 + bigGamma;
                _cur.Ml[l] = _cur.Vl[l] == 1 ? MathF.Exp(0.693f * _cur.Log2Ml[l]) : unvc * MathF.Exp(0.693f * _cur.Log2Ml[l]);
            }
            return 0;
        }

        private static void SpectralAmpEnhance(Parms p)
        {
            float rm0 = 0, rm1 = 0;
            for (var l = 1; l <= p.L; l++) { rm0 += p.Ml[l] * p.Ml[l]; rm1 += p.Ml[l] * p.Ml[l] * MathF.Cos(p.W0 * l); }
            var r2m0 = rm0 * rm0; var r2m1 = rm1 * rm1; var wl = new float[57];
            for (var l = 1; l <= p.L; l++)
            {
                if (p.Ml[l] == 0) continue;
                wl[l] = MathF.Sqrt(p.Ml[l]) * MathF.Pow(0.96f * MathF.PI * ((r2m0 + r2m1) - 2 * rm0 * rm1 * MathF.Cos(p.W0 * l)) / (p.W0 * rm0 * (r2m0 - r2m1)), 0.25f);
                if (8 * l <= p.L) { }
                else if (wl[l] > 1.2f) p.Ml[l] = 1.2f * p.Ml[l];
                else if (wl[l] < 0.5f) p.Ml[l] = 0.5f * p.Ml[l];
                else p.Ml[l] = wl[l] * p.Ml[l];
            }
            float sum = 0; for (var l = 1; l <= p.L; l++) { var m = Math.Abs(p.Ml[l]); sum += m * m; }
            var gamma = sum == 0 ? 1f : MathF.Sqrt(rm0 / sum);
            for (var l = 1; l <= p.L; l++) p.Ml[l] = gamma * p.Ml[l];
        }

        private float Rand() { _rng ^= _rng << 13; _rng ^= _rng >> 17; _rng ^= _rng << 5; return (_rng & 0xFFFFFF) / (float)0xFFFFFF; }
        private float RandPhase() => Rand() * (MathF.PI * 2) - MathF.PI;

        private void Synthesize(float[] ss, Parms cur, Parms prev)
        {
            const int N = 160; var uvq = UvQuality;
            var uvthreshold = 2700f * MathF.PI / 4000f; var uvsine = 1.3591409f * MathF.E; var uvrand = 2.0f;
            var logUvq = uvq == 1 ? 1f / MathF.E : MathF.Log(uvq) / uvq;
            var uvstep = 1f / uvq; var qfactor = logUvq; var uvoffset = uvstep * (uvq - 1) / 2;
            var numUv = 0; for (var l = 1; l <= cur.L; l++) if (cur.Vl[l] == 0) numUv++;
            var cw0 = cur.W0; var pw0 = prev.W0;
            Array.Clear(ss);
            int maxl;
            if (cur.L > prev.L) { maxl = cur.L; for (var l = prev.L + 1; l <= maxl; l++) { prev.Ml[l] = 0; prev.Vl[l] = 1; } }
            else { maxl = prev.L; for (var l = cur.L + 1; l <= maxl; l++) { cur.Ml[l] = 0; cur.Vl[l] = 1; } }
            for (var l = 1; l <= 56; l++)
            {
                cur.Psil[l] = prev.Psil[l] + (pw0 + cw0) * (l * N / 2f);
                cur.Phil[l] = l <= cur.L / 4 ? cur.Psil[l] : cur.Psil[l] + numUv * RandPhase() / cur.L;
            }
            var rphase = new float[64]; var rphase2 = new float[64];
            for (var l = 1; l <= maxl; l++)
            {
                var cw0l = cw0 * l; var pw0l = pw0 * l;
                if (cur.Vl[l] == 0 && prev.Vl[l] == 1)
                {
                    for (var i = 0; i < uvq; i++) rphase[i] = RandPhase();
                    for (var n = 0; n < N; n++)
                    {
                        var c1 = Mbe.Ws(n + N) * prev.Ml[l] * MathF.Cos(pw0l * n + prev.Phil[l]); float c3 = 0;
                        for (var i = 0; i < uvq; i++) { c3 += MathF.Cos(cw0 * n * (l + i * uvstep - uvoffset) + rphase[i]); if (cw0l > uvthreshold) c3 += (cw0l - uvthreshold) * uvrand * Rand(); }
                        c3 = c3 * uvsine * Mbe.Ws(n) * cur.Ml[l] * qfactor;
                        ss[n] += c1 + c3;
                    }
                }
                else if (cur.Vl[l] == 1 && prev.Vl[l] == 0)
                {
                    for (var i = 0; i < uvq; i++) rphase[i] = RandPhase();
                    for (var n = 0; n < N; n++)
                    {
                        var c1 = Mbe.Ws(n) * cur.Ml[l] * MathF.Cos(cw0l * (n - N) + cur.Phil[l]); float c3 = 0;
                        for (var i = 0; i < uvq; i++) { c3 += MathF.Cos(pw0 * n * (l + i * uvstep - uvoffset) + rphase[i]); if (pw0l > uvthreshold) c3 += (pw0l - uvthreshold) * uvrand * Rand(); }
                        c3 = c3 * uvsine * Mbe.Ws(n + N) * prev.Ml[l] * qfactor;
                        ss[n] += c1 + c3;
                    }
                }
                else if (cur.Vl[l] == 1 || prev.Vl[l] == 1)
                {
                    for (var n = 0; n < N; n++)
                    {
                        var c1 = Mbe.Ws(n + N) * prev.Ml[l] * MathF.Cos(pw0l * n + prev.Phil[l]);
                        var c2 = Mbe.Ws(n) * cur.Ml[l] * MathF.Cos(cw0l * (n - N) + cur.Phil[l]);
                        ss[n] += c1 + c2;
                    }
                }
                else
                {
                    for (var i = 0; i < uvq; i++) rphase[i] = RandPhase();
                    for (var i = 0; i < uvq; i++) rphase2[i] = RandPhase();
                    for (var n = 0; n < N; n++)
                    {
                        float c3 = 0;
                        for (var i = 0; i < uvq; i++) { c3 += MathF.Cos(pw0 * n * (l + i * uvstep - uvoffset) + rphase[i]); if (pw0l > uvthreshold) c3 += (pw0l - uvthreshold) * uvrand * Rand(); }
                        c3 = c3 * uvsine * Mbe.Ws(n + N) * prev.Ml[l] * qfactor;
                        float c4 = 0;
                        for (var i = 0; i < uvq; i++) { c4 += MathF.Cos(cw0 * n * (l + i * uvstep - uvoffset) + rphase2[i]); if (cw0l > uvthreshold) c4 += (cw0l - uvthreshold) * uvrand * Rand(); }
                        c4 = c4 * uvsine * Mbe.Ws(n) * cur.Ml[l] * qfactor;
                        ss[n] += c3 + c4;
                    }
                }
            }
        }

        private static class Mbe { public static float Ws(int i) => MbeTables.Ws[i]; }
    }
}
