// MPEG Surround 2-1-2 (MPS212) parametric stereo of USAC / xHE-AAC (ISO/IEC 23003-3 clause 7.11): one core channel plus CLD/ICC/IPD side data -> two channels.
// Written in C# after the ISO algorithm and following the structure of Ittiam libxaac (decoder/ixheaacd_mps_*.c), Apache License 2.0,
// Copyright (c) 2018 Ittiam Systems Pvt. Ltd. See THIRD_PARTY_NOTICES.md. Tables in UsacMpsTables.cs come from the same source.
// Supported: stereoConfigIndex 1 (no residual), phase coding (IPD/OPD), transient steering decorrelator (TSD), one or more parameter sets.
// Not applied: parameter smoothing (high-rate mode) and the STP / GES temporal shaping tools; their side data is ignored.
using System;
using SDRCrew.Web.Services.Drm;

namespace SDRCrew.Web.Services.Aac.Usac
{
    internal sealed class UsacMps212
    {
        private const int MaxBands = 28, MaxSets = 9;
        private static readonly int[] FreqResBands = { 0, 28, 20, 14, 10, 7, 5, 4 };
        private static readonly int[] Stride = { 1, 2, 5, 28 };
        private static readonly float[] ClipGain = { 1.0f, 1.189207f, 1.414213f, 1.681792f, 2.0f, 2.378414f, 2.828427f, 4.0f };
        private static readonly int[] TsdBits64 = { 6, 11, 16, 20, 23, 27, 30, 33, 35, 38, 40, 42, 44, 46, 48, 49, 51, 52, 53, 55, 56, 57, 58, 58, 59, 60, 60, 60, 61, 61, 61, 61 };
        private static readonly int[] TsdBits32 = { 5, 9, 13, 16, 18, 20, 22, 24, 25, 26, 27, 28, 29, 29, 30, 30 };
        private static readonly double[] IpdDequant = BuildIpd();
        private static double[] BuildIpd() { var t = new double[16]; for (var i = 0; i < 16; i++) t[i] = i * Math.PI / 8; return t; }

        public readonly int TimeSlots, QmfBands, HybBands, ParamBands, NumBandsIpd;
        private readonly bool _highRate; private readonly int _tempShape, _phaseCoding; private readonly double _inputGain;
        private readonly int[] _hybToBand;

        // ---- bit stream state ----
        private readonly int[][] _last = { new int[MaxBands], new int[MaxBands], new int[MaxBands] };        // cmp_*_idx_prev
        private readonly int[][] _idxPre = { new int[MaxBands], new int[MaxBands], new int[MaxBands] };     // cld_idx_pre / icc_idx_pre / ipd_idx_prev
        private readonly int[] _coarsePrev = new int[3];
        private readonly int[][] _mode = { new int[MaxSets], new int[MaxSets], new int[MaxSets] };
        private readonly int[][] _coarse = { new int[MaxSets], new int[MaxSets], new int[MaxSets] };
        private readonly int[][] _strideIdx = { new int[MaxSets], new int[MaxSets], new int[MaxSets] };
        private readonly int[][][] _cmp = new int[3][][];
        private readonly int[][][] _idx = new int[3][][];
        private int _numSets = 1, _numSetsPrev = 1;
        private readonly int[] _paramSlots = new int[MaxSets], _slotDiff = new int[MaxSets];
        private int _independent, _phaseMode, _opdSmoothing; private bool _extFrame;
        private bool _tsd; private readonly bool[] _tsdSep; private readonly int[] _tsdPhase;
        private bool _frameValid;
        public int LastEndBit { get; private set; }
        public void Invalidate() { _frameValid = false; }

        // ---- matrices (per parameter set and band) and their predecessors ----
        private readonly double[][][] _r = new double[MaxSets][][], _d = new double[MaxSets][][];        // [set][band][row] direct (col 0) and decorrelated (col 1) gains
        private readonly double[][] _phL = new double[MaxSets][], _phR = new double[MaxSets][];
        private readonly double[][] _prevR, _prevD; private readonly double[] _prevPhL = new double[MaxBands], _prevPhR = new double[MaxBands];
        private readonly double[] _smoothL = new double[MaxBands], _smoothR = new double[MaxBands];

        // ---- signal state ----
        private readonly double[][] _lfRe = new double[3][], _lfIm = new double[3][];       // 12 slots of history per low QMF band
        private readonly int[] _delay; private readonly double[][] _dlyRe, _dlyIm;           // decorrelator delay lines
        private readonly double[][] _apRe, _apIm; private readonly double[][] _apNum, _apDen;
        private readonly double[] _smIn = new double[MaxBands], _smOut = new double[MaxBands];
        private readonly int _hfDelay;

        public UsacMps212(DrmXheaacConfig cfg, int timeSlots, int qmfBands, int hfDelaySlots = 0)
        {
            if (cfg.BsFreqRes < 1 || cfg.BsFreqRes > 7) throw new NotSupportedException("MPS212 band resolution");
            if (cfg.StereoConfigIndex != 1) throw new NotSupportedException("MPS212 with residual coding");
            TimeSlots = timeSlots; QmfBands = qmfBands; HybBands = qmfBands - 3 + 10; ParamBands = FreqResBands[cfg.BsFreqRes];
            _highRate = cfg.BsHighRateMode != 0; _tempShape = cfg.BsTempShapeConfig; _phaseCoding = cfg.BsPhaseCoding; _hfDelay = hfDelaySlots;
            _inputGain = ClipGain[cfg.BsFixedGainDmx & 7]; _hybToBand = UsacMpsTables.HybToBand[ParamBands];
            if (cfg.OttBandsPhasePresent) NumBandsIpd = cfg.BsOttBandsPhase;
            else NumBandsIpd = ParamBands switch { 4 or 5 => 2, 7 => 3, 10 => 5, 14 => 7, _ => 10 };
            if (NumBandsIpd > MaxBands) throw new NotSupportedException("MPS212 phase bands");
            for (var t = 0; t < 3; t++) { _cmp[t] = new int[MaxSets][]; _idx[t] = new int[MaxSets][]; for (var s = 0; s < MaxSets; s++) { _cmp[t][s] = new int[MaxBands]; _idx[t][s] = new int[MaxBands]; } }
            for (var s = 0; s < MaxSets; s++) { _r[s] = new double[MaxBands][]; _d[s] = new double[MaxBands][]; for (var b = 0; b < MaxBands; b++) { _r[s][b] = new double[2]; _d[s][b] = new double[2]; } _phL[s] = new double[MaxBands]; _phR[s] = new double[MaxBands]; }
            _prevR = new double[MaxBands][]; _prevD = new double[MaxBands][]; for (var b = 0; b < MaxBands; b++) { _prevR[b] = new double[2]; _prevD[b] = new double[2]; }
            _tsdSep = new bool[timeSlots]; _tsdPhase = new int[timeSlots];
            for (var k = 0; k < 3; k++) { _lfRe[k] = new double[12]; _lfIm[k] = new double[12]; }
            _delay = new int[HybBands]; _dlyRe = new double[HybBands][]; _dlyIm = new double[HybBands][]; _apRe = new double[HybBands][]; _apIm = new double[HybBands][]; _apNum = new double[HybBands][]; _apDen = new double[HybBands][];
            for (var i = 0; i < HybBands; i++)
            {
                var qm = i < 6 ? 0 : i < 8 ? 1 : i < 10 ? 2 : i - 7; var rb = 0; int[] split = { 3, 15, 24, 65 };
                while (rb < 3 && qm >= split[rb] - 1) rb++;
                _delay[i] = new[] { 11, 10, 5, 2 }[rb]; _dlyRe[i] = new double[_delay[i]]; _dlyIm[i] = new double[_delay[i]];
                _apNum[i] = Num[rb]; _apDen[i] = Den[rb]; _apRe[i] = new double[Num[rb].Length]; _apIm[i] = new double[Num[rb].Length];
            }
        }

