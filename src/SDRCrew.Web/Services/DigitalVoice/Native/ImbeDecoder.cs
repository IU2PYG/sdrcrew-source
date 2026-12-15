using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Decoder of the IMBE 7200x4400 vocoder of P25 phase 1: a 144-bit frame (as taken from an LDU, already deinterleaved into the code vectors c0..c7) in, 160 samples of 8 kHz audio out.
    /// C# port of the algorithms of mbelib (https://github.com/szechyjs/mbelib, ISC licence, copyright (C) 2010 mbelib Author; the licence notice is in MbeTables.cs); the speech
    /// synthesis is shared with <see cref="AmbePlus2Decoder"/>. The original warns that executables derived from it may be covered by patents.
    /// </summary>
    public sealed class ImbeDecoder
    {
        private readonly AmbePlus2Decoder _core = new();
        public int LastErrors { get; private set; }
        /// <summary>0 normal, 1 invalid parameters or too many errors (previous frame repeated), 4 repeated too often (silence).</summary>
        public int LastStatus => _core.LastStatus;

        /// <summary>The 144 frame bits in transmission order after the P25 deinterleave: c0 (23), c1 (23), c2 (23), c3 (23), c4 (15), c5 (15), c6 (15), c7 (7), each most significant bit first.</summary>
        public short[] Decode(ReadOnlySpan<byte> cw144)
        {
            var c = new byte[8][];
            var sizes = new[] { 23, 23, 23, 23, 15, 15, 15, 7 }; var at = 0;
            for (var i = 0; i < 8; i++) { c[i] = new byte[sizes[i]]; for (var j = 0; j < sizes[i]; j++) c[i][sizes[i] - 1 - j] = cw144[at++]; }   // element j = bit j of the word (j = size-1 is the first one sent)
            // c0: Golay (23,12)
            var errs = Golay(c[0]);
            // pseudo-random demodulation seeded with the 12 information bits of c0
            uint foo = 0; for (var i = 22; i >= 11; i--) { foo <<= 1; foo |= c[0][i]; }
            var pr = new uint[115]; pr[0] = 16 * foo;
            for (var i = 1; i < 115; i++) pr[i] = (173 * pr[i - 1] + 13849) & 0xFFFF;
            for (var i = 1; i < 115; i++) pr[i] /= 32768;
            var k = 1;
            for (var i = 1; i < 4; i++) for (var j = 22; j >= 0; j--) { c[i][j] ^= (byte)pr[k]; k++; }
            for (var i = 4; i < 7; i++) for (var j = 14; j >= 0; j--) { c[i][j] ^= (byte)pr[k]; k++; }
            var errs2 = errs;
            var d = new byte[88]; var n = 0;
            for (var j = 22; j > 10; j--) d[n++] = c[0][j];
            for (var i = 1; i < 4; i++) { errs2 += Golay(c[i]); for (var j = 22; j > 10; j--) d[n++] = c[i][j]; }
            for (var i = 4; i < 7; i++) { errs2 += Hamming(c[i]); for (var j = 14; j >= 4; j--) d[n++] = c[i][j]; }
            for (var j = 6; j >= 0; j--) d[n++] = c[7][j];
            LastErrors = errs2;
            return _core.ProcessImbe(d, errs2);
        }

        /// <summary>The IMBE 7100x4400 frame of ProVoice: seven code vectors, element j = bit j of the word, as deinterleaved by <see cref="EdacsReceiver"/>. Ported from mbelib (ISC).</summary>
        public short[] Decode7100(byte[][] c)
        {
            // c0: shortened Golay (19 bits used, element 0 spare)
            var word = new byte[23]; Array.Copy(c[0], 1, word, 0, 18);
            var errs = Golay(word); Array.Copy(word, 0, c[0], 1, 18);
            var seed = 0u; for (var i = 18; i > 11; i--) seed = (seed << 1) | c[0][i];
            var pr = new uint[101]; pr[0] = 16 * seed;
            for (var i = 1; i < 101; i++) pr[i] = (173 * pr[i - 1] + 13849) & 0xFFFF;
            for (var i = 1; i < 101; i++) pr[i] /= 32768;
            var k = 1;
            for (var j = 23; j >= 0; j--) c[1][j] ^= (byte)pr[k++];
            for (var i = 2; i < 4; i++) for (var j = 22; j >= 0; j--) c[i][j] ^= (byte)pr[k++];
            for (var i = 4; i < 6; i++) for (var j = 14; j >= 0; j--) c[i][j] ^= (byte)pr[k++];
            var errs2 = errs; var d = new byte[88]; var n = 0;
            for (var j = 18; j > 11; j--) d[n++] = c[0][j];
            Array.Copy(c[1], 1, word, 0, 23); errs2 += Golay(word); for (var j = 22; j > 10; j--) d[n++] = word[j];
            for (var i = 2; i < 4; i++) { errs2 += Golay(c[i]); for (var j = 22; j > 10; j--) d[n++] = c[i][j]; }
            for (var i = 4; i < 6; i++) { errs2 += Hamming(c[i], Hamming7100); for (var j = 14; j >= 4; j--) d[n++] = c[i][j]; }
            for (var j = 22; j >= 0; j--) d[n++] = c[6][j];
            LastErrors = errs2;
            return _core.ProcessImbe(Convert7100(d), errs2);
        }

        private static readonly int[] Hamming7100 = { 0x7ac8, 0x3d64, 0x1eb2, 0x7591 };

        // rearranges the 88 information bits of a 7100 frame into the order of the 7200 frame
        internal static byte[] Convert7100(byte[] d)
        {
            var b0 = 0; foreach (var bit in new[] { 1, 2, 3, 4, 5, 6, 86, 87 }) b0 = (b0 << 1) | d[bit];
            var w0 = 4 * MathF.PI / (b0 + 39.5f);
            var l = (int)(0.9254f * (int)(MathF.PI / w0 + 0.25f));
            var kk = Math.Clamp(l < 37 ? (int)((l + 2) / 3f) : 12, 0, 12);
            var o = new byte[88];
            o[87] = d[0]; o[48 + kk] = d[42]; o[49 + kk] = d[43];
            for (var i = 0; i < kk; i++) o[48 + i] = d[44 + i];
            for (int j = 0, k = 1; j < 87;)
            {
                o[j] = d[k];
                if (++j == 48) j += kk + 2;
                if (++k == 42) k += kk + 2;
            }
            return o;
        }

        private static int Golay(byte[] w23)
        {
            var block = 0; for (var i = 22; i >= 0; i--) block = (block << 1) + w23[i];
            var mask = 0x400000; var expected = 0;
            for (var i = 0; i < 12; i++) { if ((block & mask) != 0) expected ^= MbeTables.GolayGenerator[i]; mask >>= 1; }
            var syndrome = expected ^ (block & 0x7ff);
            var data = (block >> 11) ^ MbeTables.GolayMatrix[syndrome];
            var errs = 0;
            for (var i = 22; i >= 11; i--) { var b = (byte)((data & 2048) >> 11); data <<= 1; if (w23[i] != b) errs++; w23[i] = b; }
            return errs;
        }

        private static int Hamming(byte[] w15) => Hamming(w15, MbeTables.HammingGenerator);

        private static int Hamming(byte[] w15, IReadOnlyList<int> generator)
        {
            var block = 0; for (var i = 14; i >= 0; i--) { block <<= 1; block |= w15[i]; }
            var syndrome = 0;
            for (var i = 0; i < 4; i++)
            {
                syndrome <<= 1; var s = block & generator[i]; var p = 0; while (s != 0) { p ^= s & 1; s >>= 1; }
                syndrome |= p;
            }
            var errs = 0;
            if (syndrome > 0) { errs = 1; block ^= MbeTables.HammingMatrix[syndrome]; }
            for (var i = 14; i >= 0; i--) { w15[i] = (byte)((block & 0x4000) >> 14); block <<= 1; }
            return errs;
        }
    }

    public sealed partial class AmbePlus2Decoder
    {
        internal short[] ProcessImbe(byte[] d, int errs2)
        {
            var bad = DecodeImbeParms(d);
            var audio = new float[160];
            if (bad || errs2 > 5) { _cur.CopyFrom(_prev); _cur.Repeat++; LastStatus = 1; }
            else { _cur.Repeat = 0; LastStatus = 0; }
            if (_cur.Repeat <= 3)
            {
                _prev.CopyFrom(_cur); SpectralAmpEnhance(_cur); Synthesize(audio, _cur, _prevEnhanced); _prevEnhanced.CopyFrom(_cur);
            }
            else { InitParms(); LastStatus = 4; }
            var pcm = new short[160];
            for (var i = 0; i < 160; i++) { var a = 7 * audio[i]; if (a > 32760) a = 32760; else if (a < -32760) a = -32760; pcm[i] = (short)a; }
            return pcm;
        }

        // returns true when the parameters are invalid (the previous frame is then repeated)
        private bool DecodeImbeParms(byte[] d)
        {
            _cur.Repeat = _prev.Repeat;
            var b0 = (d[0] << 7) | (d[1] << 6) | (d[2] << 5) | (d[3] << 4) | (d[4] << 3) | (d[5] << 2) | (d[85] << 1) | d[86];
            if (b0 > 207) return true;                                         // 216..219 silence, others invalid
            _cur.W0 = 4 * MathF.PI / (b0 + 39.5f);
            var L = (int)(0.9254f * (int)(MathF.PI / _cur.W0 + 0.25f));
            if (L > 56 || L < 9) return true;
            _cur.L = L; var L9 = L - 9;
            var K = L < 37 ? (int)((L + 2) / 3f) : 12; _cur.K = K;

            var bb = new int[58, 12];
            for (var i = 6; i < 85; i++) bb[MbeImbeTables.Bo[(L9 * 79 + i - 6) * 2], MbeImbeTables.Bo[(L9 * 79 + i - 6) * 2 + 1]] = d[i];

            var j = 1; var kk = K - 1;
            for (var i = 1; i <= L; i++)
            {
                _cur.Vl[i] = bb[1, kk];
                if (j == 3) { j = 1; if (kk > 0) kk--; else kk = 0; } else j++;
            }

            var b2 = (bb[2, 5] << 5) | (bb[2, 4] << 4) | (bb[2, 3] << 3) | (bb[2, 2] << 2) | (bb[2, 1] << 1) | bb[2, 0];
            var gm = new float[7]; gm[1] = MbeImbeTables.B2[b2];
            for (var i = 2; i < 7; i++)
            {
                var bits = (int)MbeImbeTables.Ba[(L9 * 5 + i - 2) * 2]; var step = MbeImbeTables.Ba[(L9 * 5 + i - 2) * 2 + 1];
                var bm = 0; for (var q = bits - 1; q >= 0; q--) bm = (bm << 1) | bb[i + 1, q];
                gm[i] = step * (bm - MathF.Pow(2, bits - 1) + 0.5f);
            }
            var ri = new float[7];
            for (var i = 1; i <= 6; i++)
            {
                float sum = 0;
                for (var m = 1; m <= 6; m++) { var am = m == 1 ? 1 : 2; sum += am * gm[m] * MathF.Cos(MathF.PI * (m - 1) * (i - 0.5f) / 6); }
                ri[i] = sum;
            }
            var cik = new float[7, 12]; var mi = 8;
            for (var i = 1; i <= 6; i++)
            {
                cik[i, 1] = ri[i];
                for (var k = 2; k <= MbeImbeTables.ImbeJi[L9 * 6 + i - 1]; k++)
                {
                    var Bm = MbeImbeTables.Hoba[L9 * 50 + mi - 8];
                    if (Bm == 0) cik[i, k] = 0;
                    else
                    {
                        var bm = 0; for (var b = Bm - 1; b >= 0; b--) bm = (bm << 1) | bb[mi, b];
                        cik[i, k] = MbeImbeTables.QuantStep[Bm - 1] * MbeImbeTables.StandDev[k - 2] * ((bm - MathF.Pow(2, Bm - 1)) + 0.5f);
                    }
                    mi++;
                }
            }
            var tl = new float[58]; var l1 = 1;
            for (var i = 1; i <= 6; i++)
            {
                var ji = MbeImbeTables.ImbeJi[L9 * 6 + i - 1];
                for (var jj = 1; jj <= ji; jj++)
                {
                    float sum = 0;
                    for (var k = 1; k <= ji; k++) { var ak = k == 1 ? 1 : 2; sum += ak * cik[i, k] * MathF.Cos(MathF.PI * (k - 1) * (jj - 0.5f) / ji); }
                    tl[l1++] = sum;
                }
            }

            float rho = _cur.L <= 15 ? 0.4f : _cur.L <= 24 ? 0.03f * _cur.L - 0.05f : 0.7f;
            if (_cur.L > _prev.L) for (var l = _prev.L + 1; l <= _cur.L; l++) { _prev.Ml[l] = _prev.Ml[_prev.L]; _prev.Log2Ml[l] = _prev.Log2Ml[_prev.L]; }
            var flokl = new float[58]; var intkl = new int[58]; var deltal = new float[58]; float sum77 = 0;
            for (var l = 1; l <= _cur.L; l++)
            {
                flokl[l] = (float)_prev.L / _cur.L * l; intkl[l] = (int)flokl[l]; deltal[l] = flokl[l] - intkl[l];
                sum77 += (1 - deltal[l]) * _prev.Log2Ml[intkl[l]] + deltal[l] * _prev.Log2Ml[intkl[l] + 1];
            }
            sum77 = rho / _cur.L * sum77;
            for (var l = 1; l <= _cur.L; l++)
            {
                var c1 = rho * (1 - deltal[l]) * _prev.Log2Ml[intkl[l]]; var c2 = rho * deltal[l] * _prev.Log2Ml[intkl[l] + 1];
                _cur.Log2Ml[l] = tl[l] + c1 + c2 - sum77;
                _cur.Ml[l] = MathF.Pow(2, _cur.Log2Ml[l]);
            }
            return false;
        }
    }
}
