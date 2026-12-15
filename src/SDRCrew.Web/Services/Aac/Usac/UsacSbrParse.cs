// eSBR bitstream: UsacSbrData of a single channel element (sbr_info, sbr_header, sbr_single_channel_element), envelope and noise floor decoding.
// After ISO/IEC 23003-3 7.5.2 / 5.? and Ittiam libxaac (decoder/ixheaacd_env_extr.c, ixheaacd_env_dec.c), Apache License 2.0,
// Copyright (c) 2018 Ittiam Systems Pvt. Ltd. See THIRD_PARTY_NOTICES.md.
using System;
using SDRCrew.Web.Services.Aac;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>MSB-first bit reader over a byte array; reading beyond the end yields zero bits and sets <see cref="Overrun"/>.</summary>
    internal sealed class UsacSbrBits
    {
        private readonly byte[] _b;
        public int Pos;
        public bool Overrun;
        public UsacSbrBits(byte[] b, int pos) { _b = b; Pos = pos; }
        public int Bit()
        {
            var p = Pos++;
            if ((p >> 3) >= _b.Length) { Overrun = true; return 0; }
            return (_b[p >> 3] >> (7 - (p & 7))) & 1;
        }
        public int Bits(int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | Bit(); return v; }
        public int Huffman(int[][] tree)
        {
            var index = 0;
            while (index >= 0) { index = tree[index][Bit()]; if (Overrun) return 0; }
            return index + 64;
        }
    }

    internal sealed partial class UsacSbrDecoder
    {
        private const int FixFix = 0, FixVar = 1, VarFix = 2, VarVar = 3;
        private const int MaxEnv = 8;

        /// <summary>Frame level SBR data, including the data kept from the previous frame.</summary>
        private sealed class Frame
        {
            public int FrameClass, NumEnv, TransientEnv, NumNoiseEnv;
            public readonly int[] Border = new int[MaxEnv + 1];
            public readonly int[] FreqRes = new int[MaxEnv];
            public readonly int[] NoiseBorder = new int[3];
            public readonly int[] DelCodDir = new int[MaxEnv];
            public readonly int[] DelCodDirNoise = new int[2];
            public readonly int[] InvfMode = new int[UsacSbrFreqBands.MaxNoiseCoeffs];
            public readonly int[] InvfModePrev = new int[UsacSbrFreqBands.MaxNoiseCoeffs];
            public readonly int[] EnvInt = new int[MaxEnv * UsacSbrFreqBands.MaxFreqCoeffs];
            public readonly float[] EnvFlt = new float[MaxEnv * UsacSbrFreqBands.MaxFreqCoeffs];
            public readonly int[] NoiseInt = new int[2 * UsacSbrFreqBands.MaxNoiseCoeffs];
            public readonly float[] NoiseFlt = new float[2 * UsacSbrFreqBands.MaxNoiseCoeffs];
            public readonly int[] AddHarm = new int[UsacSbrFreqBands.MaxFreqCoeffs];
            public readonly int[] InterTesMode = new int[MaxEnv];
            public int NumEnvSfac;
            public int AmpRes;
            public bool ResetFlag;
            // persistent decoder state kept with the frame (previous frame values)
            public readonly int[] SfbNrgPrev = new int[UsacSbrFreqBands.MaxFreqCoeffs];
            public readonly int[] PrevNoise = new int[UsacSbrFreqBands.MaxNoiseCoeffs];
            public readonly float[] BwArrayPrev = new float[6];
            public readonly sbyte[] HarmFlagPrev = new sbyte[64];
            public readonly float[][] EGain = NewMat(5), NoiseBuf = NewMat(5);
            public readonly int[][] LimTable = { new int[13], new int[13], new int[13], new int[13] };
            public readonly int[] GateMode = new int[4];
            public int NumPatches; public readonly int[] PatchStart = new int[7];
            public int HarmIndex, PhaseIndex;
            public int EnvShortFlagPrev;        // 0 at start (as in libxaac): the first envelope of the first frame has no noise addition
            public bool EsbrStartUp = true;
            public int PatchingMode, PrevPatchingMode;
            public int EndPosition = TimeSlots;
        }

        private static float[][] NewMat(int rows) { var a = new float[rows][]; for (var i = 0; i < rows; i++) a[i] = new float[64]; return a; }

        private Frame _fr = new Frame();

        private void InitState() { _fr = new Frame(); }

        /// <summary>Parses the SBR payload and derives envelope and noise values. Returns false if the data is unusable.</summary>
        private bool ParseAndDecode(byte[] au, int startBit, bool indep)
        {
            var r = new UsacSbrBits(au, startBit);
            if (!ReadHeader(r, indep)) return false;
            if (!_active) { LastError ??= "SBR not initialised (no header yet)"; return false; }
            if (!ReadSce(r, indep)) { LastError ??= "invalid SBR single channel element"; return false; }
            if (r.Overrun) { LastError = "SBR payload overrun"; return false; }
            DecodeEnvelopeData();
            DecodeNoiseData();
            SbrEndBit = r.Pos;
            return true;
        }

        private bool _infoPresent, _headerPresent;

        /// <summary>sbr_info() and sbr_header() (ISO/IEC 23003-3 table 17 style). Returns false on a fatal error.</summary>
        private bool ReadHeader(UsacSbrBits r, bool indep)
        {
            var prev = new UsacSbrHeader();
            if (_active) prev.CopyFrom(_hdr);
            bool infoPresent, headerPresent;
            if (indep) { infoPresent = true; headerPresent = true; }
            else
            {
                infoPresent = r.Bit() != 0;
                headerPresent = infoPresent && r.Bit() != 0;
            }
            if (infoPresent)
            {
                _hdr.AmpRes = r.Bit();
                _hdr.XoverBand = r.Bits(4);
                _hdr.PreProc = r.Bit();
                _hdr.PvcMode = _cfg.Pvc ? r.Bits(2) : 0;
                if (_hdr.PvcMode != 0) { LastError = "PVC is not supported"; return false; }
            }
            if (headerPresent)
            {
                var useDefault = r.Bit() != 0;
                if (useDefault)
                {
                    _hdr.StartFreq = _dflt.StartFreq; _hdr.StopFreq = _dflt.StopFreq; _hdr.FreqScale = _dflt.FreqScale; _hdr.AlterScale = _dflt.AlterScale;
                    _hdr.NoiseBands = _dflt.NoiseBands; _hdr.LimiterBands = _dflt.LimiterBands; _hdr.LimiterGains = _dflt.LimiterGains;
                    _hdr.InterpolFreq = _dflt.InterpolFreq; _hdr.SmoothingMode = _dflt.SmoothingMode;
                }
                else
                {
                    _hdr.StartFreq = r.Bits(4); _hdr.StopFreq = r.Bits(4);
                    var e1 = r.Bit() != 0; var e2 = r.Bit() != 0;
                    if (e1) { _hdr.FreqScale = r.Bits(2); _hdr.AlterScale = r.Bit(); _hdr.NoiseBands = r.Bits(2); }
                    else { _hdr.FreqScale = 2; _hdr.AlterScale = 1; _hdr.NoiseBands = 2; }
                    if (e2) { _hdr.LimiterBands = r.Bits(2); _hdr.LimiterGains = r.Bits(2); _hdr.InterpolFreq = r.Bit(); _hdr.SmoothingMode = r.Bit(); }
                    else { _hdr.LimiterBands = 2; _hdr.LimiterGains = 2; _hdr.InterpolFreq = 1; _hdr.SmoothingMode = 1; }
                }
            }
            _infoPresent = infoPresent; _headerPresent = headerPresent;
            return ApplyHeader(prev, infoPresent, headerPresent);
        }

        /// <summary>Takes over the header of the first channel of a pair (both channels share sbr_info and sbr_header).</summary>
        private bool AdoptHeader(UsacSbrDecoder first)
        {
            var prev = new UsacSbrHeader();
            if (_active) prev.CopyFrom(_hdr);
            _hdr.CopyFrom(first._hdr); _infoPresent = first._infoPresent; _headerPresent = first._headerPresent;
            return ApplyHeader(prev, _infoPresent, _headerPresent);
        }

        private bool ApplyHeader(UsacSbrHeader prev, bool infoPresent, bool headerPresent)
        {
            if (!headerPresent && !_active) { LastError = "no SBR header yet"; return true; }

            var reset = !_active || prev.StartFreq != _hdr.StartFreq || prev.StopFreq != _hdr.StopFreq || prev.XoverBand != _hdr.XoverBand ||
                        prev.FreqScale != _hdr.FreqScale || prev.AlterScale != _hdr.AlterScale || prev.NoiseBands != _hdr.NoiseBands;
            if (reset)
            {
                if (!_fb.Calculate(_hdr, _outRate, _usf4)) { LastError = "invalid SBR frequency parameters"; _active = false; return false; }
                _fr.ResetFlag = true;
                ResetSbrDec();
                _active = true;
            }
            return true;
        }

        /// <summary>ixheaacd_sbr_dec_reset: clears the part of the QMF history that changes meaning when the crossover moves.</summary>
        private void ResetSbrDec()
        {
            var opDelay = 6 + HfAdjOffset + (_usf4 ? 6 : 0);
            var start = _fb.QmfSbPrev; var stop = _fb.SubBandStart;
            for (var l = 0; l < HfAdjOffset; l++)
                for (var k = start; k < stop; k++) { QRe[l][k] = 0; QIm[l][k] = 0; }
            for (var l = HfAdjOffset; l < opDelay; l++)
                for (var k = start; k < stop; k++) { QRe[l][k] = 0; QIm[l][k] = 0; }
        }

        private static readonly int[] PointerBits = { 1, 2, 2, 3, 3, 3, 3 };

        /// <summary>sbr_grid(): time/frequency grid of the envelopes. Returns false if the grid is not valid.</summary>
        private bool ReadGrid(UsacSbrBits r)
        {
            var f = _fr;
            int numEnv;
            f.FrameClass = r.Bits(2);
            for (var i = 0; i < f.Border.Length; i++) f.Border[i] = 0;
            for (var i = 0; i < f.FreqRes.Length; i++) f.FreqRes[i] = 0;
            f.NoiseBorder[0] = f.NoiseBorder[1] = f.NoiseBorder[2] = 0;
            f.TransientEnv = -1;
            switch (f.FrameClass)
            {
                case FixFix:
                {
                    var temp = r.Bits(3);
                    var logEnv = (temp & 6) >> 1;
                    numEnv = 1 << logEnv;
                    var freqRes0 = temp & 1;
                    for (var i = 0; i <= numEnv; i++) f.Border[i] = i * (TimeSlots / numEnv);
                    for (var i = 0; i < numEnv; i++) f.FreqRes[i] = freqRes0;
                    f.NoiseBorder[0] = 0; f.NoiseBorder[1] = numEnv == 1 ? TimeSlots : TimeSlots / 2; f.NoiseBorder[2] = TimeSlots;
                    f.TransientEnv = -1;
                    break;
                }
                case FixVar:
                {
                    var varBord = r.Bits(4);
                    var numRel = varBord & 3; varBord >>= 2;
                    numEnv = numRel + 1;
                    f.Border[0] = 0;
                    var border = varBord + TimeSlots;
                    f.Border[numEnv] = border;
                    for (var k = numRel; k > 0; k--)
                    {
                        var t = r.Bits(2);
                        border -= (t << 1) + 2;
                        if (border < 0) border = 0;
                        f.Border[k] = border;
                    }
                    var pointer = r.Bits(PointerBits[numRel]);
                    if (pointer - (numRel + 1) > 0) return false;
                    for (var k = numRel; k >= 0; k--) f.FreqRes[k] = r.Bit();
                    f.TransientEnv = pointer != 0 ? numEnv + 1 - pointer : -1;
                    f.NoiseBorder[1] = (pointer == 0 || pointer == 1) ? f.Border[numRel] : f.Border[f.TransientEnv];
                    break;
                }
                case VarFix:
                {
                    var varBord = r.Bits(4);
                    var numRel = varBord & 3; varBord >>= 2;
                    numEnv = numRel + 1;
                    var border = varBord;
                    f.Border[0] = border;
                    int k;
                    for (k = 1; k <= numRel; k++)
                    {
                        var t = r.Bits(2);
                        border += (t << 1) + 2;
                        if (border > TimeSlots) border = TimeSlots;
                        f.Border[k] = border;
                    }
                    f.Border[k] = TimeSlots;
                    var pointer = r.Bits(PointerBits[numRel]);
                    if (pointer - (numRel + 1) > 0) return false;
                    f.TransientEnv = (pointer == 0 || pointer == 1) ? -1 : pointer - 1;
                    for (k = 0; k <= numRel; k++) f.FreqRes[k] = r.Bit();
                    switch (pointer)
                    {
                        case 0: f.NoiseBorder[1] = f.Border[1]; break;
                        case 1: f.NoiseBorder[1] = f.Border[numRel]; break;
                        default: f.NoiseBorder[1] = f.Border[f.TransientEnv]; break;
                    }
                    break;
                }
                default:    // VARVAR
                {
                    var v = r.Bits(2 * 2 + 2 * 2 - 0 + 0);                 // abs_bord_lead(2) abs_bord_trail(2) num_rel_lead(2) num_rel_trail(2)
                    var absLead = v >> 6;
                    var absTrail = ((v & 0x30) >> 4) + TimeSlots;
                    var numRelTrail = (v & 0xc) >> 2;
                    var numRelLead = v & 3;
                    numEnv = numRelTrail + numRelLead + 1;
                    var border = absLead;
                    f.Border[0] = border;
                    for (var k = 1; k <= numRelTrail; k++)
                    {
                        var t = r.Bits(2);
                        border += (t << 1) + 2;
                        f.Border[k] = border;
                    }
                    border = absTrail;
                    var i = numEnv;
                    f.Border[i] = border;
                    for (var k = 0; k < numRelLead; k++)
                    {
                        var t = r.Bits(2);
                        border -= (t << 1) + 2;
                        i--;
                        f.Border[i] = border;
                    }
                    var pointer = r.Bits(PointerBits[numRelTrail + numRelLead]);
                    if (pointer - (numRelTrail + numRelLead + 1) > 0) return false;
                    f.TransientEnv = pointer != 0 ? numEnv + 1 - pointer : -1;
                    for (var k = 0; k < numEnv; k++) f.FreqRes[k] = r.Bit();
                    f.NoiseBorder[0] = absLead;
                    if (numEnv == 1) f.NoiseBorder[1] = absTrail;
                    else
                    {
                        f.NoiseBorder[1] = (pointer == 0 || pointer == 1) ? f.Border[numEnv - 1] : f.Border[f.TransientEnv];
                        f.NoiseBorder[2] = absTrail;
                    }
                    break;
                }
            }
            f.NumEnv = numEnv;
            f.NumNoiseEnv = numEnv == 1 ? 1 : 2;
            if (f.FrameClass == VarFix || f.FrameClass == FixVar)
            {
                f.NoiseBorder[0] = f.Border[0];
                f.NoiseBorder[f.NumNoiseEnv] = f.Border[numEnv];
            }
            return ValidateGrid();
        }

        private bool ValidateGrid()
        {
            var f = _fr;
            var numEnv = f.NumEnv; var numNoise = f.NumNoiseEnv;
            if (numEnv < 1 || numEnv > MaxEnv) return false;
            if (numNoise > 2) return false;
            var start = f.Border[0]; var end = f.Border[numEnv];
            if (f.TransientEnv > numEnv) return false;
            var startN = f.NoiseBorder[0]; var endN = f.NoiseBorder[numNoise];
            if (start < 0 || start >= end) return false;
            if (start > 3) return false;                      // SBR_OV_SLOTS
            if (end < TimeSlots) return false;
            if (end > TimeSlots + 3) return false;
            for (var i = 0; i < numEnv; i++) if (f.Border[i] > f.Border[i + 1]) return false;
            if (numEnv == 1 && numNoise > 1) return false;
            if (start != startN || end != endN) return false;
            for (var i = 0; i < numNoise; i++)
            {
                var sn = f.NoiseBorder[i];
                var j = 0;
                for (; j < numEnv; j++) if (f.Border[j] == sn) break;
                if (j == numEnv) return false;
            }
            return true;
        }

        /// <summary>sbr_single_channel_element() of the USAC SBR data.</summary>
        private bool ReadSce(UsacSbrBits r, bool indep)
        {
            var f = _fr;
            if (!ReadGrid(r)) { LastError = "invalid SBR time/frequency grid"; return false; }
            if (r.Overrun) { LastError = "SBR payload too short (grid)"; return false; }

            // delta coding directions
            var numEnv = f.NumEnv; var numNoise = f.NumNoiseEnv;
            f.DelCodDir[0] = indep ? 0 : r.Bit();
            for (var i = 1; i < numEnv; i++) f.DelCodDir[i] = r.Bit();
            f.DelCodDirNoise[0] = indep ? 0 : r.Bit();
            for (var i = 1; i < numNoise; i++) f.DelCodDirNoise[i] = r.Bit();

            // inverse filtering modes
            for (var i = 0; i < _fb.NumNf; i++)
            {
                f.InvfModePrev[i] = f.InvfMode[i];
                f.InvfMode[i] = r.Bits(2);
            }

            // envelope
            var ampRes = _hdr.AmpRes;
            if (f.FrameClass == FixFix && numEnv == 1) ampRes = 0;
            f.AmpRes = ampRes;
            f.NumEnvSfac = 0;
            var noBand = new int[MaxEnv];
            for (var i = 0; i < numEnv; i++) { noBand[i] = _fb.NumBands(f.FreqRes[i]); f.NumEnvSfac += noBand[i]; }
            if (f.NumEnvSfac > MaxEnv * UsacSbrFreqBands.MaxFreqCoeffs) return false;
            int[][] hT, hF;
            int startBits;
            if (ampRes == 1) { hT = SbrHuffmanTables.T_HUFFMAN_ENV_3_0DB; hF = SbrHuffmanTables.F_HUFFMAN_ENV_3_0DB; startBits = 6; }
            else { hT = SbrHuffmanTables.T_HUFFMAN_ENV_1_5DB; hF = SbrHuffmanTables.F_HUFFMAN_ENV_1_5DB; startBits = 7; }
            ReadDeltaData(r, f.DelCodDir, f.EnvInt, f.EnvFlt, noBand, numEnv, startBits, hT, hF, true);

            // noise floor
            var nbn = new int[2]; nbn[0] = nbn[1] = _fb.NumNf;
            ReadDeltaData(r, f.DelCodDirNoise, f.NoiseInt, f.NoiseFlt, nbn, numNoise, 5, SbrHuffmanTables.T_HUFFMAN_NOISE_3_0DB, SbrHuffmanTables.F_HUFFMAN_ENV_3_0DB, false);

            // additional sinusoids
            Array.Clear(f.AddHarm, 0, f.AddHarm.Length);
            if (r.Bit() != 0)
                for (var i = 0; i < _fb.NumHi; i++) f.AddHarm[i] = r.Bit();
            if (r.Overrun) { LastError = "SBR payload too short"; return false; }
            return true;
        }

        private void ReadDeltaData(UsacSbrBits r, int[] dir, int[] vals, float[] fvals, int[] noBand, int num, int startBits, int[][] hT, int[][] hF, bool envelope, int shift = 0)
        {
            var offset = 0;
            for (var j = 0; j < num; j++)
            {
                var d = dir[j];
                if (d == 0)
                {
                    vals[offset] = r.Bits(startBits) << shift;
                    fvals[offset] = vals[offset];
                }
                var h = d == 0 ? hF : hT;
                for (var i = 1 - d; i < noBand[j]; i++)
                {
                    var delta = r.Huffman(h) << shift;
                    vals[offset + i] = delta;
                    fvals[offset + i] = delta;
                }
                if (envelope)
                {
                    _fr.InterTesMode[j] = 0;
                    if (_cfg.InterTes)
                    {
                        if (r.Bit() != 0) _fr.InterTesMode[j] = r.Bits(2);
                    }
                }
                offset += noBand[j];
            }
        }

        // ------------------------------------------------------------------------------------------------------------------------------------
        // envelope / noise floor decoding (delta decoding relative to the previous frame, dequantisation)

        private void MapResEnergy(int curr, int offset, int index, int res)
        {
            var prev = _fr.SfbNrgPrev;
            if (res == 0)
            {
                if (index < offset) prev[index] = curr;
                else
                {
                    var i2 = index + index - offset;
                    prev[i2] = curr; prev[i2 + 1] = curr;
                }
            }
            else prev[index] = curr;
        }

        private void DecodeEnvelopeData(bool dequantize = true)
        {
            var f = _fr; var fb = _fb;
            var prev = f.SfbNrgPrev;
            var offset = (fb.NumLo << 1) - fb.NumHi;
            var p = 0;
            for (var i = 0; i < f.NumEnv; i++)
            {
                var dir = f.DelCodDir[i]; var res = f.FreqRes[i];
                var numSf = fb.NumBands(res);
                if (dir == 0)
                {
                    MapResEnergy(f.EnvInt[p], offset, 0, res);
                    f.EnvFlt[p] = f.EnvInt[p];
                    p++;
                    for (var band = 1; band < numSf; band++)
                    {
                        f.EnvInt[p] = f.EnvInt[p] + f.EnvInt[p - 1];
                        MapResEnergy(f.EnvInt[p], offset, band, res);
                        f.EnvFlt[p] = f.EnvInt[p];
                        p++;
                    }
                }
                else if (res == 0)
                {
                    var tar = Math.Min(offset, numSf);
                    int band;
                    for (band = 0; band < tar; band++)
                    {
                        f.EnvInt[p] += prev[band];
                        prev[band] = f.EnvInt[p];
                        f.EnvFlt[p] = f.EnvInt[p];
                        p++;
                    }
                    for (; band < numSf; band++)
                    {
                        var i2 = band < offset ? band : (band << 1) - offset;
                        var t = f.EnvInt[p] + prev[i2];
                        prev[i2] = t; prev[i2 + 1] = t;
                        f.EnvInt[p] = t; f.EnvFlt[p] = t;
                        p++;
                    }
                }
                else
                {
                    for (var band = 0; band < numSf; band++)
                    {
                        f.EnvInt[p] += prev[band];
                        prev[band] = f.EnvInt[p];
                        f.EnvFlt[p] = f.EnvInt[p];
                        p++;
                    }
                }
            }
            if (dequantize) DequantizeEnvelope();
        }

        /// <summary>Dequantisation of an uncoupled channel: E = 64 * 2^(value * a), a = 0.5 (1.5 dB) or 1 (3 dB).</summary>
        private void DequantizeEnvelope()
        {
            var f = _fr;
            var a = f.AmpRes == 0 ? 0.5f : 1.0f;
            for (var i = 0; i < f.NumEnvSfac; i++) f.EnvFlt[i] = (float)(Math.Pow(2, f.EnvFlt[i] * a) * 64);
        }

        private void DecodeNoiseData(bool dequantize = true)
        {
            var f = _fr; var nnf = _fb.NumNf;
            var noise = f.NoiseInt;
            // first noise envelope
            if (f.DelCodDirNoise[0] == 0)
            {
                for (var i = 1; i < nnf; i++) noise[i] += noise[i - 1];
            }
            else
            {
                for (var i = 0; i < nnf; i++) noise[i] += f.PrevNoise[i];
            }
            if (f.NumNoiseEnv > 1)
            {
                if (f.DelCodDirNoise[1] == 0)
                {
                    for (var i = 1; i < nnf; i++) noise[nnf + i] += noise[nnf + i - 1];
                }
                else
                {
                    for (var i = 0; i < nnf; i++) noise[nnf + i] += noise[i];
                }
            }
            var total = nnf * f.NumNoiseEnv;
            for (var i = 0; i < total; i++)
            {
                if (noise[i] > 35) noise[i] = 35;
                else if (noise[i] < 0) noise[i] = 0;
            }
            for (var i = 0; i < nnf; i++) f.PrevNoise[i] = noise[(f.NumNoiseEnv - 1) * nnf + i];
            if (dequantize) for (var i = 0; i < total; i++) f.NoiseFlt[i] = (float)Math.Pow(2.0f, 6.0f - noise[i]);
        }
    }
}