        private static readonly double[][] Num =
        {
            new[] { 0.089800, 0.128058, -0.356362, 0.122672, 0.033343, 0.000599, -0.115077, -0.173641, -0.256828, -0.314818, 1.000000 },
            new[] { -0.122100, -0.016264, 0.045768, 0.064218, -0.126111, 0.123204, -0.088940, -0.287137, 1.000000 },
            new[] { 0.035700, -0.032633, 0.129403, 1.000000 },
            new[] { -0.013000, 0.034742, 1.000000 },
        };
        private static readonly double[][] Den =
        {
            new[] { 1.000000, -0.314818, -0.256828, -0.173641, -0.115077, 0.000599, 0.033343, 0.122672, -0.356362, 0.128058, 0.089800 },
            new[] { 1.000000, -0.287137, -0.088940, 0.123204, -0.126111, 0.064218, 0.045768, -0.016264, -0.122100 },
            new[] { 1.000000, 0.129403, -0.032633, 0.035700 },
            new[] { 1.000000, 0.034742, -0.013000 },
        };

        // =================================================== bit stream ===================================================

        /// <summary>Parses Mps212Data starting at <paramref name="startBit"/> of the access unit. Returns false when the data is not usable.</summary>
        public bool Parse(byte[] au, int startBit, bool independent)
        {
            _frameValid = false; var r = new UsacSbrBits(au, startBit);
            _numSetsPrev = _numSets;
            int frameType;
            if (_highRate) { frameType = r.Bit(); _numSets = r.Bits(3) + 1; } else { frameType = 0; _numSets = 1; }
            var bitsSlot = TimeSlots == 32 ? 5 : TimeSlots == 64 ? 6 : 0;
            if (frameType != 0)
            {
                var prev = -1;
                for (var i = 0; i < _numSets; i++) { _paramSlots[i] = r.Bits(bitsSlot); if (prev >= _paramSlots[i] || _paramSlots[i] >= TimeSlots) return false; prev = _paramSlots[i]; }
            }
            else for (var i = 0; i < _numSets; i++) _paramSlots[i] = ((TimeSlots * (i + 1) + _numSets - 1) / _numSets) - 1;
            _independent = independent ? 1 : r.Bit();
            if (!EcData(r, 0) || !EcData(r, 1)) return false;
            if (_phaseCoding != 0)
            {
                _phaseMode = r.Bit();
                if (_phaseMode == 0) { ZeroIpd(); _opdSmoothing = 0; }
                else { _opdSmoothing = r.Bit(); if (!EcData(r, 2)) return false; }
            }
            else { _phaseMode = 0; ZeroIpd(); _opdSmoothing = 0; }
            if (_highRate)
                for (var ps = 0; ps < _numSets; ps++)
                {
                    var sm = r.Bits(2); if (sm >= 2) r.Bits(2);
                    if (sm == 3) { var fr = r.Bits(2); var groups = (ParamBands - 1) / Stride[fr] + 1; for (var g = 0; g < groups; g++) r.Bit(); }
                }
            _tsd = false; Array.Clear(_tsdSep);
            if (_tempShape == 3)
            {
                _tsd = r.Bit() != 0;
                if (_tsd && !ReadTsd(r)) return false;
            }
            LastEndBit = r.Pos;
            if (r.Overrun) return false;
            _frameValid = true; return true;
        }

        private void ZeroIpd()
        {
            for (var pb = 0; pb < NumBandsIpd; pb++) { _last[2][pb] = 0; _idxPre[2][pb] = 0; for (var i = 0; i < MaxSets; i++) { _cmp[2][i][pb] = 0; _idx[2][i][pb] = 0; } }
        }

        private bool ReadTsd(UsacSbrBits r)
        {
            var nbits = TimeSlots == 32 ? 4 : 5; var tab = TimeSlots == 32 ? TsdBits32 : TsdBits64;
            var numTr = r.Bits(nbits) + 1; var len = tab[numTr - 1]; ulong s = 0;
            for (var i = 0; i < len; i++) s = (s << 1) | (uint)r.Bit();
            var p = numTr;
            for (var k = TimeSlots - 1; k >= 0; k--)
            {
                if (p > k) { for (; k >= 0; k--) _tsdSep[k] = true; break; }
                var c = System.Numerics.BigInteger.One;
                for (var h = 1; h <= p; h++) c = c * (k - p + h) / h;        // C(k, p)
                if (s >= (ulong)c) { s -= (ulong)c; _tsdSep[k] = true; p--; if (p == 0) break; }
            }
            for (var i = 0; i < TimeSlots; i++) if (_tsdSep[i]) _tsdPhase[i] = r.Bits(3);
            return !r.Overrun;
        }

        // ------- entropy coded data (ecdata) -------
        private bool EcData(UsacSbrBits r, int type)
        {
            var bandStop = type == 2 ? NumBandsIpd : ParamBands; var last = _last[type]; var strides = new int[MaxBands + 2];
            for (var i = 0; i < _numSets; i++) _mode[type][i] = r.Bits(2);
            var setIndex = 0; var pair = 0; var oldCoarse = _coarsePrev[type];
            for (var i = 0; i < _numSets; i++)
            {
                if (_mode[type][i] == 0) { for (var pb = 0; pb < bandStop; pb++) last[pb] = 0; oldCoarse = 0; }
                if (_mode[type][i] != 3) continue;
                if (pair != 0) { pair = 0; continue; }
                pair = r.Bit(); _coarse[type][setIndex] = r.Bit(); _strideIdx[type][setIndex] = r.Bits(2);
                if (_coarse[type][setIndex] != oldCoarse)
                {
                    if (oldCoarse != 0) Coarse2Fine(last, type, 0, bandStop); else for (var b = 0; b < bandStop; b++) last[b] /= 2;
                }
                var dataBands = StrideMap(_strideIdx[type][setIndex], 0, bandStop, strides);
                for (var pb = 0; pb < dataBands; pb++) last[pb] = last[strides[pb]];
                if (!PairDecode(r, _cmp[type], last, type, setIndex, dataBands, pair != 0, _coarse[type][setIndex] != 0, !(_independent != 0 && i == 0) || setIndex > 0)) return false;
                for (var pb = 0; pb < dataBands; pb++)
                    for (var j = strides[pb]; j < strides[pb + 1]; j++)
                    {
                        var v = _cmp[type][setIndex + pair][pb];
                        last[j] = type == 2 ? (_coarse[type][setIndex] != 0 ? v & 7 : v & 15) : v;
                    }
                oldCoarse = _coarse[type][setIndex];
                if (pair != 0) { _coarse[type][setIndex + 1] = _coarse[type][setIndex]; _strideIdx[type][setIndex + 1] = _strideIdx[type][setIndex]; }
                setIndex += pair + 1;
            }
            return !r.Overrun;
        }

