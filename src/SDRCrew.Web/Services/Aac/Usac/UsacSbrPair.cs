// eSBR of a channel pair element (sbr_channel_pair_element of the USAC SBR data): two channel decoders that share the header, with optional level/balance coupling of the envelopes.
// After ISO/IEC 23003-3 and Ittiam libxaac (decoder/ixheaacd_env_extr.c ixheaacd_sbr_read_cpe, ixheaacd_env_dec.c coupling), Apache License 2.0,
// Copyright (c) 2018 Ittiam Systems Pvt. Ltd. See THIRD_PARTY_NOTICES.md.
using System;

namespace SDRCrew.Web.Services.Aac.Usac
{
    internal sealed partial class UsacSbrDecoder
    {
        /// <summary>True if the last channel pair used level/balance coupling.</summary>
        internal bool Coupled => _coupled;
        private bool _coupled, _balance;       // coupling_mode of this channel: LEVEL (first channel) or BAL (second channel)

        private void ReadDtdf(UsacSbrBits r, bool indep)
        {
            var f = _fr; var numEnv = f.NumEnv; var numNoise = f.NumNoiseEnv;
            f.DelCodDir[0] = indep ? 0 : r.Bit();
            for (var i = 1; i < numEnv; i++) f.DelCodDir[i] = r.Bit();
            f.DelCodDirNoise[0] = indep ? 0 : r.Bit();
            for (var i = 1; i < numNoise; i++) f.DelCodDirNoise[i] = r.Bit();
        }

        private void ReadInvfModes(UsacSbrBits r)
        {
            var f = _fr;
            for (var i = 0; i < _fb.NumNf; i++) { f.InvfModePrev[i] = f.InvfMode[i]; f.InvfMode[i] = r.Bits(2); }
        }

        private bool ReadEnvelopeValues(UsacSbrBits r)
        {
            var f = _fr; var numEnv = f.NumEnv;
            var ampRes = _hdr.AmpRes;
            if (f.FrameClass == FixFix && numEnv == 1) ampRes = 0;
            f.AmpRes = ampRes; f.NumEnvSfac = 0;
            var noBand = new int[MaxEnv];
            for (var i = 0; i < numEnv; i++) { noBand[i] = _fb.NumBands(f.FreqRes[i]); f.NumEnvSfac += noBand[i]; }
            if (f.NumEnvSfac > MaxEnv * UsacSbrFreqBands.MaxFreqCoeffs) return false;
            int[][] hT, hF; int startBits;
            if (_balance)
            {
                if (ampRes == 1) { hT = SbrHuffmanTables.T_HUFFMAN_ENV_BAL_3_0DB; hF = SbrHuffmanTables.F_HUFFMAN_ENV_BAL_3_0DB; startBits = 5; }
                else { hT = SbrHuffmanTables.T_HUFFMAN_ENV_BAL_1_5DB; hF = SbrHuffmanTables.F_HUFFMAN_ENV_BAL_1_5DB; startBits = 6; }
            }
            else if (ampRes == 1) { hT = SbrHuffmanTables.T_HUFFMAN_ENV_3_0DB; hF = SbrHuffmanTables.F_HUFFMAN_ENV_3_0DB; startBits = 6; }
            else { hT = SbrHuffmanTables.T_HUFFMAN_ENV_1_5DB; hF = SbrHuffmanTables.F_HUFFMAN_ENV_1_5DB; startBits = 7; }
            ReadDeltaData(r, f.DelCodDir, f.EnvInt, f.EnvFlt, noBand, numEnv, startBits, hT, hF, true, _balance ? 1 : 0);
            return true;
        }

        private void ReadNoiseValues(UsacSbrBits r)
        {
            var f = _fr; var nbn = new int[2]; nbn[0] = nbn[1] = _fb.NumNf;
            if (_balance) ReadDeltaData(r, f.DelCodDirNoise, f.NoiseInt, f.NoiseFlt, nbn, f.NumNoiseEnv, 5, SbrHuffmanTables.T_HUFFMAN_NOISE_BAL_3_0DB, SbrHuffmanTables.F_HUFFMAN_ENV_BAL_3_0DB, false, 1);
            else ReadDeltaData(r, f.DelCodDirNoise, f.NoiseInt, f.NoiseFlt, nbn, f.NumNoiseEnv, 5, SbrHuffmanTables.T_HUFFMAN_NOISE_3_0DB, SbrHuffmanTables.F_HUFFMAN_ENV_3_0DB, false);
        }

        private void ReadHarmonics(UsacSbrBits r)
        {
            Array.Clear(_fr.AddHarm, 0, _fr.AddHarm.Length);
            if (r.Bit() != 0) for (var i = 0; i < _fb.NumHi; i++) _fr.AddHarm[i] = r.Bit();
        }

        private void CopyGridFrom(UsacSbrDecoder o)
        {
            var f = _fr; var g = o._fr;
            f.FrameClass = g.FrameClass; f.NumEnv = g.NumEnv; f.TransientEnv = g.TransientEnv; f.NumNoiseEnv = g.NumNoiseEnv;
            Array.Copy(g.Border, f.Border, f.Border.Length); Array.Copy(g.FreqRes, f.FreqRes, f.FreqRes.Length); Array.Copy(g.NoiseBorder, f.NoiseBorder, f.NoiseBorder.Length);
        }

