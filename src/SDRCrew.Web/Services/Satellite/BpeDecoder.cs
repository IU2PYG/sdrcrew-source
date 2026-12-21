using System;

namespace SDRCrew.Web.Services.Satellite;

/// <summary>
/// Immagine ricostruita da un flusso BPE (compressione immagini CCSDS 122.0-B).
/// I pixel sono già limitati all'intervallo della profondità dichiarata nel flusso.
/// </summary>
internal sealed class BpeImage
{
    public int Width;
    public int Height;
    public int Depth;
    public bool Signed;
    public int[] Pixels = Array.Empty<int>();
}

/// <summary>
/// Decodificatore del Bit Plane Encoder CCSDS 122.0-B (immagini compresse di PROBA-V
/// VEGETATION). Porta in C# la logica della libreria BPE dell'Università del Nebraska
/// che SatDump include; la numerazione, i campi a bit e le conversioni seguono il codice
/// originale, così lo stesso flusso dà gli stessi pixel.
/// </summary>
internal sealed partial class BpeDecoder
{
    internal sealed class BpeException : Exception
    {
        public BpeException(string m) : base(m) { }
    }

    // ---------------- flusso di bit ----------------
    byte[] buf = Array.Empty<byte>();
    int bufPos;
    uint byteBuffer;
    int alignBits;            // bit che restano da leggere nel byte corrente
    uint segBitCounter;
    uint totalBitCounter;
    bool rateReached;
    bool segmentFull;
    uint allowedBits;         // DecodingAllowedBitsSizeInSegment
    int bitPlane;             // PtrCoding->BitPlane (persistente fra i segmenti)

    // ---------------- intestazione (persiste fra i segmenti) ----------------
    bool hStart, hEnd;
    int hBitDepthDC, hBitDepthAC;
    bool hPart2, hPart3, hPart4;
    int hPadRows;
    uint hSegByteLimit;
    bool hDcStop;
    int hBitPlaneStop, hStageStop;
    bool hUseFill;
    uint hS = 256;
    bool hOptDc = true, hOptAc = true;
    bool hInteger = true;     // DWTType == INTEGER_WAVELET
    bool hSigned;
    int hPixelDepth = 8;
    int hImageWidth = 2048;
    bool hTranspose;
    int hCodewordLen2;
    bool hCustomFlag;
    // pesi personalizzati: HH1 HL1 LH1 HH2 HL2 LH2 HH3 HL3 LH3 LL3
    int cwHH1 = 0, cwHL1 = 1, cwLH1 = 1, cwHH2 = 1, cwHL2 = 2, cwLH2 = 2, cwHH3 = 2, cwHL3 = 3, cwLH3 = 3, cwLL3 = 3;
    int hStageStopDefault = 3;

    // ---------------- stato della decodifica ----------------
    int quantQ;               // QuantizationFactorQ (6 bit)
    int nBits;                // N
    int imageRows, imageWidth, padCols;
    bool altStageStop;

    // posizione di arresto (rate raggiunto)
    int stopPlane = -1;
    int stopBlock = -1;
    bool locationFind;
    int stopX = -1, stopY = -1;
    int stoppedStage = 10;

    // ---------------- strutture dei blocchi ----------------
    internal sealed class Blk
    {
        public int[][] B = null!;
        public float[][] F = null!;
        public uint MappedDC, ShiftedDC;
        public float DcRemainder;
        public ushort BitMaxAC, MappedAC;
        public int TypeP, TranB, TranD, TranGi;
        public int[] TypeC = new int[3];
        public int[] TranH = new int[3];
        public int[][] TypeHij = { new int[4], new int[4], new int[4] };
        public int ParentRef, ParentLen, ChildRef, ChildLen;
        public int[] GrandRef = new int[3];
        public int[] GrandLen = new int[3];
    }

    struct Sym
    {
        public int Val, Len, Mapped, Type;
    }

    const int TypeP_ = 1, TranB_ = 2, TranD_ = 3, TypeCi_ = 4, TranGi_ = 5, TranHi_ = 6, TypeHij_ = 7;

    static readonly int[] Bit2 = { 0, 2, 1, 3 };
    static readonly int[] Bit3 = { 1, 4, 0, 5, 2, 6, 3, 7 };
    static readonly int[] Bit3TranD = { 0, 3, 0, 4, 1, 5, 2, 6 };
    static readonly int[] Bit4TypeCi = { 10, 1, 3, 6, 2, 5, 9, 12, 0, 8, 7, 13, 4, 14, 11, 15 };
    static readonly int[] Bit4Hij = { 0, 1, 3, 6, 2, 5, 9, 11, 0, 8, 7, 12, 4, 13, 10, 14 };

    // ======================================================================
    //  Lettura bit
    // ======================================================================
    int GetByte()
    {
        if (bufPos >= buf.Length) return 0;
        return buf[bufPos++];
    }

    uint BitsRead(int length)
    {
        uint bit = 0;
        if (length == 0 || segmentFull) return 0;
        if (rateReached) return 0;
        for (int i = 0; i < length; i++)
        {
            if (alignBits == 0)
            {
                if (bufPos >= buf.Length) throw new BpeException("flusso troncato");
                byteBuffer = buf[bufPos++];
                alignBits = 8;
            }
            bit <<= 1;
            bit += (byteBuffer >> (alignBits - 1)) & 1u;
            alignBits--;
            segBitCounter++;
            totalBitCounter++;
            if (segBitCounter >= allowedBits && allowedBits != 0)
            {
                uint cur = (segBitCounter + (uint)alignBits) / 8;
                rateReached = true;
                stopPlane = (sbyte)(bitPlane - 1);
                bit <<= (length - i - 1);
                while (cur < hSegByteLimit)
                {
                    GetByte();
                    cur++;
                }
                segmentFull = true;
                return bit;
            }
        }
        return bit;
    }

    bool StopHit() => stopPlane != -1 && rateReached && !locationFind;

    void SetStop(int block, int x, int y)
    {
        stopBlock = block;
        stopX = x;
        stopY = y;
        locationFind = true;
    }

    // ======================================================================
    //  Intestazione
    // ======================================================================
    void HeaderReadin()
    {
        hStart = BitsRead(1) != 0;
        hEnd = BitsRead(1) != 0;
        BitsRead(8);                      // SegmentCount
        hBitDepthDC = (int)BitsRead(5);
        hBitDepthAC = (int)BitsRead(5);
        BitsRead(1);                      // riservato
        hPart2 = BitsRead(1) != 0;
        hPart3 = BitsRead(1) != 0;
        hPart4 = BitsRead(1) != 0;
        if (hEnd)
        {
            hPadRows = (int)BitsRead(3);
            BitsRead(5);
        }
        if (hPart2)
        {
            hSegByteLimit = BitsRead(27);
            hDcStop = BitsRead(1) != 0;
            hBitPlaneStop = (int)BitsRead(5);
            hStageStop = (int)BitsRead(2);
            hUseFill = BitsRead(1) != 0;
            BitsRead(4);
        }
        if (hPart3)
        {
            hS = BitsRead(20);
            // BitsPerPixel è 0 in decodifica
            allowedBits = 0;
            if (hSegByteLimit != 0) allowedBits = hSegByteLimit << 3;
            hOptDc = BitsRead(1) != 0;
            hOptAc = BitsRead(1) != 0;
            BitsRead(2);
        }
        else
        {
            hSegByteLimit = 0;
        }
        if (hPart4)
        {
            hInteger = BitsRead(1) != 0;
            BitsRead(2);
            hSigned = BitsRead(1) != 0;
            hPixelDepth = (int)BitsRead(4);
            hImageWidth = (int)BitsRead(20);
            hTranspose = BitsRead(1) != 0;
            hCodewordLen2 = (int)BitsRead(2);
            BitsRead(1);
            uint flag = BitsRead(1);
            hCustomFlag = flag != 0;
            if (flag != 0)
            {
                cwHH1 = (int)BitsRead(2);
                cwHL1 = (int)BitsRead(2);
                cwLH1 = (int)BitsRead(2);
                cwHH2 = (int)BitsRead(2);
                cwHL2 = (int)BitsRead(2);
                cwLH2 = (int)BitsRead(2);
                cwHH3 = (int)BitsRead(2);
                cwHL3 = (int)BitsRead(2);
                cwLH3 = (int)BitsRead(2);
                cwLL3 = (int)BitsRead(2);
            }
            else
            {
                BitsRead(20);
            }
            BitsRead(11);
        }
        stopPlane = -1;
        stopBlock = -1;
        locationFind = false;
        stopX = -1;
        stopY = -1;
    }

