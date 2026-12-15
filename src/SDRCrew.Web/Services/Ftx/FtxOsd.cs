using System;

namespace SDRCrew.Web.Services.Ftx
{
    /// <summary>
    /// Ordered statistics decoding of the (174,91) code: the 91 most reliable received bits that are linearly independent (found by Gaussian elimination of the generator matrix with its columns sorted by reliability)
    /// give a codeword; flipping one or two of them and keeping the codeword closest to the received word (distance weighted by reliability) recovers many messages that belief propagation misses. The CRC is only
    /// checked on that closest codeword (a codeword picked out of noise would rarely be the closest), and a solution is only accepted when it differs from the hard decisions in at most
    /// <see cref="MaxHardErrors"/> of the 174 bits. Everything runs on bit-packed words (174 bits = 3 x 64) so that one decoder call costs a few thousand word operations.
    /// </summary>
    public static class FtxOsd
    {
        public const int MaxHardErrors = 36;
        /// <summary>Candidates with more than this many disagreements (counting 1 or 2 for the flipped bits) on the first 40 parity positions are skipped; 0 switches the pre-screen off.</summary>
        public static int Theta = int.Parse(Environment.GetEnvironmentVariable("FTX_THETA") ?? "12");
        /// <summary>When true the CRC is tested on every improvement (any CRC valid codeword closer than the last one wins); when false only on the closest codeword overall.</summary>
        public static bool CrcDuringSearch = Environment.GetEnvironmentVariable("FTX_OSDCRC") == "1";
        private const ulong ParityMask1 = ~((1UL << 27) - 1);       // positions 91..127 are bits 27..63 of the second word
        private const ulong ParityMask2 = 0x7;                      // positions 128..130
        private const int K = FtxCodec.K, N = FtxCodec.N, W = 3;
        private static readonly byte[][] Generator = BuildGenerator();

        private static byte[][] BuildGenerator()
        {
            var g = new byte[K][];
            for (var i = 0; i < K; i++)
            {
                g[i] = new byte[N]; g[i][i] = 1;
                for (var r = 0; r < FtxCodec.M; r++) g[i][K + r] = (byte)((FtxTables.Generator[r * 12 + i / 8] >> (7 - i % 8)) & 1);
            }
            return g;
        }

        private static bool CrcOk(byte[] bits)
        {
            var a91 = new byte[12]; for (var i = 0; i < K; i++) if (bits[i] != 0) a91[i / 8] |= (byte)(0x80 >> (i % 8));
            var extracted = FtxCodec.ExtractCrc(a91); a91[9] &= 0xF8; a91[10] = 0;
            return extracted == FtxCodec.Crc14(a91, 96 - 14);
        }

        /// <summary>Returns the 174 code bits of the best codeword found, or null. <paramref name="llr"/>: positive = the bit is 1.</summary>
        public static byte[]? Decode(float[] llr, int pairsAmong, out int hardErrors)
        {
            hardErrors = -1;
            var order = new int[N]; for (var i = 0; i < N; i++) order[i] = i;
            var rel = new float[N]; for (var i = 0; i < N; i++) rel[i] = Math.Abs(llr[i]);
            Array.Sort(order, (a, b) => rel[b].CompareTo(rel[a]));

            // generator matrix with the columns in reliability order, one row = three words
            var mp = new ulong[K][];
            for (var i = 0; i < K; i++) { var row = new ulong[W]; var g = Generator[i]; for (var p = 0; p < N; p++) if (g[order[p]] != 0) row[p >> 6] |= 1UL << (p & 63); mp[i] = row; }
            var info = new int[K]; var rank = 0;
            for (var p = 0; p < N && rank < K; p++)
            {
                var wd = p >> 6; var bit = 1UL << (p & 63);
                var piv = -1; for (var r = rank; r < K; r++) if ((mp[r][wd] & bit) != 0) { piv = r; break; }
                if (piv < 0) continue;
                (mp[rank], mp[piv]) = (mp[piv], mp[rank]);
                var pr = mp[rank];
                for (var r = 0; r < K; r++) if (r != rank && (mp[r][wd] & bit) != 0) { var row = mp[r]; row[0] ^= pr[0]; row[1] ^= pr[1]; row[2] ^= pr[2]; }
                info[rank++] = p;
            }
            if (rank < K) return null;

            // reliability and hard decisions in the new order
            var relP = new float[N]; var hp = new ulong[W];
            for (var p = 0; p < N; p++) { relP[p] = rel[order[p]]; if (llr[order[p]] > 0) hp[p >> 6] |= 1UL << (p & 63); }
            var c0 = new ulong[W];
            for (var i = 0; i < K; i++) { var p = info[i]; if ((hp[p >> 6] & (1UL << (p & 63))) != 0) { c0[0] ^= mp[i][0]; c0[1] ^= mp[i][1]; c0[2] ^= mp[i][2]; } }

            float bestD = float.MaxValue; int bestA = -2, bestB = -1;
            void Try(int a, int b)
            {
                float d = 0; var limit = bestD;
                var w0 = c0[0] ^ hp[0]; var w1 = c0[1] ^ hp[1]; var w2 = c0[2] ^ hp[2];
                if (a >= 0) { w0 ^= mp[a][0]; w1 ^= mp[a][1]; w2 ^= mp[a][2]; }
                if (b >= 0) { w0 ^= mp[b][0]; w1 ^= mp[b][1]; w2 ^= mp[b][2]; }
                // pre-screen (as WSJT-X): a candidate that disagrees with the hard decisions on many of the 40 most reliable parity bits (positions 91..130 in reliability order) is not worth a full evaluation
                if (a >= 0 && Theta > 0)
                {
                    var pc = System.Numerics.BitOperations.PopCount(w1 & ParityMask1) + System.Numerics.BitOperations.PopCount(w2 & ParityMask2);
                    if (pc + (b >= 0 ? 2 : 1) > Theta) return;
                }
                for (var wi = 0; wi < W; wi++)
                {
                    var x = wi == 0 ? w0 : wi == 1 ? w1 : w2;
                    while (x != 0) { var q = (wi << 6) + System.Numerics.BitOperations.TrailingZeroCount(x); x &= x - 1; d += relP[q]; if (d >= limit) return; }
                }
                if (CrcDuringSearch && !CrcOk(ToBits(a, b))) return;
                bestD = d; bestA = a; bestB = b;
            }
            byte[] ToBits(int a, int b)
            {
                var c = new ulong[] { c0[0], c0[1], c0[2] };
                if (a >= 0) { c[0] ^= mp[a][0]; c[1] ^= mp[a][1]; c[2] ^= mp[a][2]; }
                if (b >= 0) { c[0] ^= mp[b][0]; c[1] ^= mp[b][1]; c[2] ^= mp[b][2]; }
                var bits = new byte[N]; for (var p = 0; p < N; p++) bits[order[p]] = (byte)((c[p >> 6] >> (p & 63)) & 1);
                return bits;
            }

            Try(-1, -1);
            for (var i = 0; i < K; i++) Try(i, -1);
            for (var i = K - pairsAmong; i < K; i++) for (var j = i + 1; j < K; j++) Try(i, j);
            if (bestA == -2) return null;
            var best = ToBits(bestA, bestB);
            if (!CrcDuringSearch && !CrcOk(best)) return null;
            var errs = 0; for (var i = 0; i < N; i++) if ((best[i] != 0) != (llr[i] > 0)) errs++;
            hardErrors = errs;
            return errs <= MaxHardErrors ? best : null;
        }
    }
}
