using System;

namespace SDRCrew.Web.Services.Aac
{
    /// <summary>
    /// The DRM parametric stereo tool (stereo ambience "SA" and panorama "PAN" parameters, SBR extension id 0), applied in the QMF domain of the mono SBR output. Port of libfaad/drm_dec.c
    /// of FAAD2 (Copyright (c) 2003-2005 M. Bakker, Nero AG, GPL-2.0-or-later) to C# floating point; the tables come from <see cref="DrmPsTables"/>.
    /// QMF samples are <c>X[slot][band][0 = re, 1 = im]</c>; a DRM frame has 30 slots of 64 bands.
    /// </summary>
    internal sealed class DrmPs
    {
        private const int NumSaBands = 8, NumPanBands = 20, NumLinks = 3, NumChannels = 64, NumSubsamples = 30, MaxSaBand = 46, MaxDelay = 5;
        private const float PeakDecay = 0.76592833836465f, SmoothCoeff = 0.25f;

        private bool _dataAvailable, _enableSa, _enablePan, _saDt, _panDt, _lastHadSa, _lastHadPan, _saError, _panError;
        private readonly int[] _saData = new int[NumSaBands], _panData = new int[NumPanBands];
        private readonly int[] _saIndex = new int[NumSaBands], _panIndex = new int[NumPanBands], _prevSaIndex = new int[NumSaBands], _prevPanIndex = new int[NumPanBands];
        private readonly int[] _lastGoodSa = new int[NumSaBands], _lastGoodPan = new int[NumPanBands];
        private readonly int[] _delayBufIndexSer = new int[NumLinks];
        private readonly float[][] _saRe = Jag.New<float>(NumSubsamples, MaxSaBand), _saIm = Jag.New<float>(NumSubsamples, MaxSaBand);
        private readonly float[][] _dRe = Jag.New<float>(2, MaxSaBand), _dIm = Jag.New<float>(2, MaxSaBand);
        private readonly float[][][] _d2Re = Jag.New<float>(NumLinks, MaxDelay, MaxSaBand), _d2Im = Jag.New<float>(NumLinks, MaxDelay, MaxSaBand);
        private readonly float[] _prevNrg = new float[MaxSaBand], _prevPeakDiff = new float[MaxSaBand], _peakDecayFast = new float[MaxSaBand];

        // ------------------------------------------------------------------------------------------------ bitstream (drm_ps_data)

        /// <summary>Reads the parametric stereo data of one frame; returns the number of bits read.</summary>
        public int Decode(SbrBits ld)
        {
            var start = ld.getPosition(); _dataAvailable = true;
            _enableSa = ld.readBool(); _enablePan = ld.readBool();
            if (_enableSa)
            {
                _saDt = ld.readBool(); var huff = _saDt ? DrmPsTables.t_huffman_sa : DrmPsTables.f_huffman_sa;
                for (var b = 0; b < NumSaBands; b++) _saData[b] = HuffDec(ld, huff);
            }
            if (_enablePan)
            {
                _panDt = ld.readBool(); var huff = _panDt ? DrmPsTables.t_huffman_pan : DrmPsTables.f_huffman_pan;
                for (var b = 0; b < NumPanBands; b++) _panData[b] = HuffDec(ld, huff);
            }
            return ld.getPosition() - start;
        }

        private static int HuffDec(SbrBits ld, sbyte[] huff)
        {
            var index = 0;
            while (index >= 0) index = huff[2 * index + ld.readBit()];
            return index + 15;
        }

        // ------------------------------------------------------------------------------------------------ parameter decoding

        private int SaClip(int i) { if (i < 0) { _saError = true; return 0; } if (i > 7) { _saError = true; return 7; } return i; }
        private int PanClip(int i) { if (i < -7) { _panError = true; return -7; } if (i > 7) { _panError = true; return 7; } return i; }

        private void DeltaDecode()
        {
            if (_enableSa)
            {
                if (_saDt && !_lastHadSa) _enableSa = false;                                       // wait for a frame that is not time-differential
                else if (_saDt) _saIndex[0] = SaClip(_prevSaIndex[0] + _saData[0]);
                else _saIndex[0] = SaClip(_saData[0]);
                for (var b = 1; b < NumSaBands; b++)
                {
                    if (_saDt && _lastHadSa) _saIndex[b] = SaClip(_prevSaIndex[b] + _saData[b]);
                    else if (!_saDt) _saIndex[b] = SaClip(_saIndex[b - 1] + _saData[b]);
                }
            }
            // an error in the SA data makes the PAN data undecodable, too; and we do not like switching on and off, so keep the last settings
            if (_saError) { _panError = true; _enablePan = _lastHadPan; _enableSa = _lastHadSa; }
            if (_enableSa)
            {
                if (_saError) Array.Copy(_lastGoodSa, _saIndex, NumSaBands); else Array.Copy(_saIndex, _lastGoodSa, NumSaBands);
            }
            if (_enablePan)
            {
                if (_panDt && !_lastHadPan) _enablePan = false;
                else if (_panDt) _panIndex[0] = PanClip(_prevPanIndex[0] + _panData[0]);
                else _panIndex[0] = PanClip(_panData[0]);
                for (var b = 1; b < NumPanBands; b++)
                {
                    if (_panDt && _lastHadPan) _panIndex[b] = PanClip(_prevPanIndex[b] + _panData[b]);
                    else if (!_panDt) _panIndex[b] = PanClip(_panIndex[b - 1] + _panData[b]);
                }
                if (_panError) Array.Copy(_lastGoodPan, _panIndex, NumPanBands); else Array.Copy(_panIndex, _lastGoodPan, NumPanBands);
            }
        }

