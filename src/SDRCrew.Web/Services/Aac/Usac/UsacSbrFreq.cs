// eSBR (USAC) frequency band tables: master, high/low resolution, noise bands.
// Algorithm after ISO/IEC 23003-3 7.5.5 / ISO/IEC 14496-3 4.6.18.3, structure after Ittiam libxaac (decoder/ixheaacd_freq_sca.c), Apache License 2.0,
// Copyright (c) 2018 Ittiam Systems Pvt. Ltd. See THIRD_PARTY_NOTICES.md.
using System;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>The SBR header parameters (sbr_info + sbr_header) that drive the frequency tables.</summary>
    internal sealed class UsacSbrHeader
    {
        public int AmpRes, XoverBand, PreProc, PvcMode;
        public int StartFreq, StopFreq, FreqScale, AlterScale, NoiseBands;
        public int LimiterBands, LimiterGains, InterpolFreq, SmoothingMode;

        public void CopyFrom(UsacSbrHeader o)
        {
            AmpRes = o.AmpRes; XoverBand = o.XoverBand; PreProc = o.PreProc; PvcMode = o.PvcMode;
            StartFreq = o.StartFreq; StopFreq = o.StopFreq; FreqScale = o.FreqScale; AlterScale = o.AlterScale; NoiseBands = o.NoiseBands;
            LimiterBands = o.LimiterBands; LimiterGains = o.LimiterGains; InterpolFreq = o.InterpolFreq; SmoothingMode = o.SmoothingMode;
        }
    }

    /// <summary>Frequency band tables derived from the SBR header.</summary>
    internal sealed class UsacSbrFreqBands
    {
        public const int MaxFreqCoeffs = 56, MaxNoiseCoeffs = 5;

        public readonly int[] Master = new int[MaxFreqCoeffs + 1];
        public int NumMf;
        public readonly int[] Lo = new int[MaxFreqCoeffs / 2 + 1];
        public readonly int[] Hi = new int[MaxFreqCoeffs + 1];
        public readonly int[] Noise = new int[MaxNoiseCoeffs + 1];
        public int NumLo, NumHi, NumNf;
        public int SubBandStart, SubBandEnd;
        /// <summary>First SBR sub-band of the previous frame (64 before the first frame).</summary>
        public int QmfSbPrev = 64;

        /// <summary>Band table of a resolution (0 = low, 1 = high).</summary>
        public int[] Table(int res) => res == 0 ? Lo : Hi;
        public int NumBands(int res) => res == 0 ? NumLo : NumHi;

        private static readonly int[][] VOffset =
        {
            new[] { -8, -7, -6, -5, -4, -3, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7 },                       // 16000
            new[] { -5, -4, -3, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13 },                       // 22050
            new[] { -5, -3, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13, 16 },                       // 24000
            new[] { -6, -4, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13, 16 },                       // 32000
            new[] { -1, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 11, 13, 15, 17, 19 },                         // 40000
            new[] { -4, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13, 16, 20 },                        // 44100..64000
            new[] { -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13, 16, 20, 24 },                        // 88200, 96000
            new[] { 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 13, 16, 20, 24, 28, 33 },                        // higher
        };

        private static int StartBand(int fsMapped, int startFreq, bool usf4)
        {
            var mult = usf4 ? 32 : 64;
            int k0Min;
            if (fsMapped < 32000) k0Min = (int)((double)((float)(3000 * 2 * mult) / fsMapped) + 0.5);
            else if (fsMapped < 64000) k0Min = (int)((double)((float)(4000 * 2 * mult) / fsMapped) + 0.5);
            else k0Min = (int)((double)((float)(5000 * 2 * mult) / fsMapped) + 0.5);
            int[] off;
            switch (fsMapped)
            {
                case 16000: off = VOffset[0]; break;
                case 22050: off = VOffset[1]; break;
                case 24000: off = VOffset[2]; break;
                case 32000: off = VOffset[3]; break;
                case 40000: off = VOffset[4]; break;
                case 44100: case 48000: case 64000: off = VOffset[5]; break;
                case 88200: case 96000: off = VOffset[6]; break;
                default: off = VOffset[7]; break;
            }
            return k0Min + off[startFreq];
        }

        private static int StopBand(int fs, int stopFreq, bool usf4)
        {
            int k1Min;
            if (usf4)
            {
                fs /= 2;
                if (fs < 32000) k1Min = (int)((double)((float)(6000 * 2 * 32) / fs) + 0.5);
                else if (fs < 64000) k1Min = (int)((double)((float)(8000 * 2 * 32) / fs) + 0.5);
                else k1Min = (int)((double)((float)(10000 * 2 * 32) / fs) + 0.5);
            }
            else
            {
                if (fs < 32000) k1Min = (int)((double)((float)(6000 * 2 * 64) / fs) + 0.5);
                else if (fs < 64000) k1Min = (int)((double)((float)(8000 * 2 * 64) / fs) + 0.5);
                else k1Min = (int)((double)((float)(10000 * 2 * 64) / fs) + 0.5);
            }
            var stop = new int[14];
            for (var i = 0; i <= 13; i++) stop[i] = (short)(k1Min * Math.Pow(64.0 / k1Min, i / 13.0) + 0.5);
            var diff = new int[13];
            for (var i = 0; i <= 12; i++) diff[i] = stop[i + 1] - stop[i];
            Array.Sort(diff);
            var result = k1Min;
            for (var i = 0; i < stopFreq; i++) result += diff[i];
            return result;
        }

        private static bool K0K2(int sampFreq, int startFreq, int stopFreq, bool usf4, out int k0, out int k2)
        {
            k0 = k2 = 0;
            var fs = sampFreq;
            if (usf4) fs /= 2;
            int fsMapped;
            if (fs >= 0 && fs < 18783) fsMapped = 16000;
            else if (fs < 23004) fsMapped = 22050;
            else if (fs < 27713) fsMapped = 24000;
            else if (fs < 35777) fsMapped = 32000;
            else if (fs < 42000) fsMapped = 40000;
            else if (fs < 46009) fsMapped = 44100;
            else if (fs < 55426) fsMapped = 48000;
            else if (fs < 75132) fsMapped = 64000;
            else if (fs < 92017) fsMapped = 88200;
            else fsMapped = 96000;
            k0 = StartBand(fsMapped, startFreq, usf4);
            if (stopFreq < 14) k2 = StopBand(sampFreq, stopFreq, usf4);
            else if (stopFreq == 14) k2 = 2 * k0;
            else k2 = 3 * k0;
            if (k2 > 64) k2 = 64;
            return true;
        }

        /// <summary>Band widths so that the bands grow geometrically from <paramref name="start"/> to <paramref name="stop"/>.</summary>
        private static void CalcBands(int[] diff, int start, int stop, int numBands)
        {
            var bandFactor = Math.Pow((double)start / stop, 1.0 / numBands);
            var previous = stop;
            var exact = (double)stop;
            for (var i = numBands - 1; i >= 0; i--)
            {
                exact *= bandFactor;
                var current = (int)Math.Floor(exact + 0.5);
                diff[i] = previous - current;
                previous = current;
            }
        }

        private static int Log2x4096(int k) => (int)Math.Round(Math.Log(k, 2.0) * 4096.0);

        /// <summary>Derives all tables from the header. Returns false if the parameters are invalid.</summary>
        public bool Calculate(UsacSbrHeader h, int outRate, bool usf4)
        {
            if (!K0K2(outRate, h.StartFreq, h.StopFreq, usf4, out var k0, out var k2)) return false;
            if (k2 > 64) k2 = 64;
            if (usf4)
            {
                if (k2 - k0 > MaxFreqCoeffs || k2 <= k0) return false;
            }
            else
            {
                if (k2 - k0 > 48 || k2 <= k0) return false;
                if (outRate == 44100 && k2 - k0 > 35) return false;
                if (outRate >= 48000 && k2 - k0 > 32) return false;
            }

            int numMf;
            if (h.FreqScale == 0)
            {
                int numBands, dk;
                if (h.AlterScale == 0) { dk = 1; numBands = k2 - k0; numBands -= numBands & 1; }
                else { dk = 2; numBands = (k2 - k0 + 2) >> 2; numBands <<= 1; }
                if (numBands < 1) return false;
                var k2Achieved = k0 + (numBands << (dk - 1));
                var k2Diff = k2 - k2Achieved;
                var vecDk = new int[numBands];
                for (var k = 0; k < numBands; k++) vecDk[k] = dk;
                var incr = 0; var kk = 0;
                if (k2Diff < 0) { incr = 1; kk = 0; }
                if (k2Diff > 0) { incr = -1; kk = numBands - 1; }
                while (k2Diff != 0) { vecDk[kk] -= incr; kk += incr; k2Diff += incr; }
                Master[0] = k0;
                for (var k = 1; k <= numBands; k++) Master[k] = Master[k - 1] + vecDk[k - 1];
                numMf = numBands;
            }
            else
            {
                var bands = h.FreqScale switch { 1 => 12, 2 => 10, 3 => 8, _ => 8 };
                if (usf4 && k0 < bands) bands = k0 - (k0 & 1);
                if (10000 * k2 > 22449 * k0)
                {
                    var k1 = k0 << 1;
                    var numBands0 = bands;
                    var numBands1 = bands * (Log2x4096(k2) - Log2x4096(k1));
                    if (h.AlterScale != 0) numBands1 = (int)(((long)numBands1 * 0x6276) >> 15);
                    numBands1 = (numBands1 + 0x1000) >> 13;
                    numBands1 <<= 1;
                    if (numBands0 < 1 || numBands1 < 1) return false;
                    var vecDk0 = new int[numBands0];
                    CalcBands(vecDk0, k0, k1, numBands0);
                    Array.Sort(vecDk0);
                    Master[0] = k0;
                    for (var k = 1; k <= numBands0; k++) Master[k] = Master[k - 1] + vecDk0[k - 1];
                    var vecDk1 = new int[numBands1];
                    CalcBands(vecDk1, k1, k2, numBands1);
                    Array.Sort(vecDk1);
                    if (vecDk1[0] < vecDk0[numBands0 - 1])
                    {
                        var change = vecDk0[numBands0 - 1] - vecDk1[0];
                        var temp = (vecDk1[numBands1 - 1] - vecDk1[0]) >> 1;
                        if (change > temp) change = temp;
                        vecDk1[0] += change;
                        vecDk1[numBands1 - 1] -= change;
                        Array.Sort(vecDk1);
                    }
                    Master[numBands0] = k1;
                    for (var k = 1; k <= numBands1; k++) Master[numBands0 + k] = Master[numBands0 + k - 1] + vecDk1[k - 1];
                    numMf = numBands0 + numBands1;
                }
                else
                {
                    var k1 = k2;
                    var numBands0 = bands * (Log2x4096(k1) - Log2x4096(k0));
                    numBands0 = (numBands0 + 0x1000) >> 13;
                    numBands0 <<= 1;
                    if (numBands0 < 1) return false;
                    var vecDk0 = new int[numBands0];
                    CalcBands(vecDk0, k0, k1, numBands0);
                    Array.Sort(vecDk0);
                    if (vecDk0[0] == 0) return false;
                    Master[0] = k0;
                    for (var k = 1; k <= numBands0; k++) Master[k] = Master[k - 1] + vecDk0[k - 1];
                    numMf = numBands0;
                }
            }
            if (numMf < 1 || numMf > MaxFreqCoeffs) return false;
            NumMf = numMf;
            if (usf4)
                for (var k = 1; k < numMf; k++)
                    if (!(Master[k] - Master[k - 1] <= k0 - 2)) return false;
            if (h.XoverBand > numMf) return false;

            // high / low resolution tables
            {
                var xo = h.XoverBand;
                var numHf = numMf - xo;
                var mi = xo;
                var loI = 0; var hiI = 0;
                Lo[0] = Hi[0] = Master[mi]; loI = 1; hiI = 1; mi++;
                var k = 1;
                if ((numHf & 1) != 0) { Lo[loI] = Hi[hiI] = Master[mi]; loI++; hiI++; mi++; k++; }
                for (; k <= numHf; k++)
                {
                    Hi[hiI++] = Master[mi++];
                    k++;
                    Lo[loI] = Hi[hiI] = Master[mi]; hiI++; mi++; loI++;
                }
                NumLo = (numHf + 1) >> 1;
                NumHi = numHf;
            }
            if (NumLo <= 0 || NumLo > MaxFreqCoeffs >> 1) return false;
            var lsb = Lo[0];
            var usb = Lo[NumLo];
            SubBandStart = lsb;
            if (lsb > (usf4 ? 16 : 32) || lsb >= usb) return false;

            // noise floor bands
            {
                var kx = Hi[0]; var kTop = Hi[NumHi];
                int temp;
                if (h.NoiseBands == 0) temp = 1;
                else
                {
                    temp = (Log2x4096(kTop) - Log2x4096(kx)) * h.NoiseBands;
                    temp = (temp + 0x800) >> 12;
                    if (temp == 0) temp = 1;
                }
                if (temp > MaxNoiseCoeffs) return false;
                NumNf = temp;
                var num = NumLo; var den = NumNf;
                var kn = 0; Noise[0] = Lo[0]; kn++;
                var ik = 0;
                for (; kn <= NumNf; kn++)
                {
                    ik += den != 0 ? num / den : 0;
                    Noise[kn] = Lo[ik];
                    num = NumLo - ik;
                    den--;
                }
            }
            SubBandEnd = usb;
            return true;
        }
    }
}