        private static void Coarse2Fine(int[] data, int type, int start, int count)
        {
            for (var i = start; i < start + count; i++) data[i] <<= 1;
            if (type == 0) for (var i = start; i < start + count; i++) { if (data[i] == -14) data[i] = -15; else if (data[i] == 14) data[i] = 15; }
        }

        private static int StrideMap(int freqResStride, int start, int stop, int[] strides)
        {
            var chFac = Stride[freqResStride]; var dataBands = (stop - start - 1) / chFac + 1;
            strides[0] = start; for (var pb = 1; pb <= dataBands; pb++) strides[pb] = strides[pb - 1] + chFac;
            var startOffset = 0;
            while (strides[dataBands] > stop)
            {
                if (startOffset < dataBands) startOffset++; else startOffset = 1;
                for (var i = startOffset; i <= dataBands; i++) strides[i]--;
            }
            return dataBands;
        }

        // ------- Huffman / PCM decoding of one or two parameter sets -------
        private static int HuffRead(UsacSbrBits r, int[] tab)
        {
            var node = 0;
            do { node = tab[node * 2 + r.Bit()]; } while (node > 0 && !r.Overrun);
            return node;
        }

        private static void PcmDecode(UsacSbrBits r, int[]? o1, int[]? o2, int offset, int numVal, int levels)
        {
            int maxGrp;
            switch (levels) { case 3: maxGrp = 5; break; case 7: maxGrp = 6; break; case 11: maxGrp = 2; break; case 13: case 19: case 51: maxGrp = 4; break; case 25: maxGrp = 3; break; case 4: case 8: case 15: case 16: case 26: case 31: maxGrp = 1; break; default: return; }
            var ld = Math.Log(levels) / Math.Log(2.0); var chunk = new int[7]; for (var i = 1; i <= maxGrp; i++) chunk[i] = (int)Math.Ceiling(i * ld);
            for (var i = 0; i < numVal; i += maxGrp)
            {
                var grp = Math.Min(maxGrp, numVal - i); var data = (long)(uint)r.Bits(chunk[grp]);
                for (var j = 0; j < grp; j++)
                {
                    var idx = i + (grp - j - 1); var next = (int)(data % levels);
                    if (o2 == null) o1![idx] = next - offset; else if (o1 == null) o2[idx] = next - offset; else if ((idx & 1) != 0) o2[idx / 2] = next - offset; else o1[idx / 2] = next - offset;
                    data = (data - next) / levels;
                }
            }
        }

        private static void SymRestore(UsacSbrBits r, int lav, int[] d, bool ipd)
        {
            var sum = d[0] + d[1]; var diff = d[0] - d[1];
            if (sum > lav) { d[0] = -sum + (2 * lav + 1); d[1] = -diff; } else { d[0] = sum; d[1] = diff; }
            if (!ipd && d[0] + d[1] != 0 && r.Bit() != 0) { d[0] = -d[0]; d[1] = -d[1]; }
            if (d[0] - d[1] != 0 && r.Bit() != 0) { (d[0], d[1]) = (d[1], d[0]); }
        }

        private static int[][] LavTables(int type, int diff, int pair) => type switch
        {
            0 => pair == 0 ? (diff == 0 ? UsacMpsTables.CldH2_0_0 : diff == 1 ? UsacMpsTables.CldH2_1_0 : UsacMpsTables.CldH2_2_0) : (diff == 0 ? UsacMpsTables.CldH2_0_1 : diff == 1 ? UsacMpsTables.CldH2_1_1 : UsacMpsTables.CldH2_2_1),
            1 => pair == 0 ? (diff == 0 ? UsacMpsTables.IccH2_0_0 : diff == 1 ? UsacMpsTables.IccH2_1_0 : UsacMpsTables.IccH2_2_0) : (diff == 0 ? UsacMpsTables.IccH2_0_1 : diff == 1 ? UsacMpsTables.IccH2_1_1 : UsacMpsTables.IccH2_2_1),
            _ => pair == 0 ? (diff == 0 ? UsacMpsTables.IpdH2_0_0 : diff == 1 ? UsacMpsTables.IpdH2_1_0 : UsacMpsTables.IpdH2_2_0) : (diff == 0 ? UsacMpsTables.IpdH2_0_1 : diff == 1 ? UsacMpsTables.IpdH2_1_1 : UsacMpsTables.IpdH2_2_1),
        };

        private static void Dec1D(UsacSbrBits r, int type, int diffType, int[] o, int off, int numVal, bool p0)
        {
            var tab = type == 0 ? UsacMpsTables.CldH1[diffType] : type == 1 ? UsacMpsTables.IccH1[diffType] : UsacMpsTables.IpdH1[diffType]; var first = 0;
            if (p0) { var n = HuffRead(r, type == 0 ? UsacMpsTables.Part0Cld : type == 1 ? UsacMpsTables.Part0Icc : UsacMpsTables.IpdHp0); o[off] = -(n + 1); first = 1; }
            for (var i = first; i < numVal; i++)
            {
                var n = HuffRead(r, tab); var od = -(n + 1);
                if (type != 2 && od != 0 && r.Bit() != 0) od = -od;
                o[off + i] = od;
            }
        }

        // 2-D decoding of numVal values (pairs written into pv[base + i]); p0a/p0b are the optional first (frequency differential) values
        private static void Dec2D(UsacSbrBits r, int type, int diffType, int pairKind, int[][] pv, int pvBase, int numVal, int chFac, int[]? p0a, int p0aIdx, int[]? p0b, int p0bIdx)
        {
            var n = HuffRead(r, UsacMpsTables.LavIdx); var data = -(n + 1); int lav;
            if (type == 0) lav = 2 * data + 3; else if (type == 1) lav = 2 * data + 1; else { if (data == 0) data = 3; else data--; lav = 2 * data + 1; }
            var p0tab = type == 0 ? UsacMpsTables.Part0Cld : type == 1 ? UsacMpsTables.Part0Icc : UsacMpsTables.IpdHp0;
            if (p0a != null) p0a[p0aIdx] = -(HuffRead(r, p0tab) + 1);
            if (p0b != null) p0b[p0bIdx] = -(HuffRead(r, p0tab) + 1);
            var lavIdx = type == 0 ? (lav - 3) / 2 : (lav - 1) / 2; var tab = LavTables(type, diffType, pairKind)[lavIdx];
            var esc = new int[numVal + 2]; var nesc = 0;
            for (var i = 0; i < numVal; i += chFac)
            {
                var node = HuffRead(r, tab); var o = pv[pvBase + i]; bool escape = node == 0;
                if (escape) { o[0] = 0; o[1] = 1; } else { var v = -(node + 1); o[0] = v >> 4; o[1] = v & 15; }
                if (escape) esc[nesc++] = i; else SymRestore(r, lav, o, type == 2);
            }
            if (nesc > 0)
            {
                var e0 = new int[nesc + 1]; var e1 = new int[nesc + 1]; PcmDecode(r, e0, e1, 0, 2 * nesc, 2 * lav + 1);
                for (var i = 0; i < nesc; i++) { pv[pvBase + esc[i]][0] = e0[i] - lav; pv[pvBase + esc[i]][1] = e1[i] - lav; }
            }
        }