        // ------------------------------------------------------------------------------------------------ signal processing

        /// <summary>The ambience (side) signal: a delay and three all-pass links per band, scaled by a transient ratio.</summary>
        private void CalcSaSideSignal(float[][][] x)
        {
            var tempDelay = new int[NumLinks]; var slopes = new float[NumLinks]; const float gamma = 1.5f, sigma = 1.5625f; var bands = DrmPsTables.sa_freq_scale[NumSaBands];
            for (var b = 0; b < bands; b++)
            {
                for (var k = 0; k < NumLinks; k++) tempDelay[k] = _delayBufIndexSer[k];
                var phiRe = DrmPsTables.Phi_Fract_Re[b]; var phiIm = DrmPsTables.Phi_Fract_Im[b];
                for (var s = 0; s < NumSubsamples; s++)
                {
                    var inRe = x[s][b][0]; var inIm = x[s][b][1]; var power = inRe * inRe + inIm * inIm;
                    _peakDecayFast[b] *= PeakDecay; if (_peakDecayFast[b] < power) _peakDecayFast[b] = power;
                    var peakdiff = _prevPeakDiff[b]; peakdiff += (_peakDecayFast[b] - power - _prevPeakDiff[b]) * SmoothCoeff; _prevPeakDiff[b] = peakdiff;
                    var nrg = _prevNrg[b]; nrg += (power - _prevNrg[b]) * SmoothCoeff; _prevNrg[b] = nrg;
                    var transratio = peakdiff * gamma <= nrg ? sigma : nrg / (peakdiff * gamma) * sigma;
                    for (var k = 0; k < NumLinks; k++) slopes[k] = DrmPsTables.g_decayslope[b] * DrmPsTables.filter_coeff[k];

                    var t0Re = _dRe[0][b]; var t0Im = _dIm[0][b];
                    _dRe[0][b] = _dRe[1][b]; _dIm[0][b] = _dIm[1][b]; _dRe[1][b] = inRe; _dIm[1][b] = inIm;
                    // multiplication by the conjugate, as faad2's ComplexMult
                    var r0Re = t0Re * phiRe + t0Im * phiIm; var r0Im = t0Im * phiRe - t0Re * phiIm;
                    for (var k = 0; k < NumLinks; k++)
                    {
                        var qRe = DrmPsTables.Q_Fract_allpass_Re[3 * b + k]; var qIm = DrmPsTables.Q_Fract_allpass_Im[3 * b + k];
                        var dRe = _d2Re[k][tempDelay[k]][b]; var dIm = _d2Im[k][tempDelay[k]][b];
                        var tRe = dRe * qRe + dIm * qIm; var tIm = dIm * qRe - dRe * qIm;
                        tRe += -slopes[k] * r0Re; tIm += -slopes[k] * r0Im;
                        _d2Re[k][tempDelay[k]][b] = r0Re + slopes[k] * tRe; _d2Im[k][tempDelay[k]][b] = r0Im + slopes[k] * tIm;
                        r0Re = tRe; r0Im = tIm;
                    }
                    _saRe[s][b] = r0Re * transratio; _saIm[s][b] = r0Im * transratio;
                    for (var k = 0; k < NumLinks; k++) if (++tempDelay[k] >= DrmPsTables.delay_length[k]) tempDelay[k] = 0;
                }
            }
            Array.Copy(tempDelay, _delayBufIndexSer, NumLinks);
        }

