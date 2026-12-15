using System;
using System.Collections.Generic;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// CCSDS 121.0 lossless data compression (the "Rice" coder of GOES LRIT/HRIT images): blocks of J samples, each coded with the option that is shortest -
    /// zero block, second extension, split sample with k low bits, or raw - preceded by an id field; optional unit-delay "nearest neighbour" preprocessing with a
    /// reference sample at the start of every reference sample interval. Written from the standard's description.
    /// </summary>
    public static class Rice121
    {
        private sealed class Bits
        {
            private readonly byte[] _d; private readonly int _end; public long Pos;
            public Bits(byte[] d, int start, int end) { _d = d; Pos = start * 8L; _end = end; }
            public long Left => _end * 8L - Pos;
            public int Bit() { if (Pos >= _end * 8L) { Pos++; return 0; } var b = (_d[(int)(Pos >> 3)] >> (7 - (int)(Pos & 7))) & 1; Pos++; return b; }
            public int Read(int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | Bit(); return v; }
            public int Fs() { var n = 0; while (Left > 0 && Bit() == 0) n++; return n; }
        }

        /// <summary>Decodes up to <paramref name="maxSamples"/> samples from data[start..end).</summary>
        public static Action<string>? Trace;
        /// <summary>Bits consumed by the last <see cref="Decode"/> call (for checking that the stream ended where it should).</summary>
        public static long LastBitsUsed;

        public static List<int> Decode(byte[] data, int start, int end, int bitsPerSample, int blockSize = 16, bool preprocess = true, int rsiBlocks = 1 << 20, int maxSamples = int.MaxValue, bool restricted = false, bool padRsi = false)
        {
            var o = new List<int>(); var br = new Bits(data, start, end);
            var n = bitsPerSample; var idBits = n > 16 ? 5 : n > 8 ? 4 : n > 4 ? 3 : n > 2 ? 3 : 2; if (restricted && n <= 4) idBits = n <= 2 ? 1 : 2;
            var maxId = (1 << idBits) - 1; var xmax = n >= 31 ? int.MaxValue : (1 << n) - 1;
            while (br.Left > idBits && o.Count < maxSamples)
            {
                // one reference sample interval
                var prev = 0; var blocksDone = 0;
                while (blocksDone < rsiBlocks && br.Left > idBits && o.Count < maxSamples)
                {
                    var first = blocksDone == 0 && preprocess; var id = br.Read(idBits); var count = blockSize; var mapped = new int[blockSize]; var skip = first ? 1 : 0;
                    var zeroBlocks = 0; var lowOpt = 0;
                    if (id == 0) lowOpt = br.Bit();                                    // low entropy: the option bit comes before the reference sample
                    if (first) { if (br.Left < n) return o; prev = br.Read(n); }
                    if (id == 0)
                    {
                        if (lowOpt == 0)                                                // zero blocks
                        {
                            var fs = br.Fs(); zeroBlocks = fs < 4 ? fs + 1 : fs == 4 ? 64 - (blocksDone % 64) : fs;
                        }
                        else                                                            // second extension
                        {
                            for (var i = 0; i < blockSize; i += 2)                       // pairs are aligned to the block: with a reference sample the first pair is (reference, next)
                            {
                                var m = br.Fs(); var s = (int)((Math.Sqrt(8.0 * m + 1) - 1) / 2); while (s * (s + 1) / 2 > m) s--; while ((s + 1) * (s + 2) / 2 <= m) s++;
                                var b = m - s * (s + 1) / 2; var a = s - b;
                                if (i == 0 && first) { if (i + 1 < blockSize) mapped[i + 1] = b; } else { mapped[i] = a; if (i + 1 < blockSize) mapped[i + 1] = b; }
                            }
                        }
                    }
                    else if (id == maxId)                                               // uncompressed
                    {
                        for (var i = skip; i < blockSize; i++) mapped[i] = br.Read(n);
                    }
                    else                                                                // split sample, k = id - 1
                    {
                        var k = id - 1;
                        for (var i = skip; i < blockSize; i++) mapped[i] = br.Fs();
                        if (k > 0) for (var i = skip; i < blockSize; i++) mapped[i] = (mapped[i] << k) | br.Read(k);
                    }
                    Trace?.Invoke($"bloc {blocksDone} id {id} zero {zeroBlocks} pos {br.Pos - start * 8L} mapped {string.Join(',', mapped)} ref {(first ? prev : -1)}");
                    var nBlocks = zeroBlocks > 0 ? zeroBlocks : 1;
                    for (var zb = 0; zb < nBlocks; zb++)
                    {
                        if (zb > 0) Array.Clear(mapped);
                        if (zb == 0 && first) o.Add(prev);                              // the reference sample opens the interval
                        for (var i = (zb == 0 ? skip : 0); i < blockSize; i++)
                        {
                            if (!preprocess) { o.Add(mapped[i]); continue; }
                            prev = Unmap(prev, mapped[i], xmax); o.Add(prev);
                        }
                        blocksDone++;
                        if (blocksDone >= rsiBlocks) break;
                    }
                }
                if (padRsi && (br.Pos & 7) != 0) br.Pos += 8 - (br.Pos & 7);                          // byte-align after each reference sample interval
            }
            LastBitsUsed = br.Pos - start * 8L; return o;
        }

        private static int Unmap(int prev, int d, int xmax)
        {
            var theta = Math.Min(prev, xmax - prev);
            if (d <= 2 * theta) return prev + ((d & 1) == 0 ? d / 2 : -(d + 1) / 2);
            return prev <= xmax - prev ? d : xmax - d;
        }
    }
}