        /// <summary>Parses the SBR data of a channel pair (header, grids, envelopes, noise floors, sinusoids) into the two channel decoders and derives the envelope values.</summary>
        private static bool ParsePair(UsacSbrDecoder a, UsacSbrDecoder b, byte[] au, int startBit, bool indep)
        {
            var r = new UsacSbrBits(au, startBit);
            if (!a.ReadHeader(r, indep)) return false;
            if (!b.AdoptHeader(a)) { a.LastError = b.LastError; return false; }
            if (!a._active || !b._active) { a.LastError ??= "SBR not initialised (no header yet)"; return false; }

            var coupling = r.Bit() != 0;
            a._coupled = b._coupled = coupling; a._balance = false; b._balance = coupling;

            if (!a.ReadGrid(r)) { a.LastError = "invalid SBR time/frequency grid"; return false; }
            if (coupling) b.CopyGridFrom(a);
            else if (!b.ReadGrid(r)) { a.LastError = "invalid SBR time/frequency grid"; return false; }
            if (r.Overrun) { a.LastError = "SBR payload too short (grid)"; return false; }

            a.ReadDtdf(r, indep); b.ReadDtdf(r, indep);
            if (coupling)
            {
                for (var i = 0; i < a._fb.NumNf; i++)
                {
                    a._fr.InvfModePrev[i] = a._fr.InvfMode[i]; b._fr.InvfModePrev[i] = b._fr.InvfMode[i];
                    a._fr.InvfMode[i] = r.Bits(2); b._fr.InvfMode[i] = a._fr.InvfMode[i];
                }
                if (!a.ReadEnvelopeValues(r)) return false;
                a.ReadNoiseValues(r);
                if (!b.ReadEnvelopeValues(r)) return false;
                b.ReadNoiseValues(r);
            }
            else
            {
                a.ReadInvfModes(r); b.ReadInvfModes(r);
                if (!a.ReadEnvelopeValues(r)) return false;
                if (!b.ReadEnvelopeValues(r)) return false;
                a.ReadNoiseValues(r); b.ReadNoiseValues(r);
            }
            a.ReadHarmonics(r); b.ReadHarmonics(r);
            if (r.Overrun) { a.LastError = "SBR payload overrun"; return false; }

            a.DecodeEnvelopeData(!coupling); a.DecodeNoiseData(!coupling);
            b.DecodeEnvelopeData(!coupling); b.DecodeNoiseData(!coupling);
            if (coupling) DequantizeCoupled(a, b);
            a.SbrEndBit = r.Pos;
            return true;
        }

        /// <summary>Level/balance decoding: the first channel carries the level, the second the balance (ixheaacd_sbr_env_dequant_coup).</summary>
        private static void DequantizeCoupled(UsacSbrDecoder a, UsacSbrDecoder b)
        {
            var fa = a._fr; var fb = b._fr;
            var ampRes = fa.AmpRes; var pan = ampRes == 0 ? 24.0 : 12.0; var ac = ampRes == 0 ? 0.5 : 1.0;
            for (var i = 0; i < fa.NumEnvSfac; i++)
            {
                double l = fa.EnvFlt[i], rr = fb.EnvFlt[i];
                fa.EnvFlt[i] = (float)(64 * (Math.Pow(2, l * ac + 1) / (1 + Math.Pow(2, (pan - rr) * ac))));
                fb.EnvFlt[i] = (float)(64 * (Math.Pow(2, l * ac + 1) / (1 + Math.Pow(2, (rr - pan) * ac))));
            }
            var num = a._fb.NumNf * fa.NumNoiseEnv;
            for (var i = 0; i < num; i++)
            {
                double l = fa.NoiseInt[i], rr = fb.NoiseInt[i];
                fa.NoiseFlt[i] = (float)(Math.Pow(2, 6 - l + 1) / (1 + Math.Pow(2, 12 - rr)));
                fb.NoiseFlt[i] = (float)(Math.Pow(2, 6 - l + 1) / (1 + Math.Pow(2, rr - 12)));
            }
        }

        /// <summary>First part of the decoding of a channel pair: parses the SBR data of the access unit and shifts the overlap rows of both channels.</summary>
        internal static void BeginPair(UsacSbrDecoder a, UsacSbrDecoder b, byte[] au, int sbrStartBit)
        {
            var indep = au.Length > 0 && (au[0] & 0x80) != 0;
            a.LastError = null; b.LastError = null; a.LastFrameSbr = b.LastFrameSbr = false; a.SbrEndBit = b.SbrEndBit = -1;
            var parsed = false;
            if (a.Unsupported == null && b.Unsupported == null)
            {
                try { parsed = ParsePair(a, b, au, sbrStartBit, indep); }
                catch (Exception ex) when (ex is IndexOutOfRangeException || ex is InvalidOperationException) { parsed = false; a.LastError ??= "SBR payload overrun"; }
            }
            else a.LastError = a.Unsupported ?? b.Unsupported;
            a.AfterParse(parsed); b.AfterParse(parsed);
        }
    }
}