    // ======================================================================
    //  Complemento a due
    // ======================================================================
    static int DeConvTwosComp(uint complement, int leftmost)
    {
        if (leftmost >= 32 || leftmost == 0) throw new BpeException("profondità DC non valida");
        if (((1u << (leftmost - 1)) & complement) == 0) return unchecked((int)complement);
        uint temp = 0;
        for (int i = 0; i < leftmost; i++)
        {
            temp <<= 1;
            temp++;
        }
        return unchecked(-(int)(((~complement) & temp) + 1));
    }

    // ======================================================================
    //  DC
    // ======================================================================
    void DcGaggleDecoding(Blk[] bi, int start, int gaggles, int idLength)
    {
        uint tw = BitsRead(idLength);
        int minK = (byte)tw;
        bool uncoded = (idLength == 1 && minK == 1) || (idLength == 2 && minK == 3) ||
                       (idLength == 3 && minK == 7) || (idLength == 4 && minK == 15);
        for (int i = start; i < start + gaggles; i++)
        {
            if (uncoded || i == 0)
            {
                tw = BitsRead(nBits);
                bi[i].MappedDC = tw;
            }
            else
            {
                int counter = 0;
                tw = BitsRead(1);
                while (tw == 0 && !rateReached)
                {
                    counter++;
                    tw = BitsRead(1);
                }
                if (rateReached) break;
                bi[i].MappedDC = (uint)counter;
                bi[i].MappedDC <<= minK;
            }
        }
        if (!uncoded && !rateReached)
        {
            for (int i = Math.Max(start, 1); i < start + gaggles; i++)
            {
                tw = BitsRead(minK);
                bi[i].MappedDC += tw;
                if (rateReached) break;
            }
        }
    }

    void DcEntropyDecoder(Blk[] bi)
    {
        int idLength;
        if (nBits == 2) idLength = 1;
        else if (nBits <= 4) idLength = 2;
        else if (nBits <= 8) idLength = 3;
        else if (nBits <= 10) idLength = 4;
        else throw new BpeException("N DC non valido");
        int start = 0;
        while (start < hS)
        {
            int gaggles = (int)Math.Min(16u, hS - (uint)start);
            DcGaggleDecoding(bi, start, gaggles, idLength);
            start += gaggles;
        }
    }

    void DpcmDcDeMapper(Blk[] bi, int size, int n)
    {
        uint xMax = (1u << (n - 1)) - 1;
        int xMin = -(1 << (n - 1));
        uint bits1 = 0;
        bi[0].ShiftedDC = bi[0].MappedDC;
        for (int i = 0; i < n - 1; i++) bits1 = (bits1 << 1) + 1;
        if ((bi[0].ShiftedDC & (1u << (n - 1))) > 0)
            bi[0].ShiftedDC = unchecked((uint)(-(short)(((bi[0].ShiftedDC ^ bits1) & bits1) + 1)));
        for (int i = 1; i < size; i++)
        {
            uint prev = bi[i - 1].ShiftedDC;
            uint a = unchecked(prev - (uint)xMin);
            uint b = unchecked(xMax - prev);
            int theta = unchecked((int)Math.Min(a, b));
            int diff;
            uint mapped = bi[i].MappedDC;
            if (mapped > unchecked((uint)(2 * theta)))
            {
                if (unchecked((int)prev) < 0) diff = unchecked((int)(mapped - (uint)theta));
                else diff = unchecked((int)((uint)theta - mapped));
            }
            else
            {
                if ((mapped & 1) == 0) diff = (int)(mapped / 2);
                else diff = -(int)(unchecked(mapped + 1)) / 2;
            }
            bi[i].ShiftedDC = unchecked((uint)(diff + (int)prev));
        }
    }

    void DcDeCoding(Blk[] bi)
    {
        int depthDC = hBitDepthDC;
        int depthAC = hBitDepthAC;
        for (int i = 0; i < hS; i++) bi[i].DcRemainder = 0;
        int qPrime;
        if (depthDC <= 3) qPrime = 0;
        else if (depthDC - (1 + (depthAC >> 1)) <= 1 && depthDC > 3) qPrime = depthDC - 3;
        else if (depthDC - (1 + (depthAC >> 1)) > 10 && depthDC > 3) qPrime = depthDC - 10;
        else qPrime = 1 + (depthAC >> 1);
        qPrime &= 0xFFFF;
        if (hInteger) quantQ = Math.Max(qPrime, cwLL3);
        else quantQ = qPrime;
        quantQ &= 0x3F;
        nBits = Math.Max(hBitDepthDC - quantQ, 1);
        if (nBits == 1)
        {
            for (int i = 0; i < hS; i++) bi[i].ShiftedDC = BitsRead(1);
        }
        else
        {
            DcEntropyDecoder(bi);
            DpcmDcDeMapper(bi, (int)hS, nBits);
        }
        if (quantQ > hBitDepthAC)
        {
            int numAdd = hInteger ? quantQ - Math.Max(hBitDepthAC, cwLL3) : quantQ - hBitDepthAC;
            for (int i = 0; i < numAdd; i++)
                for (int k = 0; k < hS; k++)
                {
                    uint tw = BitsRead(1);
                    bi[k].DcRemainder += unchecked(tw << (quantQ - i - 1));
                }
        }
        nBits = (hBitDepthDC - quantQ) & 0xFF;
        for (int i = 0; i < hS; i++)
        {
            bi[i].ShiftedDC <<= quantQ;
            bi[i].B[0][0] = DeConvTwosComp(bi[i].ShiftedDC, hBitDepthDC);
        }
    }

    // ======================================================================
    //  AC
    // ======================================================================
    void AcGaggleDecoding(Blk[] bi, int start, int gaggles, int idLength)
    {
        uint tw = BitsRead(idLength);
        int minK = (byte)tw;
        bool uncoded = (idLength == 1 && minK == 1) || (idLength == 2 && minK == 3) ||
                       (idLength == 3 && minK == 7) || (idLength == 4 && minK == 15);
        for (int i = start; i < start + gaggles; i++)
        {
            if (uncoded || i == 0)
            {
                tw = BitsRead(nBits);
                bi[i].MappedAC = (ushort)tw;
                if (rateReached) return;
            }
            else
            {
                int counter = 0;
                tw = BitsRead(1);
                while (tw == 0 && !rateReached)
                {
                    counter++;
                    tw = BitsRead(1);
                }
                if (rateReached) break;
                bi[i].MappedAC = (ushort)counter;
                bi[i].MappedAC = (ushort)(bi[i].MappedAC << minK);
            }
        }
        if (rateReached) return;
        if (!uncoded && !rateReached)
        {
            for (int i = Math.Max(start, 1); i < start + gaggles; i++)
            {
                tw = BitsRead(minK);
                bi[i].MappedAC = (ushort)(bi[i].MappedAC + (ushort)tw);
                if (rateReached) break;
            }
        }
    }

    void DpcmAcDeMapper(Blk[] bi, int size, int n)
    {
        int xMin = 0;
        int xMax = (1 << n) - 1;
        bi[0].BitMaxAC = (byte)bi[0].MappedAC;
        for (int i = 1; i < size; i++)
        {
            short theta = (short)Math.Min(bi[i - 1].BitMaxAC - xMin, xMax - bi[i - 1].BitMaxAC);
            short diff;
            int mapped = bi[i].MappedAC;
            if ((mapped & 1) == 0)
            {
                diff = (short)(mapped / 2);
                if (diff >= 0 && diff <= theta)
                {
                    bi[i].BitMaxAC = (ushort)(diff + bi[i - 1].BitMaxAC);
                    continue;
                }
            }
            else
            {
                diff = (short)(-(short)((mapped + 1) / 2));
                if (diff <= 0 && diff >= -theta)
                {
                    bi[i].BitMaxAC = (ushort)(diff + bi[i - 1].BitMaxAC);
                    continue;
                }
            }
            diff = (short)(mapped - theta);
            bi[i].BitMaxAC = (ushort)(diff + bi[i - 1].BitMaxAC);
            if (bi[i].BitMaxAC < xMin || bi[i].BitMaxAC > xMax)
            {
                diff = (short)(-diff);
                bi[i].BitMaxAC = (ushort)(diff + bi[i - 1].BitMaxAC);
            }
        }
    }