        private static void HuffDecode(UsacSbrBits r, int[]? o1, int[]? o2, int type, int diff1, int diff2, int numVal, out int cdg)
        {
            var n1 = numVal; var n2 = numVal; var off1 = 0; var off2 = 0; var rest1 = 0; var rest2 = 0;
            var scheme = r.Bit(); cdg = scheme << 4;
            if (scheme == 1) { if (o1 != null && o2 != null) cdg |= r.Bit(); }           // else FREQ_PAIR (0)
            var pv = new int[MaxBands + 4][]; for (var i = 0; i < pv.Length; i++) pv[i] = new int[2];
            if (scheme == 0)
            {
                if (o1 != null) Dec1D(r, type, diff1, o1, 0, n1, diff1 == 0);
                if (o2 != null) Dec1D(r, type, diff2, o2, 0, n2, diff2 == 0);
                return;
            }
            if ((cdg & 0xf) == 0)         // FREQ_PAIR
            {
                if (o1 != null)
                {
                    var p0 = diff1 == 0; if (p0) { n1 -= 1; off1 = 1; }
                    rest1 = n1 % 2; if (rest1 != 0) n1 -= 1;
                    Dec2D(r, type, diff1, 0, pv, 0, n1, 2, p0 ? o1 : null, 0, null, 0);
                    if (rest1 != 0) Dec1D(r, type, diff1, o1, off1 + n1, 1, false);
                }
                if (o2 != null)
                {
                    var p0 = diff2 == 0; if (p0) { n2 -= 1; off2 = 1; }
                    rest2 = n2 % 2; if (rest2 != 0) n2 -= 1;
                    Dec2D(r, type, diff2, 0, pv, 1, n2, 2, null, 0, p0 ? o2 : null, 0);
                    if (rest2 != 0) Dec1D(r, type, diff2, o2, off2 + n2, 1, false);
                }
                if (o1 != null) for (var i = 0; i < n1 - 1; i += 2) { o1[off1 + i] = pv[i][0]; o1[off1 + i + 1] = pv[i][1]; }
                if (o2 != null) for (var i = 0; i < n2 - 1; i += 2) { o2[off2 + i] = pv[i + 1][0]; o2[off2 + i + 1] = pv[i + 1][1]; }
            }
            else                           // TIME_PAIR
            {
                var p0 = diff1 == 0 || diff2 == 0; if (p0) { off1 = 1; off2 = 1; n1 -= 1; }
                var diffType = diff1 == 1 || diff2 == 1 ? 1 : 0;
                Dec2D(r, type, diffType, 1, pv, 0, n1, 1, p0 ? o1 : null, 0, p0 ? o2 : null, 0);
                for (var i = 0; i < n1; i++) { o1![off1 + i] = pv[i][0]; o2![off2 + i] = pv[i][1]; }
            }
        }

        private static bool PairDecode(UsacSbrBits r, int[][] outdata, int[] history, int type, int setIdx, int dataBands, bool pairFlag, bool coarse, bool diffTimeBack)
        {
            int quantLevels, quantOffset; var attachLsb = false;
            switch (type)
            {
                case 0: if (coarse) { quantLevels = 15; quantOffset = 7; } else { quantLevels = 31; quantOffset = 15; } break;
                case 1: quantLevels = coarse ? 4 : 8; quantOffset = 0; break;
                default: if (coarse) { quantLevels = 8; quantOffset = 0; } else { quantLevels = 16; quantOffset = 0; attachLsb = true; } break;
            }
            var pcm = r.Bit() != 0; var pair0 = new int[MaxBands]; var pair1 = new int[MaxBands];
            if (pcm)
            {
                PcmDecode(r, pair0, pairFlag ? pair1 : null, quantOffset, pairFlag ? 2 * dataBands : dataBands, quantLevels);
            }
            else
            {
                var diff0 = new int[MaxBands]; var diff1 = new int[MaxBands]; int dt0 = 0, dt1 = 0;
                if (pairFlag || diffTimeBack) dt0 = r.Bit();
                if (pairFlag && (dt0 == 0 || diffTimeBack)) dt1 = r.Bit();
                if (dataBands <= 0) return false;
                HuffDecode(r, diff0, pairFlag ? diff1 : null, type, dt0, dt1, dataBands, out var cdg);
                var direction = 0;
                if (dt0 == 1 || dt1 == 1)
                {
                    if (pairFlag)
                    {
                        if (dt0 == 1 && !diffTimeBack) direction = 1;
                        else if (dt1 == 1) direction = 0;
                        else direction = r.Bit();
                    }
                }
                var mixed = dt0 != dt1 && (cdg & 0xf) == 1;
                var msb = new int[MaxBands];
                if (direction == 0)
                {
                    if (dt0 == 0) DiffFreq(diff0, pair0, dataBands);
                    else
                    {
                        for (var i = 0; i < dataBands; i++) { msb[i] = history[i] + quantOffset; if (attachLsb) msb[i] >>= 1; }
                        DiffTime(msb, diff0, pair0, mixed, dataBands, +1);
                    }
                    if (pairFlag) { if (dt1 == 0) DiffFreq(diff1, pair1, dataBands); else DiffTime(pair0, diff1, pair1, mixed, dataBands, +1); }
                }
                else
                {
                    DiffFreq(diff1, pair1, dataBands);
                    if (dt0 == 0) DiffFreq(diff0, pair0, dataBands); else DiffTime(pair1, diff0, pair0, mixed, dataBands, -1);
                }
                AttachLsb(r, pair0, quantOffset, attachLsb ? 1 : 0, dataBands);
                if (pairFlag) AttachLsb(r, pair1, quantOffset, attachLsb ? 1 : 0, dataBands);
            }
            Array.Copy(pair0, 0, outdata[setIdx], 0, dataBands);
            if (pairFlag) Array.Copy(pair1, 0, outdata[setIdx + 1], 0, dataBands);
            return !r.Overrun;
        }

