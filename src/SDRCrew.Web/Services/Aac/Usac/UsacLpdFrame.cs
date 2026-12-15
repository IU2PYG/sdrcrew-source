using System;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>Syntax elements of one LPD channel stream (lpd_channel_stream of ISO/IEC 23003-3). Port of ixheaacd_acelp_bitparse.c (Apache-2.0).</summary>
    internal sealed class UsacLpdFrame
    {
        public int AcelpCoreMode, BpfControlInfo, CoreModeLast, FacDataPresent, ShortFacFlag;
        public bool FirstLpd;
        public readonly int[] Mod = new int[4];
        public readonly int[] Fac = new int[4 * 128];
        public readonly int[] FacData = new int[129];
        public readonly int[] MeanEnergy = new int[4];
        public readonly int[] AcbIndex = new int[16];
        public readonly int[] NoiseFactor = new int[4];
        public readonly int[] GlobalGain = new int[4];
        public readonly int[] TcxLg = new int[16];
        public readonly int[] Quant = new int[1024];
        public readonly int[] LtpFilteringFlag = new int[16];
        public readonly int[][] IcbIndex = new int[16][];
        public readonly int[] Gains = new int[16];
        public readonly int[] LpcIdx = new int[110];
        public bool ArithReset;
        public UsacLpdFrame() { for (var i = 0; i < 16; i++) IcbIndex[i] = new int[8]; }

        private static readonly byte[][] NumBitsCelp = {
            new byte[] { 5, 5, 5, 5 }, new byte[] { 9, 9, 5, 5 }, new byte[] { 9, 9, 9, 9 }, new byte[] { 13, 13, 9, 9 },
            new byte[] { 13, 13, 13, 13 }, new byte[] { 16, 16, 16, 16 }, new byte[] { 1, 5, 1, 5 }, new byte[] { 1, 5, 5, 5 } };

        private static int GetModeLpc(int lpcSet, AacBitReader br, ref int nkMode)
        {
            var mode = 0;
            switch (lpcSet)
            {
                case 4: mode = 0; break;
                case 0: case 2:
                    mode = br.Read(1); if (mode == 1) nkMode = 3; break;
                case 1:
                    if (br.Read(1) == 0) mode = nkMode = 2;
                    else if (br.Read(1) == 0) mode = nkMode = 0; else mode = nkMode = 1;
                    break;
                case 3:
                    if (br.Read(1) == 0) mode = nkMode = 1;
                    else if (br.Read(1) == 0) mode = nkMode = 0;
                    else { mode = br.Read(1) == 0 ? 2 : 3; nkMode = 2; }
                    break;
            }
            return mode;
        }

        private static void QnData(int nkMode, int[] qn, AacBitReader br)
        {
            switch (nkMode)
            {
                case 1:
                    for (var k = 0; k < 2; k++)
                    {
                        while (br.Read(1) == 1) { qn[k]++; if (qn[k] > 60) throw new AacException("LPC qn too large"); }
                        if (qn[k] > 0) qn[k]++;
                    }
                    break;
                case 0: case 2: case 3:
                    for (var k = 0; k < 2; k++) qn[k] = 2 + br.Read(2);
                    if (nkMode == 2)
                    {
                        for (var k = 0; k < 2; k++)
                            if (qn[k] > 4)
                            {
                                qn[k] = 0;
                                while (br.Read(1) == 1) { qn[k]++; if (qn[k] > 60) throw new AacException("LPC qn too large"); }
                                if (qn[k] > 0) qn[k] += 4;
                            }
                    }
                    else
                    {
                        for (var k = 0; k < 2; k++)
                            if (qn[k] > 4)
                            {
                                var ext = 0;
                                while (br.Read(1) == 1) { ext++; if (ext > 60) throw new AacException("LPC qn too large"); }
                                switch (ext) { case 0: qn[k] = 5; break; case 1: qn[k] = 6; break; case 2: qn[k] = 0; break; default: qn[k] = ext + 4; break; }
                            }
                    }
                    break;
            }
        }

        private void CodeBookIndices(int nkMode, ref int pos, AacBitReader br)
        {
            var qn = new int[2];
            QnData(nkMode, qn, br);
            LpcIdx[pos++] = qn[0]; LpcIdx[pos++] = qn[1];
            for (var k = 0; k < 2; k++)
            {
                if (qn[k] > 0)
                {
                    int nk, n;
                    if (qn[k] > 4) { nk = (qn[k] - 3) / 2; n = qn[k] - nk * 2; } else { nk = 0; n = qn[k]; }
                    if (4 * n > 32 || nk > 32) throw new AacException("LPC codebook too large");
                    LpcIdx[pos++] = br.Read(4 * n);
                    for (var i = 0; i < 8; i++) LpcIdx[pos++] = br.Read(nk);
                }
            }
        }

        private void LpcData(bool firstLpd, AacBitReader br)
        {
            var nkMode = 0; var j = 0;
            var modeLpc = GetModeLpc(4, br, ref nkMode);
            LpcIdx[j++] = br.Read(8);
            CodeBookIndices(nkMode, ref j, br);
            if (firstLpd)
            {
                modeLpc = GetModeLpc(0, br, ref nkMode);
                LpcIdx[j++] = modeLpc;
                if (modeLpc == 0) LpcIdx[j++] = br.Read(8);
                CodeBookIndices(nkMode, ref j, br);
            }
            if (Mod[0] < 3)
            {
                modeLpc = GetModeLpc(2, br, ref nkMode);
                LpcIdx[j++] = modeLpc;
                if (modeLpc == 0) LpcIdx[j++] = br.Read(8);
                CodeBookIndices(nkMode, ref j, br);
            }
            if (Mod[0] < 2)
            {
                modeLpc = GetModeLpc(1, br, ref nkMode);
                LpcIdx[j++] = modeLpc;
                if (modeLpc == 0) LpcIdx[j++] = br.Read(8);
                if (modeLpc != 1) CodeBookIndices(nkMode, ref j, br);
            }
            if (Mod[2] < 2)
            {
                modeLpc = GetModeLpc(3, br, ref nkMode);
                LpcIdx[j++] = modeLpc;
                if (modeLpc == 0) LpcIdx[j++] = br.Read(8);
                CodeBookIndices(nkMode, ref j, br);
            }
        }

        /// <summary>fac_data(): fac_length values in prm[prmOff ..].</summary>
        internal static void FacDecoding(int facLength, int[] prm, int prmOff, AacBitReader br)
        {
            var kv = new int[8];
            for (var i = 0; i < facLength; i += 8)
            {
                var qn = 0;
                while (br.Read(1) == 1) { qn++; if (qn > 60) throw new AacException("FAC qn too large"); }
                if (qn != 0) qn++;
                var nk = 0; var n = qn;
                if (qn > 4) { nk = (qn - 3) >> 1; n = qn - nk * 2; }
                if (4 * n > 32) throw new AacException("FAC codebook too large");
                var codeBookIndex = br.Read(4 * n);
                for (var j = 0; j < 8; j++) kv[j] = br.Read(nk);
                UsacAvq.RotatedGossetMtxDec(qn, codeBookIndex, kv, 0, prm, prmOff + i);
            }
        }

        private void AcelpDecoding(int k, int numSubfr, AacBitReader br)
        {
            var bits = NumBitsCelp[AcelpCoreMode];
            MeanEnergy[k] = br.Read(2);
            for (var sfr = 0; sfr < numSubfr; sfr++)
            {
                var kk = k * 4 + sfr;
                AcbIndex[kk] = (sfr == 0 || (numSubfr == 4 && sfr == 2)) ? br.Read(9) : br.Read(6);
                LtpFilteringFlag[kk] = br.Read(1);
                var icb = IcbIndex[kk];
                if (AcelpCoreMode == 5)
                {
                    icb[0] = br.Read(2); icb[1] = br.Read(2); icb[2] = br.Read(2); icb[3] = br.Read(2);
                    icb[4] = br.Read(14); icb[5] = br.Read(14); icb[6] = br.Read(14); icb[7] = br.Read(14);
                }
                else { icb[0] = br.Read(bits[0]); icb[1] = br.Read(bits[1]); icb[2] = br.Read(bits[2]); icb[3] = br.Read(bits[3]); }
                Gains[kk] = br.Read(7);
            }
        }

        /// <summary>
        /// Parses lpd_channel_stream(). <paramref name="modePrev"/> is the mode of the last sub frame of the previous LPD frame (state of the decoder),
        /// <paramref name="lenSubfrm"/> the length of a quarter frame (256 or 192), <paramref name="numSubfr"/> the number of 64 sample ACELP sub frames in it (4 or 3).
        /// </summary>
        public void Parse(AacBitReader br, byte[] au, UsacArithmeticDecoder arith, bool indep, int modePrev, int lenSubfrm, int numSubfr, int ccfl)
        {
            AcelpCoreMode = br.Read(3);
            var lpdMode = br.Read(5);
            if (lpdMode > 25) throw new AacException("bad lpd_mode");
            if (lpdMode == 25) { Mod[0] = Mod[1] = Mod[2] = Mod[3] = 3; }
            else if (lpdMode == 24) { Mod[0] = Mod[1] = Mod[2] = Mod[3] = 2; }
            else if (lpdMode >= 20) { Mod[0] = lpdMode & 1; Mod[1] = (lpdMode >> 1) & 1; Mod[2] = Mod[3] = 2; }
            else if (lpdMode >= 16) { Mod[0] = Mod[1] = 2; Mod[2] = lpdMode & 1; Mod[3] = (lpdMode >> 1) & 1; }
            else { Mod[0] = lpdMode & 1; Mod[1] = (lpdMode >> 1) & 1; Mod[2] = (lpdMode >> 2) & 1; Mod[3] = (lpdMode >> 3) & 1; }

            BpfControlInfo = br.Read(1);
            CoreModeLast = br.Read(1);
            FacDataPresent = br.Read(1);
            FirstLpd = CoreModeLast == 0;

            var quantOff = 0; var firstTcx = true; var k = 0; var lastLpdMode = modePrev;
            Array.Clear(Quant);
            while (k < 4)
            {
                if (k == 0)
                {
                    if (CoreModeLast == 1 && FacDataPresent == 1) FacDecoding(lenSubfrm / 2, Fac, k * 128, br);
                }
                else if ((lastLpdMode == 0 && Mod[k] > 0) || (lastLpdMode > 0 && Mod[k] == 0)) FacDecoding(lenSubfrm / 2, Fac, k * 128, br);

                if (Mod[k] == 0)
                {
                    AcelpDecoding(k, numSubfr, br);
                    lastLpdMode = 0; TcxLg[k] = 0; k += 1;
                }
                else
                {
                    // tcx_coding
                    NoiseFactor[k] = br.Read(3);
                    GlobalGain[k] = br.Read(7);
                    TcxLg[k] = lenSubfrm * (1 << (Mod[k] - 1));
                    if (firstTcx) ArithReset = indep || br.ReadBool();
                    arith.MapContext(TcxLg[k], firstTcx && ArithReset);
                    br.Pos = arith.DecodeBlock(au, br.Pos, au.Length * 8, TcxLg[k], TcxLg[k], Quant, quantOff);
                    lastLpdMode = Mod[k];
                    quantOff += TcxLg[k];
                    var cnt = 1 << (Mod[k] - 1);
                    for (var ii = 0; ii < cnt - 1; ii++) TcxLg[k + 1 + ii] = 0;
                    k += cnt; firstTcx = false;
                }
            }

            LpcData(FirstLpd, br);

            ShortFacFlag = 0;
            Array.Clear(FacData);
            if (CoreModeLast == 0 && FacDataPresent == 1)
            {
                ShortFacFlag = br.Read(1);
                var facLength = ShortFacFlag != 0 ? ccfl / 16 : ccfl / 8;
                FacData[0] = br.Read(7);
                if (FacData[0] > 128) throw new AacException("bad FAC gain");
                FacDecoding(facLength, FacData, 1, br);
            }
        }
    }
}