    void AcDepthDecoder(Blk[] bi)
    {
        nBits = 0;
        while ((hBitDepthAC >> nBits) > 0) nBits++;
        int idLength;
        if (nBits == 2) idLength = 1;
        else if (nBits <= 4) idLength = 2;
        else if (nBits <= 5) idLength = 3;
        else throw new BpeException("N AC non valido");
        int start = 0;
        while (start < hS)
        {
            int gaggles = (int)Math.Min(16u, hS - (uint)start);
            AcGaggleDecoding(bi, start, gaggles, idLength);
            start += gaggles;
        }
        DpcmAcDeMapper(bi, (int)hS, nBits);
    }

    void CheckUseFill()
    {
        if (hSegByteLimit != 0 && hUseFill)
        {
            if ((hSegByteLimit << 3) < segBitCounter)
            {
                int remainder = (int)(segBitCounter - (hSegByteLimit << 3));
                while (remainder > 0)
                {
                    BitsRead(1);
                    if (segmentFull) return;
                }
            }
        }
    }

    void AcBpeDecoding(Blk[] bi)
    {
        if (rateReached) return;
        if (hBitDepthAC != 0)
        {
            if (hBitDepthAC == 1)
            {
                for (int i = 0; i < hS; i++)
                {
                    uint tw1 = BitsRead(1);
                    bi[i].BitMaxAC = (byte)tw1;
                }
            }
            else
            {
                AcDepthDecoder(bi);
            }
        }
        if (segmentFull) return;
        for (int plane = hBitDepthAC; plane > 0; plane--)
        {
            if (hBitPlaneStop == plane) return;
            if (segmentFull || rateReached) return;
            bitPlane = plane;
            if (plane <= quantQ && (!hInteger || (quantQ > cwLL3 && cwLL3 < plane)))
            {
                for (int i = 0; i < hS; i++)
                {
                    if (segmentFull) break;
                    uint tw = BitsRead(1);
                    bi[i].DcRemainder += (ushort)(tw << (plane - 1));
                }
            }
            if (!segmentFull) StagesDeCoding(bi);
        }
        CheckUseFill();
    }

    // ======================================================================
    //  Simboli e Rice
    // ======================================================================
    static void DeMappingPattern(ref Sym s)
    {
        switch (s.Len)
        {
            case 1:
                s.Val = s.Mapped;
                break;
            case 2:
                for (int i = 0; i < 4; i++)
                    if (s.Mapped == Bit2[i]) { s.Val = i; break; }
                break;
            case 3:
                if (s.Type == TranD_)
                {
                    for (int i = 1; i < 8; i++)
                        if (s.Mapped == Bit3TranD[i]) { s.Val = i; break; }
                }
                else
                {
                    for (int i = 0; i < 8; i++)
                        if (s.Mapped == Bit3[i]) { s.Val = i; break; }
                }
                break;
            case 4:
                if (s.Type == TypeCi_)
                {
                    for (int i = 0; i < 16; i++)
                        if (s.Mapped == Bit4TypeCi[i]) { s.Val = i; break; }
                }
                else if (s.Type == TranHi_ || s.Type == TypeHij_)
                {
                    for (int i = 1; i < 16; i++)
                        if (s.Mapped == Bit4Hij[i]) { s.Val = i; break; }
                }
                break;
            default:
                throw new BpeException("pattern non valido");
        }
        s.Val &= 0xF;
    }

    uint RiceDecoding(int bitLength, byte[] opt)
    {
        uint w;
        uint i;
        switch (bitLength)
        {
            case 0:
                return 0;
            case 1:
                return BitsRead(1);
            case 2:
                switch (opt[0])
                {
                    case 1:
                        w = BitsRead(2);
                        if (rateReached) return 0;
                        return w;
                    case 0:
                        w = 0;
                        for (i = 0; i < 3; i++)
                        {
                            w = BitsRead(1);
                            if (rateReached) return 0;
                            if (w == 1) break;
                        }
                        return i;
                    default:
                        throw new BpeException("opzione Rice non valida");
                }
            case 3:
                switch (opt[1])
                {
                    case 3:
                        w = BitsRead(3);
                        if (rateReached) return 0;
                        return w;
                    case 1:
                        w = BitsRead(2);
                        if (rateReached) return 0;
                        if ((w & 0x2) > 0)
                            return (w & 0x1) == 0 ? 0u : 1u;
                        if ((w & 0x1) > 0)
                        {
                            w = BitsRead(1);
                            if (rateReached) return 0;
                            return w > 0 ? 3u : 2u;
                        }
                        w = BitsRead(2);
                        if (rateReached) return 0;
                        switch (w)
                        {
                            case 0x2: return 4;
                            case 0x3: return 5;
                            case 0x0: return 6;
                            default: return 7;
                        }
                    case 0:
                        w = 0;
                        for (i = 0; i < 3; i++)
                        {
                            w = BitsRead(1);
                            if (rateReached) return 0;
                            if (w == 1) break;
                        }
                        if (w == 1) return i;
                        w = BitsRead(2);
                        if (rateReached) return 0;
                        if (w != 3) return w + 3;
                        w = BitsRead(1);
                        return w == 0 ? 6u : 7u;
                }
                // senza corrispondenza il codice originale prosegue nel ramo di 4 bit
                return RiceFour(opt);
            case 4:
                return RiceFour(opt);
            default:
                throw new BpeException("lunghezza Rice non valida");
        }
    }

    uint RiceFour(byte[] opt)
    {
        uint w;
        uint i;
        switch (opt[2])
        {
            case 3:
                w = BitsRead(4);
                if (rateReached) return 0;
                return w;
            case 2:
                w = BitsRead(3);
                if (rateReached) return 0;
                if ((w & 0x4) > 0) return w & 0x3;
                if ((w & 0x2) > 0)
                {
                    if ((w & 0x1) == 0)
                    {
                        w = BitsRead(1);
                        if (rateReached) return 0;
                        return w == 0 ? 4u : 5u;
                    }
                    w = BitsRead(1);
                    if (rateReached) return 0;
                    return w == 0 ? 6u : 7u;
                }
                if ((w & 0x1) == 1)
                {
                    w = BitsRead(2);
                    if (rateReached) return 0;
                    return 8 + w;
                }
                w = BitsRead(2);
                if (rateReached) return 0;
                return 12 + w;
            case 1:
                w = BitsRead(2);
                if (rateReached) return 0;
                if (w >= 2) return w == 2 ? 0u : 1u;
                if ((w & 1) == 1)
                {
                    w = BitsRead(1);
                    if (rateReached) return 0;
                    return w == 0 ? 2u : 3u;
                }
                w = BitsRead(2);
                if (rateReached) return 0;
                if ((w & 0x2) > 0) return (w & 0x1) == 0 ? 4u : 5u;
                if ((w & 0x1) == 0)
                {
                    w = BitsRead(2);
                    if (rateReached) return 0;
                    return 6 + w;
                }
                w = BitsRead(2);
                if (rateReached) return 0;
                if (w == 0) return 10;
                if (w == 1) return 11;
                if (w == 2)
                {
                    w = BitsRead(1);
                    if (rateReached) return 0;
                    return w == 0 ? 12u : 13u;
                }
                w = BitsRead(1);
                if (rateReached) return 0;
                return w == 0 ? 14u : 15u;
            case 0:
                w = 0;
                for (i = 0; i < 4; i++)
                {
                    w = BitsRead(1);
                    if (rateReached) return 0;
                    if (w == 1) break;
                }
                if (i != 4) return i;
                w = BitsRead(3);
                if (rateReached) return 0;
                if ((w & 0x4) == 0) return 4 + w;
                uint dec = w << 1;
                w = BitsRead(1);
                if (rateReached) return 0;
                return dec + w;
            default:
                throw new BpeException("opzione Rice non valida");
        }
    }