        private static void DiffFreq(int[] diff, int[] o, int n) { o[0] = diff[0]; for (var i = 1; i < n; i++) o[i] = o[i - 1] + diff[i]; }
        private static void DiffTime(int[] prev, int[] diff, int[] o, bool mixed, int n, int sign)
        {
            if (mixed) { o[0] = diff[0]; for (var i = 1; i < n; i++) o[i] = prev[i] + sign * diff[i]; }
            else for (var i = 0; i < n; i++) o[i] = prev[i] + sign * diff[i];
        }
        private static void AttachLsb(UsacSbrBits r, int[] msb, int offset, int numLsb, int n)
        {
            for (var i = 0; i < n; i++) { var m = msb[i]; msb[i] = numLsb > 0 ? ((m << numLsb) | r.Bits(numLsb)) - offset : m - offset; }
        }

        // =================================================== parameters ===================================================

        private static void CreateMapping(int[] map, int bandStart, int bandStop, int chFac)
        {
            var input = bandStop - bandStart; var outBands = (input - 1) / chFac + 1; if (outBands < 1) outBands = 1;
            var achieved = outBands * chFac; var diff = input - achieved; var vdk = new int[MaxBands + 2];
            for (var i = 0; i < outBands; i++) vdk[i] = chFac;
            int incr, k; if (diff > 0) { incr = -1; k = outBands - 1; } else { incr = 1; k = 0; }
            while (diff != 0)
            {
                vdk[k] -= incr; k += incr; diff += incr;
                if (k >= outBands) { if (diff > 0) k = outBands - 1; else if (diff < 0) k = 0; }
            }
            map[0] = bandStart; for (var i = 0; i < outBands; i++) map[i + 1] = map[i] + vdk[i];
        }

        private void MapIndexData(int type)
        {
            var mode = _mode[type]; var idx = _idx[type]; var cmp = _cmp[type]; var idxPrev = _idxPre[type]; var interp = new bool[MaxSets + 1]; var flag = new int[MaxSets + 1];
            var map = new int[MaxBands + 2]; var setIndex = 0; var stop = ParamBands;
            for (var i = 0; i < _numSets; i++)
            {
                if (mode[i] == 0) { flag[i] = 0; for (var b = 0; b < stop; b++) idx[i][b] = 0; for (var b = 0; b < stop; b++) idxPrev[b] = idx[i][b]; _coarsePrev[type] = 0; }
                if (mode[i] == 1) { for (var b = 0; b < stop; b++) idx[i][b] = idxPrev[b]; flag[i] = _coarsePrev[type]; }
                if (mode[i] == 2) { for (var b = 0; b < stop; b++) idx[i][b] = idxPrev[b]; flag[i] = _coarsePrev[type]; interp[i] = true; } else interp[i] = false;
                if (mode[i] == 3)
                {
                    var chFac = Stride[_strideIdx[type][setIndex]]; var dataBands = (stop - 1) / chFac + 1;
                    CreateMapping(map, 0, stop, chFac);
                    for (var b = 0; b < dataBands; b++) { var v = cmp[setIndex][b]; for (var j = map[b]; j < map[b + 1]; j++) idx[i][j] = v; }
                    for (var b = 0; b < stop; b++) idxPrev[b] = idx[i][b];
                    _coarsePrev[type] = _coarse[type][setIndex]; flag[i] = _coarse[type][setIndex]; setIndex++;
                }
            }
            for (var i = 0; i < _numSets; i++) if (flag[i] == 1) { Coarse2Fine(idx[i], type, 0, stop); flag[i] = 0; }
            var i1 = -1; var x1 = 0;
            for (var i = 0; i < _numSets; i++)
            {
                if (!interp[i]) i1 = i;
                var i2 = i; while (i2 < _numSets && interp[i2]) i2++;
                if (i1 == -1) { x1 = 0; i1 = 0; } else x1 = _paramSlots[i1];
                var xi = _paramSlots[i]; var x2 = i2 < _numSets ? _paramSlots[i2] : _paramSlots[_numSets - 1];
                if (!interp[i]) continue;
                if (i2 >= _numSets) i2 = _numSets - 1;
                for (var b = 0; b < stop; b++)
                {
                    var yi = 0; var y1 = idx[i1][b]; var y2 = idx[i2][b];
                    if (type == 2)
                    {
                        if (y2 - y1 > 8) y1 += 16; if (y1 - y2 > 8) y2 += 16;
                        if (x2 != x1) yi = (y1 + (xi - x1) * (y2 - y1) / (x2 - x1)) % 16;
                    }
                    else if (x2 != x1) yi = y1 + (xi - x1) * (y2 - y1) / (x2 - x1);
                    idx[i][b] = yi;
                }
            }
            for (var ps = 0; ps < _numSets; ps++)
                for (var b = 0; b < stop; b++)
                {
                    if (type == 0) idx[ps][b] = Math.Clamp(idx[ps][b], -15, 15); else if (type == 1) idx[ps][b] = Math.Clamp(idx[ps][b], 0, 7);
                }
            if (_extFrame) for (var b = 0; b < stop; b++) idx[_numSets][b] = idx[_numSets - 1][b];
        }

        private static double Wrap(double p) { const double two = 2 * Math.PI; while (p < 0) p += two; while (p >= two) p -= two; return p; }

        // frame_decode + pre_and_mix_matrix_calculation of libxaac
        private void BuildMatrices()
        {
            _extFrame = _paramSlots[_numSets - 1] != TimeSlots - 1;
            MapIndexData(0); MapIndexData(1); if (_phaseCoding != 0) MapIndexData(2);
            if (_extFrame) { _numSets++; _paramSlots[_numSets - 1] = TimeSlots - 1; }
            _slotDiff[0] = _paramSlots[0] + 1; for (var i = 1; i < _numSets; i++) _slotDiff[i] = Math.Max(1, _paramSlots[i] - _paramSlots[i - 1]);
            for (var ps = 0; ps < _numSets; ps++)
            {
                for (var pb = 0; pb < ParamBands; pb++)
                {
                    var cld = _idx[0][ps][pb] + 15; var icc = _idx[1][ps][pb] & 7;
                    var cl = UsacMpsTables.CL[cld]; var cr = UsacMpsTables.CL[30 - cld];
                    _r[ps][pb][0] = UsacMpsTables.Cos[icc * 31 + cld] * cl; _r[ps][pb][1] = UsacMpsTables.Cos[icc * 31 + 30 - cld] * cr;
                    _d[ps][pb][0] = UsacMpsTables.Sin[icc * 31 + cld] * cl; _d[ps][pb][1] = -UsacMpsTables.Sin[icc * 31 + 30 - cld] * cr;
                    _phL[ps][pb] = 0; _phR[ps][pb] = 0;
                }
                if (_phaseCoding == 1 && _phaseMode != 0)
                    for (var pb = 0; pb < NumBandsIpd; pb++)
                    {
                        var cld = _idx[0][ps][pb] + 15; var ipd = _idx[2][ps][pb] & 15; var icc = _idx[1][ps][pb] & 7;
                        double opd = cld == 15 && ipd == 8 ? 0 : UsacMpsTables.AtanQ28[(ipd * 8 + icc) * 31 + cld] / 268435456.0;
                        _phL[ps][pb] = Wrap(opd); _phR[ps][pb] = Wrap(opd - IpdDequant[ipd]);
                    }
            }
            if (_phaseCoding == 1) SmoothOpd();
        }