        private void AddAmbiance(float[][][] xl, float[][][] xr)
        {
            var bands = DrmPsTables.sa_freq_scale[NumSaBands];
            if (_enableSa)
            {
                var saMap = new float[MaxSaBand]; var dirMap = new float[MaxSaBand]; var kSa = new float[MaxSaBand]; var kDir = new float[MaxSaBand]; const float invSubsamples = 0.03333333333f;
                for (var b = 0; b < bands; b++)
                {
                    var ifreq = DrmPsTables.sa_inv_freq[b]; var qclass = b != 0 ? 1 : 0;
                    saMap[b] = DrmPsTables.sa_quant[2 * _prevSaIndex[ifreq] + qclass]; var newSa = DrmPsTables.sa_quant[2 * _saIndex[ifreq] + qclass];
                    kSa[b] = invSubsamples * (newSa - saMap[b]);
                    dirMap[b] = DrmPsTables.sa_sqrt_1_minus[2 * _prevSaIndex[ifreq] + qclass]; var newDir = DrmPsTables.sa_sqrt_1_minus[2 * _saIndex[ifreq] + qclass];
                    kDir[b] = invSubsamples * (newDir - dirMap[b]);
                }
                for (var s = 0; s < NumSubsamples; s++)
                {
                    for (var b = 0; b < bands; b++)
                    {
                        var lRe = xl[s][b][0]; var lIm = xl[s][b][1];
                        xr[s][b][0] = lRe * dirMap[b] - _saRe[s][b] * saMap[b]; xr[s][b][1] = lIm * dirMap[b] - _saIm[s][b] * saMap[b];
                        xl[s][b][0] = lRe * dirMap[b] + _saRe[s][b] * saMap[b]; xl[s][b][1] = lIm * dirMap[b] + _saIm[s][b] * saMap[b];
                        saMap[b] += kSa[b]; dirMap[b] += kDir[b];
                    }
                    for (var b = bands; b < NumChannels; b++) { xr[s][b][0] = xl[s][b][0]; xr[s][b][1] = xl[s][b][1]; }
                }
            }
            else
                for (var s = 0; s < NumSubsamples; s++) for (var b = 0; b < NumChannels; b++) { xr[s][b][0] = xl[s][b][0]; xr[s][b][1] = xl[s][b][1]; }
        }

        private void AddPan(float[][][] xl, float[][][] xr)
        {
            if (!_enablePan) return;
            var panBase = new float[NumChannels]; var panDelta = new float[NumChannels];
            for (var b = 0; b < NumChannels; b++)
            {
                var ifreq = DrmPsTables.pan_inv_freq[b]; var qclass = DrmPsTables.pan_quant_class[ifreq]; var prev = _prevPanIndex[ifreq]; var cur = _panIndex[ifreq];
                panBase[b] = prev >= 0 ? DrmPsTables.pan_pow_2_pos[prev * 5 + qclass] : DrmPsTables.pan_pow_2_neg[-prev * 5 + qclass];
                // 2^((a-b)/30) = 2^(a/30) / 2^(b/30); a and b can be negative
                if (cur >= 0) panDelta[b] = prev >= 0 ? DrmPsTables.pan_pow_2_30_pos[cur * 5 + qclass] * DrmPsTables.pan_pow_2_30_neg[prev * 5 + qclass] : DrmPsTables.pan_pow_2_30_pos[cur * 5 + qclass] * DrmPsTables.pan_pow_2_30_pos[-prev * 5 + qclass];
                else panDelta[b] = prev >= 0 ? DrmPsTables.pan_pow_2_30_neg[-cur * 5 + qclass] * DrmPsTables.pan_pow_2_30_neg[prev * 5 + qclass] : DrmPsTables.pan_pow_2_30_neg[-cur * 5 + qclass] * DrmPsTables.pan_pow_2_30_pos[-prev * 5 + qclass];
            }
            for (var s = 0; s < NumSubsamples; s++)
                for (var b = 0; b < NumChannels; b++)
                {
                    var tmp = panBase[b]; var coeff2 = 2.0f / (1.0f + tmp); var coeff1 = coeff2 * tmp;
                    xl[s][b][0] *= coeff1; xl[s][b][1] *= coeff1; xr[s][b][0] *= coeff2; xr[s][b][1] *= coeff2;
                    panBase[b] *= panDelta[b];                                          // 2^(a + k*b) = 2^a * 2^b * ... * 2^b
                }
        }

        /// <summary>
        /// Turns the mono QMF samples <paramref name="xl"/> into a left / right pair. <paramref name="guess"/> says the SBR data of this frame was corrupted: the stereo
        /// parameters are then guessed from the last good ones.
        /// </summary>
        public void Process(bool guess, float[][][] xl, float[][][] xr)
        {
            if (!_dataAvailable && !guess)
            {
                for (var s = 0; s < NumSubsamples; s++) for (var b = 0; b < NumChannels; b++) { xr[s][b][0] = xl[s][b][0]; xr[s][b][1] = xl[s][b][1]; }
                Array.Clear(_prevSaIndex); Array.Clear(_prevPanIndex); return;
            }
            if (!guess) { _saError = false; _panError = false; DeltaDecode(); } else { _saError = true; _panError = true; }
            _dataAvailable = false;
            CalcSaSideSignal(xl); AddAmbiance(xl, xr);
            if (_enableSa) { _lastHadSa = true; Array.Copy(_saIndex, _prevSaIndex, NumSaBands); } else _lastHadSa = false;
            if (_enablePan) { AddPan(xl, xr); _lastHadPan = true; Array.Copy(_panIndex, _prevPanIndex, NumPanBands); } else _lastHadPan = false;
        }
    }
}