    // ======================================================================
    //  Fasi dei bit-plane
    // ======================================================================
    bool WeightSkip3(int i, int bp) =>
        (i == 0 && cwHL3 >= bp) || (i == 1 && cwLH3 >= bp) || (i == 2 && cwHH3 >= bp);

    bool WeightSkip2Both(int i, int bp) =>
        (i == 0 && cwHL2 >= bp && cwHL1 >= bp) ||
        (i == 1 && cwLH2 >= bp && cwLH1 >= bp) ||
        (i == 2 && cwHH2 >= bp && cwHH1 >= bp);

    bool WeightSkip2(int i, int bp) =>
        (i == 0 && cwHL2 >= bp) || (i == 1 && cwLH2 >= bp) || (i == 2 && cwHH2 >= bp);

    bool WeightSkip1(int i, int bp) =>
        (i == 0 && cwHL1 >= bp) || (i == 1 && cwLH1 >= bp) || (i == 2 && cwHH1 >= bp);

    void StagesDeCodingGaggles1(Blk[] bi, int off, int blocks, byte[] opt, bool[] flagOpt)
    {
        int bp = bitPlane;
        for (int blockSeq = 0; blockSeq < blocks; blockSeq++)
        {
            Blk b = bi[off + blockSeq];
            if (b.BitMaxAC < bp) continue;
            int counter = 0;
            int refCounter = 0;
            for (int i = 0; i < 3; i++)
            {
                if (hInteger && WeightSkip3(i, bp)) continue;
                refCounter++;
                if ((b.TypeP & (1 << (2 - i))) == 0) counter++;
            }
            if (refCounter != 0)
            {
                if (counter != 0)
                {
                    uint tw;
                    if (counter != 1)
                    {
                        if (!flagOpt[counter - 2])
                        {
                            flagOpt[counter - 2] = true;
                            tw = counter == 2 ? BitsRead(1) : BitsRead(2);
                            opt[counter - 2] = (byte)tw;
                            if (StopHit()) { SetStop(blockSeq, 0, 1); return; }
                        }
                    }
                    tw = RiceDecoding(counter, opt);
                    if (StopHit()) { SetStop(blockSeq, 0, 1); return; }
                    Sym sym = default;
                    sym.Mapped = (int)(tw & 0xF);
                    sym.Len = counter;
                    sym.Type = TypeP_;
                    DeMappingPattern(ref sym);
                    for (int i = 0; i < 3; i++)
                    {
                        if (hInteger && WeightSkip3(i, bp)) continue;
                        int tx = i >= 1 ? 1 : 0;
                        int ty = i != 1 ? 1 : 0;
                        if ((b.TypeP & (1 << (2 - i))) == 0)
                        {
                            uint bitVal = (uint)(sym.Val & (1 << (counter - 1)));
                            counter--;
                            if (bitVal > 0)
                            {
                                b.B[tx][ty] += 1 << (bp - 1);
                                b.TypeP = (b.TypeP + (1 << (2 - i))) & 7;
                                uint sign = BitsRead(1);
                                if (sign == 1) b.B[tx][ty] = -b.B[tx][ty];
                                if (StopHit()) { SetStop(blockSeq, tx, ty); return; }
                            }
                        }
                        else
                        {
                            b.ParentRef = (b.ParentRef + (1 << (2 - i))) & 0xF;
                            b.ParentLen = (b.ParentLen + 1) & 3;
                        }
                        if (StopHit()) { SetStop(blockSeq, tx, ty); return; }
                    }
                }
                else
                {
                    b.ParentLen = refCounter & 3;
                    b.ParentRef = 0;
                    if (hInteger)
                    {
                        for (int i = 0; i < 3; i++)
                        {
                            if (i == 0 && cwHL3 < bp) b.ParentRef = (b.ParentRef + 0x4) & 0xF;
                            if (i == 1 && cwLH3 < bp) b.ParentRef = (b.ParentRef + 0x2) & 0xF;
                            if (i == 2 && cwHH3 < bp) b.ParentRef = (b.ParentRef + 0x1) & 0xF;
                        }
                    }
                    else
                    {
                        b.ParentRef = 0x7;
                    }
                }
            }
        }
    }

    void TranDStop(Blk b, int blockSeq)
    {
        stopBlock = blockSeq;
        if ((b.TranD & 0x4) == 0) { stopX = 0; stopY = 2; }
        else if ((b.TranD & 0x2) == 0) { stopX = 2; stopY = 0; }
        else { stopX = 2; stopY = 2; }
        locationFind = true;
    }

    void TranGiStop(Blk b, int blockSeq)
    {
        stopBlock = blockSeq;
        if ((b.TranGi & 0x4) == 0) { stopX = 0; stopY = 4; }
        else if ((b.TranGi & 0x2) == 0) { stopX = 4; stopY = 0; }
        else { stopX = 4; stopY = 4; }
        locationFind = true;
    }

    void StagesDeCodingGaggles2(Blk[] bi, int off, int blocks, byte[] opt, bool[] flagOpt)
    {
        int bp = bitPlane;
        if (hStageStop < 1 && (hBitPlaneStop == bp - 1 || altStageStop)) return;
        for (int blockSeq = 0; blockSeq < blocks; blockSeq++)
        {
            Blk b = bi[off + blockSeq];
            if (b.BitMaxAC < bp) continue;
            bool flag = false;
            int counter = 0;
            for (int i = 0; i < 3; i++)
            {
                if (hInteger && WeightSkip2Both(i, bp)) continue;
                flag = true;
                if ((b.TranD & (1 << (2 - i))) == 0) counter++;
            }
            if (StopHit()) { SetStop(blockSeq, 0, 2); return; }
            if (!flag) continue;
            if (b.TranB != 1)
            {
                uint t = BitsRead(1);
                b.TranB = (int)(t & 1);
                if (StopHit()) { SetStop(blockSeq, 0, 2); return; }
            }
            if (b.TranB == 0) continue;
            if (counter != 0)
            {
                uint tw;
                if (counter != 1)
                {
                    if (!flagOpt[counter - 2])
                    {
                        flagOpt[counter - 2] = true;
                        tw = counter == 2 ? BitsRead(1) : BitsRead(2);
                        opt[counter - 2] = (byte)tw;
                        if (StopHit()) { TranDStop(b, blockSeq); return; }
                    }
                }
                tw = RiceDecoding(counter, opt);
                if (StopHit()) { TranDStop(b, blockSeq); return; }
                Sym sym = default;
                sym.Mapped = (int)(tw & 0xF);
                sym.Len = counter;
                sym.Type = TranD_;
                DeMappingPattern(ref sym);
                for (int i = 0; i < 3; i++)
                {
                    if (hInteger && WeightSkip2Both(i, bp)) continue;
                    if ((b.TranD & (1 << (2 - i))) > 0) continue;
                    b.TranD = (b.TranD + (((sym.Val >> (counter - 1)) & 1) << (2 - i))) & 7;
                    counter--;
                }
            }
            for (int k = 0; k < 3; k++)
            {
                b.ChildRef = (b.ChildRef << 4) & 0xFFF;
                if (hInteger && WeightSkip2(k, bp)) continue;
                if ((b.TranD & (1 << (2 - k))) > 0)
                {
                    counter = 0;
                    for (int i = 0; i < 4; i++)
                        if ((b.TypeC[k] & (1 << (3 - i))) == 0) counter++;
                    if (counter != 0)
                    {
                        uint tw;
                        int t = 0;
                        if (counter != 1)
                        {
                            if (!flagOpt[counter - 2])
                            {
                                flagOpt[counter - 2] = true;
                                tw = counter == 2 ? BitsRead(1) : BitsRead(2);
                                opt[counter - 2] = (byte)tw;
                                if (StopHit()) { TranDStop(b, blockSeq); return; }
                            }
                        }
                        tw = RiceDecoding(counter, opt);
                        if (StopHit()) { TranDStop(b, blockSeq); return; }
                        Sym sym = default;
                        sym.Mapped = (int)(tw & 0xF);
                        sym.Len = counter;
                        sym.Type = TypeCi_;
                        DeMappingPattern(ref sym);
                        int tx = (k >= 1 ? 1 : 0) * 2;
                        int ty = (k != 1 ? 1 : 0) * 2;
                        for (int i = tx; i < tx + 2; i++)
                            for (int p = ty; p < ty + 2; p++)
                            {
                                if ((b.TypeC[k] & (1 << (3 - t))) == 0)
                                {
                                    uint bitVal = (uint)((sym.Val >> (counter - 1)) & 1);
                                    if (bitVal > 0)
                                    {
                                        b.TypeC[k] = (b.TypeC[k] + (1 << (3 - t))) & 0xF;
                                        b.B[i][p] += 1 << (bp - 1);
                                        uint sign = BitsRead(1);
                                        if (sign == 1) b.B[i][p] = -b.B[i][p];
                                        if (StopHit()) { SetStop(blockSeq, i, p); return; }
                                    }
                                    counter--;
                                }
                                else
                                {
                                    b.ChildLen = (b.ChildLen + 1) & 0xF;
                                    b.ChildRef = (b.ChildRef + (1 << (3 - t))) & 0xFFF;
                                }
                                t++;
                                if (StopHit()) { SetStop(blockSeq, i, p); return; }
                            }
                    }
                    else
                    {
                        b.ChildLen = (b.ChildLen + 4) & 0xF;
                        b.ChildRef = (b.ChildRef + 0xF) & 0xFFF;
                    }
                }
            }
        }
    }