        private void SmoothOpd()
        {
            if (_opdSmoothing == 0)
            {
                for (var pb = 0; pb < ParamBands; pb++) { _smoothL[pb] = _phL[_numSets - 1][pb]; _smoothR[pb] = _phR[_numSets - 1][pb]; }
                return;
            }
            for (var ps = 0; ps < _numSets; ps++)
            {
                var thr = (ps < MaxSets && _coarse[2][Math.Min(ps, MaxSets - 1)] != 0 ? 50.0 : 25.0) * Math.PI / 180; var delta = _slotDiff[ps] / 128.0;
                for (var pb = 0; pb < ParamBands; pb++)
                {
                    var lt = _phL[ps][pb]; var rt = _phR[ps][pb];
                    while (lt > _smoothL[pb] + Math.PI) lt -= 2 * Math.PI; while (lt < _smoothL[pb] - Math.PI) lt += 2 * Math.PI;
                    while (rt > _smoothR[pb] + Math.PI) rt -= 2 * Math.PI; while (rt < _smoothR[pb] - Math.PI) rt += 2 * Math.PI;
                    _smoothL[pb] = delta * lt + (1 - delta) * _smoothL[pb]; _smoothR[pb] = delta * rt + (1 - delta) * _smoothR[pb];
                    var tmp = (lt - rt) - (_smoothL[pb] - _smoothR[pb]);
                    while (tmp > Math.PI) tmp -= 2 * Math.PI; while (tmp < -Math.PI) tmp += 2 * Math.PI;
                    if (Math.Abs(tmp) > thr) { _smoothL[pb] = lt; _smoothR[pb] = rt; }
                    while (_smoothL[pb] > 2 * Math.PI) _smoothL[pb] -= 2 * Math.PI; while (_smoothL[pb] < 0) _smoothL[pb] += 2 * Math.PI;
                    while (_smoothR[pb] > 2 * Math.PI) _smoothR[pb] -= 2 * Math.PI; while (_smoothR[pb] < 0) _smoothR[pb] += 2 * Math.PI;
                    _phL[ps][pb] = _smoothL[pb]; _phR[ps][pb] = _smoothR[pb];
                }
            }
        }

        // =================================================== signal ===================================================

        /// <summary>
        /// Upmixes one frame. <paramref name="inRe"/>/<paramref name="inIm"/> are [slot][band] QMF samples of the core channel (TimeSlots x QmfBands);
        /// the two outputs are [slot][band] as well. Without valid parameters both channels get the mono signal.
        /// </summary>
        public void Process(float[][] inRe, float[][] inIm, float[][] lRe, float[][] lIm, float[][] rRe, float[][] rIm)
        {
            var n = TimeSlots; var h = HybBands;
            var hr = new double[h][]; var hi = new double[h][]; for (var q = 0; q < h; q++) { hr[q] = new double[n]; hi[q] = new double[n]; }
            HybridAnalysis(inRe, inIm, hr, hi);
            if (!_frameValid)
            {
                for (var t = 0; t < n; t++) for (var k = 0; k < QmfBands; k++) { var a = (float)(_inputGain * inRe[t][k]); var b = (float)(_inputGain * inIm[t][k]); lRe[t][k] = rRe[t][k] = a; lIm[t][k] = rIm[t][k] = b; }
                return;
            }
            BuildMatrices();
            // decorrelator input (with TSD: the transient slots bypass the decorrelator in the upper bands)
            var vr = new double[h][]; var vi = new double[h][]; var tr = new double[h][]; var ti = new double[h][];
            for (var q = 0; q < h; q++) { vr[q] = (double[])hr[q].Clone(); vi[q] = (double[])hi[q].Clone(); tr[q] = new double[n]; ti[q] = new double[n]; }
            if (_tsd) for (var t = 0; t < n; t++) if (_tsdSep[t]) for (var q = 7; q < h; q++) { tr[q][t] = vr[q][t]; ti[q][t] = vi[q][t]; vr[q][t] = 0; vi[q][t] = 0; }
            var wr = new double[h][]; var wi = new double[h][]; for (var q = 0; q < h; q++) { wr[q] = new double[n]; wi[q] = new double[n]; }
            Decorrelate(vr, vi, wr, wi);
            if (_tsd)
            {
                for (var t = 0; t < n; t++) if (_tsdSep[t])
                    {
                        var ph = _tsdPhase[t] * Math.PI / 4; var cr = Math.Cos(ph); var ci = Math.Sin(ph);
                        for (var q = 7; q < h; q++) { wr[q][t] += cr * tr[q][t] - ci * ti[q][t]; wi[q][t] += ci * tr[q][t] + cr * ti[q][t]; }
                    }
            }
            // interpolated matrices per slot
            var outR = new[] { new double[h][], new double[h][] }; var outI = new[] { new double[h][], new double[h][] };
            for (var c = 0; c < 2; c++) for (var q = 0; q < h; q++) { outR[c][q] = new double[n]; outI[c][q] = new double[n]; }
            var gDir = new double[2]; var gDif = new double[2]; var pc = new double[2]; var ps = new double[2];
            var slotSet = new int[n]; var slotPos = new int[n]; { var t = 0; for (var s = 0; s < _numSets && t < n; s++) for (var i = 1; i <= _slotDiff[s] && t < n; i++) { slotSet[t] = s; slotPos[t] = i; t++; } }
            for (var t = 0; t < n; t++)
                for (var pb = 0; pb < ParamBands; pb++)
                {
                    var s = slotSet[t]; var i = slotPos[t]; var a = (double)i / _slotDiff[s];
                    for (var row = 0; row < 2; row++)
                    {
                        var r0 = s == 0 ? _prevR[pb][row] : _r[s - 1][pb][row]; var d0 = s == 0 ? _prevD[pb][row] : _d[s - 1][pb][row];
                        gDir[row] = r0 + a * (_r[s][pb][row] - r0); gDif[row] = d0 + a * (_d[s][pb][row] - d0);
                    }
                    for (var row = 0; row < 2; row++)
                    {
                        var p0 = s == 0 ? (row == 0 ? _prevPhL[pb] : _prevPhR[pb]) : (row == 0 ? _phL[s - 1][pb] : _phR[s - 1][pb]);
                        var p1 = row == 0 ? _phL[s][pb] : _phR[s][pb];
                        while (p1 - p0 > Math.PI) p0 += 2 * Math.PI; while (p0 - p1 > Math.PI) p1 += 2 * Math.PI;
                        var ang = (1 - a) * p0 + a * p1; pc[row] = Math.Cos(ang); ps[row] = Math.Sin(ang);
                    }
                    // all hybrid bands of this parameter band at this slot
                    for (var q = 0; q < h; q++)
                    {
                        if (_hybToBand[q] != pb) continue;
                        var sign = q < 2 ? -1.0 : 1.0;
                        for (var row = 0; row < 2; row++)
                        {
                            // direct signal times (g e^{+-j phase}), decorrelated signal likewise
                            var ar = gDir[row] * pc[row]; var ai = sign * gDir[row] * ps[row];
                            var br = gDif[row] * pc[row]; var bi = sign * gDif[row] * ps[row];
                            outR[row][q][t] = hr[q][t] * ar - hi[q][t] * ai + wr[q][t] * br - wi[q][t] * bi;
                            outI[row][q][t] = hr[q][t] * ai + hi[q][t] * ar + wr[q][t] * bi + wi[q][t] * br;
                        }
                    }
                }
            // hybrid synthesis
            var dst = new[] { (lRe, lIm), (rRe, rIm) };
            for (var c = 0; c < 2; c++)
            {
                var (dr, di) = dst[c];
                for (var t = 0; t < n; t++)
                {
                    double a0 = 0, b0 = 0; for (var q = 0; q < 6; q++) { a0 += outR[c][q][t]; b0 += outI[c][q][t]; }
                    dr[t][0] = (float)a0; di[t][0] = (float)b0;
                    dr[t][1] = (float)(outR[c][6][t] + outR[c][7][t]); di[t][1] = (float)(outI[c][6][t] + outI[c][7][t]);
                    dr[t][2] = (float)(outR[c][8][t] + outR[c][9][t]); di[t][2] = (float)(outI[c][8][t] + outI[c][9][t]);
                    for (var k = 3; k < QmfBands; k++) { dr[t][k] = (float)outR[c][k + 7][t]; di[t][k] = (float)outI[c][k + 7][t]; }
                }
            }
            // remember the last set for the interpolation of the next frame
            var last = _numSets - 1;
            for (var pb = 0; pb < ParamBands; pb++) { for (var row = 0; row < 2; row++) { _prevR[pb][row] = _r[last][pb][row]; _prevD[pb][row] = _d[last][pb][row]; } _prevPhL[pb] = _phL[last][pb]; _prevPhR[pb] = _phR[last][pb]; }
        }


        /// <summary>Test hook: analyses random QMF frames and returns, per QMF band, the relative error of the hybrid-band sum against the input delayed by six slots.</summary>
        internal double[] HybridRoundTrip(int frames, int seed)
        {
            var rnd = new Random(seed); var n = TimeSlots; var h = HybBands; var all = new float[frames * n][]; var allI = new float[frames * n][]; var outS = new double[frames * n][]; var outI = new double[frames * n][];
            var err = new double[QmfBands]; var pow = new double[QmfBands];
            for (var f = 0; f < frames; f++)
            {
                var inRe = new float[n][]; var inIm = new float[n][];
                for (var t = 0; t < n; t++) { inRe[t] = new float[QmfBands]; inIm[t] = new float[QmfBands]; for (var k = 0; k < QmfBands; k++) { inRe[t][k] = (float)(rnd.NextDouble() - 0.5); inIm[t][k] = (float)(rnd.NextDouble() - 0.5); all[f * n + t] = inRe[t]; allI[f * n + t] = inIm[t]; } }
                var hr = new double[h][]; var hi = new double[h][]; for (var q = 0; q < h; q++) { hr[q] = new double[n]; hi[q] = new double[n]; }
                HybridAnalysis(inRe, inIm, hr, hi);
                for (var t = 0; t < n; t++)
                {
                    var o = new double[QmfBands]; var oi = new double[QmfBands];
                    for (var q = 0; q < 6; q++) { o[0] += hr[q][t]; oi[0] += hi[q][t]; }
                    o[1] = hr[6][t] + hr[7][t]; oi[1] = hi[6][t] + hi[7][t]; o[2] = hr[8][t] + hr[9][t]; oi[2] = hi[8][t] + hi[9][t];
                    for (var k = 3; k < QmfBands; k++) { o[k] = hr[k + 7][t]; oi[k] = hi[k + 7][t]; }
                    outS[f * n + t] = o; outI[f * n + t] = oi;
                }
            }
            for (var t = 6 + n; t < frames * n; t++)
                for (var k = 0; k < QmfBands; k++)
                {
                    var rr = all[t - 6][k] * _inputGain; var ri = allI[t - 6][k] * _inputGain;
                    err[k] += (outS[t][k] - rr) * (outS[t][k] - rr) + (outI[t][k] - ri) * (outI[t][k] - ri); pow[k] += rr * rr + ri * ri;
                }
            for (var k = 0; k < QmfBands; k++) err[k] = Math.Sqrt(err[k] / pow[k]);
            return err;
        }