    void StagesDeCodingGaggles3(Blk[] bi, int off, int blocks, byte[] opt, bool[] flagOpt)
    {
        int bp = bitPlane;
        if (hStageStop < 2 && (hBitPlaneStop == bp - 1 || altStageStop)) return;
        for (int blockSeq = 0; blockSeq < blocks; blockSeq++)
        {
            Blk b = bi[off + blockSeq];
            if (b.BitMaxAC < bp) continue;
            if (b.TranB == 0) continue;
            bool flag = false;
            int counter = 0;
            if (hInteger)
            {
                for (int k = 0; k < 3; k++)
                {
                    if (WeightSkip1(k, bp)) continue;
                    flag = true;
                    if ((b.TranD & (1 << (2 - k))) > 0 && (b.TranGi & (1 << (2 - k))) == 0) counter++;
                }
            }
            else
            {
                flag = true;
                for (int k = 0; k < 3; k++)
                    if ((b.TranD & (1 << (2 - k))) > 0 && (b.TranGi & (1 << (2 - k))) == 0) counter++;
            }
            if (!flag) continue;
            if (counter > 0)
            {
                uint tw;
                if (counter != 1)
                {
                    if (!flagOpt[counter - 2])
                    {
                        flagOpt[counter - 2] = true;
                        tw = counter == 2 ? BitsRead(1) : BitsRead(2);
                        opt[counter - 2] = (byte)tw;
                        if (StopHit()) { TranGiStop(b, blockSeq); return; }
                    }
                }
                tw = RiceDecoding(counter, opt);
                if (StopHit()) { TranGiStop(b, blockSeq); return; }
                Sym sym = default;
                sym.Mapped = (int)(tw & 0xF);
                sym.Len = counter;
                sym.Type = TranGi_;
                DeMappingPattern(ref sym);
                for (int i = 0; i < 3; i++)
                {
                    if ((b.TranD & (1 << (2 - i))) > 0)
                    {
                        if (hInteger && WeightSkip1(i, bp)) continue;
                        if ((b.TranGi & (1 << (2 - i))) == 0)
                        {
                            b.TranGi = (b.TranGi + (((sym.Val >> (counter - 1)) & 1) << (2 - i))) & 7;
                            counter--;
                        }
                    }
                }
            }
            for (int k = 0; k < 3; k++)
            {
                if (hInteger && WeightSkip1(k, bp)) continue;
                if ((b.TranGi & (1 << (2 - k))) != 0)
                {
                    uint tw;
                    counter = 0;
                    for (int i = 0; i < 4; i++)
                        if ((b.TranH[k] & (1 << (3 - i))) == 0) counter++;
                    if (counter == 0) continue;
                    if (counter != 1)
                    {
                        if (!flagOpt[counter - 2])
                        {
                            flagOpt[counter - 2] = true;
                            tw = counter == 2 ? BitsRead(1) : BitsRead(2);
                            opt[counter - 2] = (byte)tw;
                            if (StopHit()) { TranGiStop(b, blockSeq); return; }
                        }
                    }
                    tw = RiceDecoding(counter, opt);
                    if (StopHit()) { TranGiStop(b, blockSeq); return; }
                    Sym sym = default;
                    sym.Mapped = (int)(tw & 0xF);
                    sym.Len = counter;
                    sym.Type = TranHi_;
                    DeMappingPattern(ref sym);
                    if (sym.Val > 0)
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            if ((b.TranH[k] & (1 << (3 - i))) != 0) continue;
                            int bit = (sym.Val >> (counter - 1)) & 1;
                            b.TranH[k] = (b.TranH[k] + (bit << (3 - i))) & 0xF;
                            counter--;
                        }
                    }
                }
            }
            if (stopPlane != -1 && rateReached && !locationFind)
            {
                SetStop(blockSeq, 4, 0);
                return;
            }
            for (int i = 0; i < 3; i++)
            {
                if (hInteger && WeightSkip1(i, bp)) continue;
                for (int k = 0; k < 4; k++)
                {
                    int tx = (i >= 1 ? 1 : 0) * 4 + (k >= 2 ? 1 : 0) * 2;
                    int ty = (i != 1 ? 1 : 0) * 4 + (k % 2) * 2;
                    b.GrandRef[i] = (b.GrandRef[i] << 4) & 0xFFFF;
                    if ((b.TranH[i] & (1 << (3 - k))) > 0)
                    {
                        counter = 0;
                        for (int p = 0; p < 4; p++)
                            if ((b.TypeHij[i][k] & (1 << (3 - p))) == 0) counter++;
                        if (counter != 0)
                        {
                            uint tw;
                            if (counter != 1)
                            {
                                if (!flagOpt[counter - 2])
                                {
                                    flagOpt[counter - 2] = true;
                                    tw = counter == 2 ? BitsRead(1) : BitsRead(2);
                                    opt[counter - 2] = (byte)tw;
                                    if (StopHit()) { SetStop(blockSeq, tx, ty); return; }
                                }
                            }
                            tw = RiceDecoding(counter, opt);
                            if (StopHit()) { SetStop(blockSeq, tx, ty); return; }
                            Sym sym = default;
                            sym.Mapped = (int)(tw & 0xF);
                            sym.Len = counter;
                            sym.Type = TypeHij_;
                            DeMappingPattern(ref sym);
                            for (int p = 0; p < 4; p++)
                            {
                                if ((b.TypeHij[i][k] & (1 << (3 - p))) != 0)
                                {
                                    b.GrandRef[i] = (b.GrandRef[i] + (1 << (3 - p))) & 0xFFFF;
                                    b.GrandLen[i] = (b.GrandLen[i] + 1) & 0x1F;
                                    continue;
                                }
                                int bitVal = sym.Val & (1 << (counter - 1));
                                counter--;
                                if (bitVal > 0)
                                {
                                    b.B[tx + p / 2][ty + p % 2] += 1 << (bp - 1);
                                    b.TypeHij[i][k] = (b.TypeHij[i][k] + (1 << (3 - p))) & 0xF;
                                    uint sign = BitsRead(1);
                                    if (sign == 1) b.B[tx + p / 2][ty + p % 2] = -b.B[tx + p / 2][ty + p % 2];
                                    if (StopHit()) { SetStop(blockSeq, tx + p / 2, ty + p % 2); return; }
                                }
                                if (StopHit()) { SetStop(blockSeq, tx + p / 2, ty + p % 2); return; }
                            }
                        }
                        else
                        {
                            b.GrandRef[i] = (b.GrandRef[i] + 0xF) & 0xFFFF;
                            b.GrandLen[i] = (b.GrandLen[i] + 4) & 0x1F;
                        }
                    }
                }
            }
        }
    }

    void RefBitsDe(Blk[] bi)
    {
        int bp = bitPlane;
        if (hStageStop < 3 && (hBitPlaneStop == bp - 1 || altStageStop)) return;
        stopBlock = 0;
        for (int blockSeq = 0; blockSeq < hS; blockSeq++)
        {
            Blk b = bi[blockSeq];
            if (b.BitMaxAC < bp) continue;
            int[][] block = b.B;
            if (b.ParentLen > 0)
            {
                if (segmentFull || rateReached) return;
                for (int i = 0; i < 3; i++)
                {
                    int tx = 0, ty = 0;
                    if ((b.ParentRef & (1 << (2 - i))) > 0)
                    {
                        uint code = BitsRead(1);
                        b.ParentLen = (b.ParentLen - 1) & 3;
                        tx = i >= 1 ? 1 : 0;
                        ty = i != 1 ? 1 : 0;
                        if (code > 0)
                        {
                            if (block[tx][ty] > 0) block[tx][ty] += 1 << (bp - 1);
                            else block[tx][ty] -= 1 << (bp - 1);
                        }
                    }
                    if (StopHit()) { SetStop(blockSeq, tx, ty); return; }
                }
                b.ParentRef = 0;
                b.ParentLen = 0;
            }
            if (b.ChildLen > 0)
            {
                if (segmentFull || rateReached) break;
                for (int k = 0; k < 3; k++)
                {
                    int counter = 3;
                    int tx = (k >= 1 ? 1 : 0) * 2;
                    int ty = (k != 1 ? 1 : 0) * 2;
                    for (int i = tx; i < tx + 2; i++)
                        for (int j = ty; j < ty + 2; j++)
                        {
                            if ((b.ChildRef & (1 << (8 - k * 4 + counter))) > 0)
                            {
                                uint code = BitsRead(1);
                                b.ChildLen = (b.ChildLen - 1) & 0xF;
                                if (code > 0)
                                {
                                    if (block[i][j] > 0) block[i][j] += 1 << (bp - 1);
                                    else block[i][j] -= 1 << (bp - 1);
                                }
                            }
                            counter--;
                            if (StopHit()) { SetStop(blockSeq, i, j); return; }
                        }
                }
                b.ChildRef = 0;
                b.ChildLen = 0;
            }
            for (int i = 0; i < 3; i++)
            {
                if (b.GrandLen[i] > 0)
                {
                    if (segmentFull || rateReached) break;
                    for (int j = 0; j < 4; j++)
                    {
                        int counter = 3;
                        int tx = (i >= 1 ? 1 : 0) * 4 + (j >= 2 ? 1 : 0) * 2;
                        int ty = (i != 1 ? 1 : 0) * 4 + (j % 2) * 2;
                        for (int k = tx; k < tx + 2; k++)
                            for (int p = ty; p < ty + 2; p++)
                            {
                                if ((b.GrandRef[i] & (1 << (12 - j * 4 + counter))) > 0)
                                {
                                    uint code = BitsRead(1);
                                    b.GrandLen[i] = (b.GrandLen[i] - 1) & 0x1F;
                                    if (code > 0)
                                    {
                                        if (block[k][p] > 0) block[k][p] += 1 << (bp - 1);
                                        else block[k][p] -= 1 << (bp - 1);
                                    }
                                }
                                counter--;
                                if (StopHit()) { SetStop(blockSeq, k, p); return; }
                            }
                    }
                }
                b.GrandRef[i] = 0;
                b.GrandLen[i] = 0;
            }
            if (stopPlane != -1 && rateReached) stopBlock = blockSeq;
        }
    }

    void StagesDeCoding(Blk[] bi)
    {
        int blocksInLast = (int)(hS % 16);
        int totalGaggles = (int)(hS / 16);
        if (blocksInLast != 0) totalGaggles++;
        var opts = new byte[totalGaggles][];
        var flags = new bool[totalGaggles][];
        stopBlock = 0;
        for (int g = 0; g < totalGaggles; g++)
        {
            int start = g * 16;
            opts[g] = new byte[3];
            flags[g] = new bool[3];
            int inGaggle = start + 16 < hS ? 16 : (int)hS - start;
            StagesDeCodingGaggles1(bi, start, inGaggle, opts[g], flags[g]);
            if (stopPlane != -1 && rateReached)
            {
                stopBlock += g * 16;
                stoppedStage = 1;
                return;
            }
        }
        for (int g = 0; g < totalGaggles; g++)
        {
            int start = g * 16;
            int inGaggle = start + 16 < hS ? 16 : (int)hS - start;
            StagesDeCodingGaggles2(bi, start, inGaggle, opts[g], flags[g]);
            if (stopPlane != -1 && rateReached)
            {
                stopBlock += g * 16;
                stoppedStage = 2;
                return;
            }
        }
        if (rateReached)
        {
            stoppedStage = 2;
            return;
        }
        for (int g = 0; g < totalGaggles; g++)
        {
            int start = g * 16;
            int inGaggle = start + 16 < hS ? 16 : (int)hS - start;
            StagesDeCodingGaggles3(bi, start, inGaggle, opts[g], flags[g]);
            if (stopPlane != -1 && rateReached)
            {
                stopBlock += g * 16;
                stoppedStage = 3;
                return;
            }
        }
        if (rateReached)
        {
            stoppedStage = 3;
            return;
        }
        RefBitsDe(bi);
        if (rateReached) stoppedStage = 4;
    }

    // ======================================================================
    //  Fine segmento
    // ======================================================================
    void SegmentFlushDecoder()
    {
        if (hSegByteLimit != 0 && !segmentFull && hUseFill)
        {
            while (!segmentFull) BitsRead(8);
        }
        uint cwl = (uint)(hCodewordLen2 + 1) * 8;
        uint rem = totalBitCounter % cwl;
        uint pad = rem != 0 ? cwl - rem : 0;
        BitsRead((int)pad);
        totalBitCounter += (uint)alignBits;
        segBitCounter = 0;
        byteBuffer = 0;
        alignBits = 0;
    }

    // ======================================================================
    //  Decodifica completa di un flusso
    // ======================================================================
    public static BpeImage Decode(byte[] data, int offset, int count, uint maxBlocks = MaxTotalBlocks)
    {
        var dec = new BpeDecoder { maxBlocks = maxBlocks };
        var copy = new byte[count];
        Buffer.BlockCopy(data, offset, copy, 0, count);
        return dec.Run(copy);
    }

    const uint MaxTotalBlocks = 1u << 24;
    uint maxBlocks = MaxTotalBlocks;

    BpeImage Run(byte[] stream)
    {
        buf = stream;
        bufPos = 0;
        stopPlane = -1;
        stopBlock = -1;
        stoppedStage = 10;
        hStageStop = hStageStopDefault;

        HeaderReadin();
        imageWidth = hImageWidth;
        if (imageWidth == 0) throw new BpeException("larghezza nulla");
        if (hS < 16) throw new BpeException("segmento troppo piccolo");
        padCols = imageWidth % 8 != 0 ? 8 - imageWidth % 8 : 0;

        var segments = new System.Collections.Generic.List<(int[][] b, float[][] f, int blocks)>();
        uint totalBlocks = 0;
        for (; ; )
        {
            uint s = hS;
            if (totalBlocks + s < totalBlocks || totalBlocks + s > maxBlocks)
                throw new BpeException("troppi blocchi");
            totalBlocks += s;
            var rowsI = new int[s * 8][];
            var rowsF = new float[s * 8][];
            for (int i = 0; i < rowsI.Length; i++)
            {
                rowsI[i] = new int[8];
                rowsF[i] = new float[8];
            }
            var bi = new Blk[s];
            for (int i = 0; i < s; i++)
            {
                var b = new Blk();
                b.B = new int[8][];
                b.F = new float[8][];
                for (int m = 0; m < 8; m++)
                {
                    b.B[m] = rowsI[i * 8 + m];
                    b.F[m] = rowsF[i * 8 + m];
                }
                bi[i] = b;
            }
            DcDeCoding(bi);
            if (!hDcStop) AcBpeDecoding(bi);
            AdjustOutput(bi);
            SegmentFlushDecoder();
            segmentFull = false;
            rateReached = false;
            stopPlane = 0;
            segments.Add((rowsI, rowsF, (int)s));
            if (hEnd) break;
            HeaderReadin();
            if (hS < 16) throw new BpeException("segmento troppo piccolo");
        }

        uint fullCols = (uint)(imageWidth + padCols);
        if (fullCols == 0) throw new BpeException("larghezza nulla");
        if ((totalBlocks * 64) % fullCols != 0) throw new BpeException("dimensioni incoerenti");
        imageRows = (int)(totalBlocks * 64 / fullCols);
        if (imageRows == 0 || imageRows % 8 != 0) throw new BpeException("righe incoerenti");

        var imgI = new int[imageRows][];
        var imgF = new float[imageRows][];
        for (int i = 0; i < imageRows; i++)
        {
            imgI[i] = new int[fullCols];
            imgF[i] = new float[fullCols];
        }
        int X = 0, Y = 0;
        foreach (var seg in segments)
        {
            int fx = 0;
            do
            {
                for (int i = 0; i < 8; i++)
                    for (int j = 0; j < 8; j++)
                    {
                        imgI[X + i][Y + j] = seg.b[fx + i][j];
                        imgF[X + i][Y + j] = seg.f[fx + i][j];
                    }
                Y += 8;
                if (Y >= imageWidth) { Y = 0; X += 8; }
                fx += 8;
            } while (fx < seg.blocks * 8);
        }

        int fc = (int)fullCols;
        if (hInteger)
        {
            CoeffDegroup(imgI, imageRows, fc);
            CoefficientsRescaling(imgI, imageRows, fc);
            LiftingM97Inverse(imgI, imageRows, fc, 3);
        }
        else
        {
            CoeffDegroup(imgF, imageRows, fc);
            ReverseFloating(imgF, fc);
        }

        var result = new BpeImage { Depth = hPixelDepth, Signed = hSigned };
        if (hTranspose)
        {
            int padRows = hPadRows;
            int tw = imageWidth;
            int th = imageRows;
            var tr = new float[tw][];
            var tri = new int[tw][];
            for (int i = 0; i < tw; i++)
            {
                tr[i] = new float[th];
                tri[i] = new int[th];
            }
            for (int i = 0; i < imageRows; i++)
                for (int j = 0; j < imageWidth; j++)
                {
                    if (hInteger) tri[j][i] = imgI[i][j];
                    else tr[j][i] = imgF[i][j];
                }
            result.Width = th - padRows;
            result.Height = tw;
            result.Pixels = new int[result.Width * result.Height];
            StorePixels(result, hInteger, tri, tr, tw, th - padRows);
        }
        else
        {
            int outRows = imageRows - hPadRows;
            result.Width = imageWidth;
            result.Height = outRows;
            result.Pixels = new int[result.Width * result.Height];
            StorePixels(result, hInteger, imgI, imgF, outRows, imageWidth);
        }
        return result;
    }

    void StorePixels(BpeImage img, bool integer, int[][] iv, float[][] fv, int rows, int width)
    {
        int depth = hPixelDepth;
        int pos = 0;
        for (int r = 0; r < rows; r++)
            for (int i = 0; i < width; i++)
            {
                int v;
                if (depth <= 8 && depth != 0)
                {
                    if (!hSigned)
                    {
                        if (integer) { v = iv[r][i]; if (v > 0xFF) v = 0xFF; if (v < 0) v = 0; }
                        else { float f = fv[r][i]; if (f > 0xFF) f = 0xFF; if (f < 0) f = 0; v = (byte)(int)f; }
                    }
                    else
                    {
                        if (integer) { v = iv[r][i]; if (v > 127) v = 127; if (v < -128) v = -128; }
                        else { float f = fv[r][i]; if (f > 127) f = 127; if (f < -128) f = -128; v = (sbyte)(int)f; }
                    }
                }
                else
                {
                    v = integer ? iv[r][i] : (int)fv[r][i];
                    if (!hSigned)
                    {
                        int max = depth == 0 ? 65535 : (1 << depth) - 1;
                        if (v > max) v = max;
                        if (v < 0) v = 0;
                    }
                    else
                    {
                        int max = depth == 0 ? 32767 : (1 << (depth - 1)) - 1;
                        int min = -max - 1;
                        if (v > max) v = max;
                        if (v < min) v = min;
                    }
                }
                img.Pixels[pos++] = v;
            }
    }

    // ======================================================================
    //  Riordino dei coefficienti e wavelet inversa
    // ======================================================================
    static void CoeffDegroup<T>(T[][] img, int rows, int cols)
    {
        var temp = new T[rows][];
        for (int i = 0; i < rows; i++) temp[i] = new T[cols];
        int x, y;
        for (int i = rows >> 1; i < rows; i += 4)
            for (int j = cols >> 1; j < cols; j += 4)
            {
                x = (i - (rows >> 1)) << 1;
                y = (j - (cols >> 1)) << 1;
                for (int p = 4; p < 8; p++)
                    for (int k = 4; k < 8; k++)
                        temp[i + p - 4][j + k - 4] = img[x + p][y + k];
            }
        for (int i = 0; i < rows >> 1; i += 4)
            for (int j = cols >> 1; j < cols; j += 4)
            {
                x = i << 1;
                y = (j - (cols >> 1)) << 1;
                for (int p = 0; p < 4; p++)
                    for (int k = 4; k < 8; k++)
                        temp[i + p][j + k - 4] = img[x + p][y + k];
            }
        for (int i = rows >> 1; i < rows; i += 4)
            for (int j = 0; j < cols >> 1; j += 4)
            {
                x = (i - (rows >> 1)) << 1;
                y = j << 1;
                for (int p = 4; p < 8; p++)
                    for (int k = 0; k < 4; k++)
                        temp[i + p - 4][j + k] = img[x + p][y + k];
            }
        for (int i = rows >> 2; i < rows >> 1; i += 2)
            for (int j = cols >> 2; j < cols >> 1; j += 2)
            {
                x = (i - (rows >> 2)) << 2;
                y = (j - (cols >> 2)) << 2;
                temp[i][j] = img[x + 2][y + 2];
                temp[i][j + 1] = img[x + 2][y + 3];
                temp[i + 1][j] = img[x + 3][y + 2];
                temp[i + 1][j + 1] = img[x + 3][y + 3];
            }
        for (int i = 0; i < rows >> 2; i += 2)
            for (int j = cols >> 2; j < cols >> 1; j += 2)
            {
                x = i << 2;
                y = (j - (cols >> 2)) << 2;
                temp[i][j] = img[x][y + 2];
                temp[i][j + 1] = img[x][y + 3];
                temp[i + 1][j] = img[x + 1][y + 2];
                temp[i + 1][j + 1] = img[x + 1][y + 3];
            }
        for (int i = rows >> 2; i < rows >> 1; i += 2)
            for (int j = 0; j < cols >> 2; j += 2)
            {
                x = (i - (rows >> 2)) << 2;
                y = j << 2;
                temp[i][j] = img[x + 2][y];
                temp[i][j + 1] = img[x + 2][y + 1];
                temp[i + 1][j] = img[x + 3][y];
                temp[i + 1][j + 1] = img[x + 3][y + 1];
            }
        x = rows >> 3;
        y = cols >> 2;
        for (int i = rows >> 3; i < rows >> 2; i++)
            for (int j = cols >> 3; j < cols >> 2; j++)
                temp[i][j] = img[((i - x) << 3) + 1][((j - (cols >> 3)) << 3) + 1];
        for (int i = 0; i < rows >> 3; i++)
            for (int j = cols >> 3; j < cols >> 2; j++)
                temp[i][j] = img[i << 3][((j - (cols >> 3)) << 3) + 1];
        for (int i = rows >> 3; i < rows >> 2; i++)
            for (int j = 0; j < cols >> 3; j++)
                temp[i][j] = img[((i - x) << 3) + 1][j << 3];
        for (int i = 0; i < rows >> 3; i++)
            for (int j = 0; j < cols >> 3; j++)
                temp[i][j] = img[i << 3][j << 3];
        for (int i = 0; i < rows; i++)
            for (int j = 0; j < cols; j++)
                img[i][j] = temp[i][j];
    }

    void CoefficientsRescaling(int[][] t, int rows, int cols)
    {
        short[] sc = new short[10];
        if (hCustomFlag)
        {
            sc[0] = (short)(1 << cwHH1);
            sc[1] = (short)(1 << cwHL1);
            sc[2] = (short)(1 << cwLH1);
            sc[3] = (short)(1 << cwHH2);
            sc[4] = (short)(1 << cwHL2);
            sc[5] = (short)(1 << cwLH2);
            sc[6] = (short)(1 << cwHH3);
            sc[7] = (short)(1 << cwHL3);
            sc[8] = (short)(1 << cwLH3);
            sc[9] = (short)(1 << cwLL3);
        }
        else
        {
            sc[0] = 1; sc[1] = 2; sc[2] = 2;
            sc[3] = 2; sc[4] = 4; sc[5] = 4;
            sc[6] = 4; sc[7] = 8; sc[8] = 8; sc[9] = 8;
        }
        void Region(int r0, int r1, int c0, int c1, int s)
        {
            for (int i = r0; i < r1; i++)
                for (int j = c0; j < c1; j++)
                    t[i][j] /= s;
        }
        Region(rows >> 1, rows, cols >> 1, cols, sc[0]);
        Region(0, rows >> 1, cols >> 1, cols, sc[1]);
        Region(rows >> 1, rows, 0, cols >> 1, sc[2]);
        Region(rows >> 2, rows >> 1, cols >> 2, cols >> 1, sc[3]);
        Region(0, rows >> 2, cols >> 2, cols >> 1, sc[4]);
        Region(rows >> 2, rows >> 1, 0, cols >> 2, sc[5]);
        Region(rows >> 3, rows >> 2, cols >> 3, cols >> 2, sc[6]);
        Region(0, rows >> 3, cols >> 3, cols >> 2, sc[7]);
        Region(rows >> 3, rows >> 2, 0, cols >> 3, sc[8]);
        Region(0, rows >> 3, 0, cols >> 3, sc[9]);
    }

    // ---------- 9/7M intera ----------
    const int DExt = 2;

    static void InverseF97M(int[] x, int n, int[] alloc)
    {
        int half = n / 2;
        int r = DExt;
        int d = DExt + half + DExt + DExt + DExt;
        Array.Copy(x, 0, alloc, r, half);
        Array.Copy(x, half, alloc, d, half);
        var x0 = new int[half + 3];
        var x1 = new int[half + 2];
        for (int i = 1; i <= DExt; i++)
        {
            if (half <= 1)
            {
                alloc[r + (half - 1) + i] = alloc[r + half - i];
                alloc[r - i] = alloc[r + i] = alloc[r + half - i];
            }
            else
            {
                alloc[r - i] = alloc[r + i];
                alloc[r + (half - 1) + i] = alloc[r + half - i];
            }
            alloc[d - i] = alloc[d + i - 1];
            alloc[d + (half - 1) + i] = alloc[d + half - i - 1];
        }
        int rr = r, dd = d;
        for (int k = 0; k < half + 3; k++)
        {
            double rounding = -1.0 / 4 * (alloc[dd - 1] + alloc[dd - 2]) + 0.5;
            if (rounding > 0) rounding = (int)rounding;
            else if (rounding != (int)rounding) rounding = (int)(rounding - 1);
            x0[k] = alloc[rr - 1] + (int)rounding;
            dd++;
            rr++;
        }
        dd = d;
        for (int k = 0; k < half; k++)
        {
            double rounding = -1.0 / 16 * (x0[k] + x0[k + 3]) + 9.0 / 16 * (x0[k + 1] + x0[k + 2]) + 0.5;
            if (rounding > 0) rounding = (int)rounding;
            else if (rounding != (int)rounding) rounding = (int)(rounding - 1);
            x1[k] = alloc[dd] + (int)rounding;
            dd++;
        }
        int o = 0;
        for (int k = 0; k < half; k++)
        {
            x[o++] = x0[1 + k];
            x[o++] = x1[k];
        }
    }

    static void LiftingM97Inverse(int[][] rows, int imgRows, int imgCols, int levels)
    {
        if ((imgCols % (1 << levels)) != 0 || (imgRows % (1 << levels)) != 0)
            throw new BpeException("dimensioni non multiple di 8");
        var alloc = new int[imgCols + imgRows + 8];
        var buffer = new int[imgRows];
        for (int l = levels - 1; l >= 0; l--)
        {
            int w = imgCols >> l;
            int h = imgRows >> l;
            for (int x = 0; x < w; x++)
            {
                for (int y = 0; y < h; y++) buffer[y] = rows[y][x];
                InverseF97M(buffer, h, alloc);
                for (int y = 0; y < h; y++) rows[y][x] = buffer[y];
            }
            for (int y = 0; y < h; y++) InverseF97M(rows[y], w, alloc);
        }
    }

    // ---------- 9/7 in virgola mobile ----------
    static void InverseF97F(float[] x, int n, float[] alloc)
    {
        int half = n / 2;
        int r = DExt;
        int d = DExt + half + DExt + DExt;
        Array.Copy(x, 0, alloc, r, half);
        Array.Copy(x, half, alloc, d, half);
        for (int i = 1; i <= DExt; i++)
        {
            alloc[r - i] = alloc[r + i];
            alloc[r + (half - 1) + i] = alloc[r + half - i];
            alloc[d - i] = alloc[d + i - 1];
            alloc[d + (half - 1) + i] = alloc[d + (half - 1) - i];
        }
        int o = 0;
        for (int k = 0; k < half; k++)
        {
            x[o++] = 0.788486f * alloc[r] - 0.0406894f * (alloc[r + 1] + alloc[r - 1])
                     - 0.023849f * (alloc[d + 1] + alloc[d - 2])
                     + 0.377403f * (alloc[d] + alloc[d - 1]);
            x[o++] = 0.418092f * (alloc[r + 1] + alloc[r])
                     - 0.0645389f * (alloc[r + 2] + alloc[r - 1])
                     - 0.037829f * (alloc[d + 2] + alloc[d - 2])
                     + 0.110624f * (alloc[d + 1] + alloc[d - 1])
                     - 0.852699f * alloc[d];
            d++;
            r++;
        }
    }

    void ReverseFloating(float[][] block, int fullCols)
    {
        var temp = new float[imageRows][];
        for (int k = 0; k < imageRows; k++)
        {
            temp[k] = new float[fullCols];
            for (int p = 0; p < imageWidth; p++) temp[k][p] = block[k][p];
        }
        int levels = 3;
        if ((fullCols % (1 << levels)) != 0 || (imageRows % (1 << levels)) != 0)
            throw new BpeException("dimensioni non multiple di 8");
        var alloc = new float[fullCols + imageRows + 8];
        var buffer = new float[imageRows];
        for (int l = levels - 1; l >= 0; l--)
        {
            int w = fullCols >> l;
            int h = imageRows >> l;
            for (int x = 0; x < w; x++)
            {
                for (int y = 0; y < h; y++) buffer[y] = temp[y][x];
                InverseF97F(buffer, h, alloc);
                for (int y = 0; y < h; y++) temp[y][x] = buffer[y];
            }
            for (int y = 0; y < h; y++) InverseF97F(temp[y], w, alloc);
        }
        for (int k = 0; k < imageRows; k++)
            for (int p = 0; p < imageWidth; p++)
                block[k][p] = temp[k][p] >= 0 ? temp[k][p] + 0.5f : temp[k][p] - 0.5f;
    }
}