        private void HybridAnalysis(float[][] inRe, float[][] inIm, double[][] hr, double[][] hi)
        {
            var n = TimeSlots; var c8 = UsacMpsTables.Hyb8; var c2 = UsacMpsTables.Hyb2; var cs = UsacMpsTables.HybCosine; var sn = UsacMpsTables.HybSine;
            var bre = new double[12 + n]; var bim = new double[12 + n];
            var x0r = new double[13]; var x0i = new double[13]; var x1r = new double[8]; var x1i = new double[8]; var a = new double[8]; var b = new double[8];
            var sr = new double[8][]; var si = new double[8][]; for (var q = 0; q < 8; q++) { sr[q] = new double[n]; si[q] = new double[n]; }
            for (var k = 0; k < 3; k++)
            {
                Array.Copy(_lfRe[k], 0, bre, 0, 12); Array.Copy(_lfIm[k], 0, bim, 0, 12);
                for (var t = 0; t < n; t++) { bre[12 + t] = _inputGain * inRe[t][k]; bim[12 + t] = _inputGain * inIm[t][k]; }
                for (var i = 0; i < n; i++)
                {
                    if (k == 0)
                    {
                        for (var m = 0; m < 13; m++) { var co = c8[12 - m]; x0r[m] = co * bre[m + i]; x0i[m] = co * bim[m + i]; }
                        x1r[0] = x0r[6]; x1i[0] = x0i[6]; x1r[1] = x0r[7]; x1i[1] = x0i[7];
                        for (var m = 2; m <= 6; m++) { x1r[m] = x0r[m + 6] - x0r[m - 2]; x1i[m] = x0i[m + 6] - x0i[m - 2]; }
                        x1r[7] = -x0r[5]; x1i[7] = -x0i[5];
                        a[0] = x1r[0]; a[1] = x1r[1] - x1r[7]; a[2] = x1r[2] - x1r[6]; a[3] = x1r[3] - x1r[5]; a[4] = x1i[1] + x1i[7]; a[5] = x1i[2] + x1i[6]; a[6] = x1i[3] + x1i[5]; a[7] = x1i[4];
                        b[0] = x1i[0]; b[1] = x1i[1] - x1i[7]; b[2] = x1i[2] - x1i[6]; b[3] = x1i[3] - x1i[5]; b[4] = x1r[1] + x1r[7]; b[5] = x1r[2] + x1r[6]; b[6] = x1r[3] + x1r[5]; b[7] = x1r[4];
                        for (var q = 0; q < 4; q++)
                        {
                            var rl = a[0] + a[1] * cs[q * 8 + 1] + a[2] * cs[q * 8 + 2] + a[3] * cs[q * 8 + 3]; var rh = rl;
                            rl -= a[4] * sn[q * 8 + 1]; rl -= a[5] * sn[q * 8 + 2]; rl -= a[6] * sn[q * 8 + 3]; rl -= a[7] * sn[q * 8 + 4]; rh = rh - (rl - rh);
                            var il = b[0] + b[1] * cs[q * 8 + 1] + b[2] * cs[q * 8 + 2] + b[3] * cs[q * 8 + 3]; var ih = il;
                            il += b[4] * sn[q * 8 + 1]; il += b[5] * sn[q * 8 + 2]; il += b[6] * sn[q * 8 + 3]; il += b[7] * sn[q * 8 + 4]; ih = ih - (il - ih);
                            sr[q][i] = rl; si[q][i] = il; sr[7 - q][i] = rh; si[7 - q][i] = ih;
                        }
                    }
                    else
                    {
                        double v1r = 0, v1i = 0;
                        for (var m = 1; m < 6; m += 2) { var co = c2[12 - m]; v1r += co * (bre[m + i] + bre[12 - m + i]); v1i += co * (bim[m + i] + bim[12 - m + i]); }
                        var v6r = c2[6] * bre[6 + i]; var v6i = c2[6] * bim[6 + i];
                        sr[0][i] = v6r + v1r; si[0][i] = v6i + v1i; sr[1][i] = v6r - v1r; si[1][i] = v6i - v1i;
                    }
                }
                Array.Copy(bre, n, _lfRe[k], 0, 12); Array.Copy(bim, n, _lfIm[k], 0, 12);
                if (k == 0)
                    for (var kk = 0; kk < 2; kk++)
                        for (var t = 0; t < n; t++)
                        {
                            hr[kk][t] = sr[kk + 6][t]; hi[kk][t] = si[kk + 6][t]; hr[kk + 2][t] = sr[kk][t]; hi[kk + 2][t] = si[kk][t];
                            hr[kk + 4][t] = sr[kk + 2][t] + sr[5 - kk][t]; hi[kk + 4][t] = si[kk + 2][t] + si[5 - kk][t];
                        }
                else
                    for (var kk = 0; kk < 2; kk++)
                        for (var t = 0; t < n; t++)
                        {
                            var o = k == 1 ? 6 + kk : 8 + kk; var src = k == 1 ? 1 - kk : kk;
                            hr[o][t] = sr[src][t]; hi[o][t] = si[src][t];
                        }
            }
            for (var k = 3; k < QmfBands; k++)
                for (var t = 0; t < n; t++)
                {
                    var tt = t - _hfDelay;
                    if (tt >= 0) { hr[k + 7][t] = _inputGain * inRe[tt][k]; hi[k + 7][t] = _inputGain * inIm[tt][k]; }
                    else { var hist = _hfHist(k, tt + _hfDelay); hr[k + 7][t] = hist.Item1; hi[k + 7][t] = hist.Item2; }
                }
            if (_hfDelay > 0) SaveHf(inRe, inIm);
        }

        // optional delay of the upper QMF bands (libxaac applies none; kept switchable for verification)
        private double[][]? _hfStoreR, _hfStoreI;
        private (double, double) _hfHist(int k, int j) => _hfStoreR == null ? (0, 0) : (_hfStoreR[k][j], _hfStoreI![k][j]);
        private void SaveHf(float[][] inRe, float[][] inIm)
        {
            _hfStoreR ??= new double[QmfBands][]; _hfStoreI ??= new double[QmfBands][];
            for (var k = 3; k < QmfBands; k++)
            {
                _hfStoreR[k] ??= new double[_hfDelay]; _hfStoreI[k] ??= new double[_hfDelay];
                for (var j = 0; j < _hfDelay; j++) { _hfStoreR[k][j] = _inputGain * inRe[TimeSlots - _hfDelay + j][k]; _hfStoreI[k][j] = _inputGain * inIm[TimeSlots - _hfDelay + j][k]; }
            }
        }

        private void Decorrelate(double[][] vr, double[][] vi, double[][] wr, double[][] wi)
        {
            var n = TimeSlots; var h = HybBands; var yr = new double[n]; var yi = new double[n];
            for (var q = 0; q < h; q++)
            {
                var d = _delay[q]; var dr = _dlyRe[q]; var di = _dlyIm[q];
                for (var t = 0; t < n; t++) { if (t < d) { yr[t] = dr[t]; yi[t] = di[t]; } else { yr[t] = vr[q][t - d]; yi[t] = vi[q][t - d]; } }
                // carry the last d input samples into the delay line
                for (var j = 0; j < d; j++) { var src = n - d + j; dr[j] = src >= 0 ? vr[q][src] : 0; di[j] = src >= 0 ? vi[q][src] : 0; }
                var num = _apNum[q]; var den = _apDen[q]; var sr = _apRe[q]; var si = _apIm[q]; var len = num.Length;
                for (var t = 0; t < n; t++)
                {
                    var outR = sr[0] + yr[t] * num[0]; var outI = si[0] + yi[t] * num[0];
                    for (var j = 1; j < len; j++)
                    {
                        var nr = j < len - 1 ? sr[j] : 0; var ni = j < len - 1 ? si[j] : 0;
                        sr[j - 1] = nr + num[j] * yr[t] - den[j] * outR; si[j - 1] = ni + num[j] * yi[t] - den[j] * outI;
                    }
                    wr[q][t] = outR; wi[q][t] = outI;
                }
            }
            // energy adjustment per parameter band (28 band resolution)
            var map = UsacMpsTables.HybToBand[28]; var inE = new double[MaxBands]; var outE = new double[MaxBands]; var gain = new double[MaxBands];
            for (var t = 0; t < n; t++)
            {
                Array.Clear(inE); Array.Clear(outE);
                for (var q = 0; q < h; q++) { var k = map[q]; inE[k] += vr[q][t] * vr[q][t] + vi[q][t] * vi[q][t]; outE[k] += wr[q][t] * wr[q][t] + wi[q][t] * wi[q][t]; }
                for (var k = 0; k < MaxBands; k++)
                {
                    _smIn[k] = _smIn[k] * 0.8 + inE[k] * 0.2; _smOut[k] = _smOut[k] * 0.8 + outE[k] * 0.2; gain[k] = 1.0;
                    const double absThr = 1e-9 * 32768 * 32768, gamma = 1.5;
                    if (_smOut[k] > _smIn[k] * gamma) gain[k] = Math.Sqrt(_smIn[k] * gamma / (_smOut[k] + absThr));
                    if (_smIn[k] > _smOut[k] * gamma) gain[k] = Math.Min(2.0, Math.Sqrt(_smIn[k] / (gamma * _smOut[k] + absThr)));
                }
                for (var q = 0; q < h; q++) { wr[q][t] *= gain[map[q]]; wi[q][t] *= gain[map[q]]; }
            }
        }
    }
}
