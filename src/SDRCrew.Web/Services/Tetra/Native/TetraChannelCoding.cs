using System;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>
    /// TETRA channel coding of the phase-modulation logical channels, written from ETSI EN 300 392-2 clause 8 (scrambling 8.2.5, block interleaving
    /// 8.2.4.1, 16-state RCPC code 8.2.3.1, (K1+16,K1) block code 8.2.3.3, shortened (30,14) Reed-Muller code 8.2.3.2). Bits are 0/1 in a byte array;
    /// index 0 is the specification's bit number 1. Both directions are here: the encoder is what the tests use to build known-good blocks.
    /// </summary>
    public static class TetraChannelCoding
    {
        // ---------- scrambling (8.2.5): 32-bit LFSR initialised from the 30-bit extended colour code e(1..30)

        private static readonly int[] ScramTaps = { 1, 2, 4, 5, 7, 8, 10, 11, 12, 16, 22, 23, 26, 32 };

        /// <summary>The first <paramref name="n"/> bits p(1..n) of the scrambling sequence for the extended colour code <paramref name="e"/> (30 bits, e(1) first).</summary>
        public static byte[] ScramblingSequence(ReadOnlySpan<byte> e, int n)
        {
            // history h[0] = p(-31) ... h[31] = p(0): p(-31)=p(-30)=1, p(1-k... ) : p(k) = e(1-k) for k = -29..0 (so p(0) = e(1), p(-29) = e(30))
            var total = 32 + n; var p = new byte[total];
            p[0] = 1; p[1] = 1;
            for (var k = -29; k <= 0; k++) p[k + 31] = e[1 - k - 1];
            for (var t = 32; t < total; t++)
            {
                var v = 0;
                foreach (var i in ScramTaps) v ^= p[t - i];
                p[t] = (byte)v;
            }
            var res = new byte[n]; Array.Copy(p, 32, res, 0, n);
            return res;
        }

        /// <summary>Extended colour code: MCC (10 bits), MNC (14 bits), colour code (6 bits), most significant bit first; all zero for the BSCH.</summary>
        public static byte[] ExtendedColourCode(int mcc, int mnc, int colourCode)
        {
            var e = new byte[30];
            for (var i = 0; i < 10; i++) e[i] = (byte)((mcc >> (9 - i)) & 1);
            for (var i = 0; i < 14; i++) e[10 + i] = (byte)((mnc >> (13 - i)) & 1);
            for (var i = 0; i < 6; i++) e[24 + i] = (byte)((colourCode >> (5 - i)) & 1);
            return e;
        }

        public static byte[] Scramble(ReadOnlySpan<byte> bits, ReadOnlySpan<byte> e)
        {
            var p = ScramblingSequence(e, bits.Length); var r = new byte[bits.Length];
            for (var i = 0; i < r.Length; i++) r[i] = (byte)(bits[i] ^ p[i]);
            return r;
        }

        // ---------- block interleaver (8.2.4.1): b4(k) = b3(i), k = 1 + (a*i mod K)

        public static byte[] Interleave(ReadOnlySpan<byte> b3, int a)
        {
            var K = b3.Length; var b4 = new byte[K];
            for (var i = 1; i <= K; i++) b4[(a * i) % K] = b3[i - 1];
            return b4;
        }

        public static byte[] Deinterleave(ReadOnlySpan<byte> b4, int a)
        {
            var K = b4.Length; var b3 = new byte[K];
            for (var i = 1; i <= K; i++) b3[i - 1] = b4[(a * i) % K];
            return b3;
        }

        // ---------- RCPC 16-state code, mother code of rate 1/4 (8.2.3.1)

        // generator polynomials G1..G4 as sets of delays j (g_{i,j} = 1): bit j of the mask
        private static readonly int[] Gen = { 0b10011, 0b11101, 0b10111, 0b11011 };   // G1=1+D+D^4, G2=1+D^2+D^3+D^4, G3=1+D+D^2+D^4, G4=1+D+D^3+D^4

        private static readonly int[] P23 = { 1, 2, 5 };
        private static readonly int[] P13 = { 1, 2, 3, 5, 6, 7 };

        public enum Rate { TwoThirds, OneThird }
        private static int[] Punct(Rate r) => r == Rate.TwoThirds ? P23 : P13;

        /// <summary>The 4 mother-code bits for input bit <paramref name="u"/> with the previous four inputs in <paramref name="state"/> (bit j-1 = b(k-j)).</summary>
        private static int MotherOut(int u, int state)
        {
            var reg = (state << 1) | u;     // bit j = b(k-j)
            var o = 0;
            for (var i = 0; i < 4; i++) o |= (Parity(reg & Gen[i])) << i;
            return o;    // bit i = V(4(k-1)+i+1)
        }
        private static int Parity(int x) { x ^= x >> 4; x ^= x >> 2; x ^= x >> 1; return x & 1; }

        /// <summary>Index (0-based) of the mother-code bit sent as type-3 bit number j (1-based): k = 8*((j-1) div t) + P(...)  (8.7).</summary>
        private static int MotherIndex(int j, int[] P) { var t = P.Length; return 8 * ((j - 1) / t) + P[(j - 1) % t] - 1; }

        public static byte[] RcpcEncode(ReadOnlySpan<byte> b2, Rate rate, int k3)
        {
            var K2 = b2.Length; var v = new byte[4 * K2]; var state = 0;
            for (var k = 0; k < K2; k++)
            {
                var o = MotherOut(b2[k], state);
                for (var i = 0; i < 4; i++) v[4 * k + i] = (byte)((o >> i) & 1);
                state = ((state << 1) | b2[k]) & 0xF;
            }
            var P = Punct(rate); var b3 = new byte[k3];
            for (var j = 1; j <= k3; j++) b3[j - 1] = v[MotherIndex(j, P)];
            return b3;
        }

        /// <summary>
        /// Viterbi decoding (hard decisions) of a punctured RCPC block: <paramref name="b3"/> are the received type-3 bits, <paramref name="k2"/> the number of type-2 bits.
        /// The encoder is assumed to end in the all-zero state (the codes are used with zero tail bits). Returns the type-2 bits, and the number of mother-code bits
        /// that disagree with the decoded path in <paramref name="errors"/> (a quality measure).
        /// </summary>
        public static byte[] RcpcDecode(ReadOnlySpan<byte> b3, int k2, Rate rate, out int errors, bool endsInZero = true)
        {
            var P = Punct(rate);
            var rx = new sbyte[4 * k2]; for (var i = 0; i < rx.Length; i++) rx[i] = -1;     // -1 = punctured (unknown)
            for (var j = 1; j <= b3.Length; j++) { var idx = MotherIndex(j, P); if (idx < rx.Length) rx[idx] = (sbyte)b3[j - 1]; }

            const int S = 16; var inf = int.MaxValue / 4;
            var metric = new int[S]; var next = new int[S];
            for (var s = 1; s < S; s++) metric[s] = inf;
            var from = new byte[k2, S]; var bit = new byte[k2, S];
            for (var k = 0; k < k2; k++)
            {
                for (var s = 0; s < S; s++) next[s] = inf;
                for (var s = 0; s < S; s++)
                {
                    if (metric[s] >= inf) continue;
                    for (var u = 0; u < 2; u++)
                    {
                        var o = MotherOut(u, s); var d = 0;
                        for (var i = 0; i < 4; i++) { var r = rx[4 * k + i]; if (r >= 0 && r != ((o >> i) & 1)) d++; }
                        var ns = ((s << 1) | u) & 0xF; var m = metric[s] + d;
                        if (m < next[ns]) { next[ns] = m; from[k, ns] = (byte)s; bit[k, ns] = (byte)u; }
                    }
                }
                (metric, next) = (next, metric);
            }
            var best = 0;
            if (!endsInZero) for (var s = 1; s < S; s++) if (metric[s] < metric[best]) best = s;
            errors = metric[best];
            var res = new byte[k2]; var st = best;
            for (var k = k2 - 1; k >= 0; k--) { res[k] = bit[k, st]; st = from[k, st]; }
            return res;
        }

        // ---------- (K1+16, K1) block code = CRC-16 (8.2.3.3): X^16+X^12+X^5+1, register preset to ones, complemented

        public static ushort Crc16(ReadOnlySpan<byte> bits)
        {
            ushort crc = 0xFFFF;
            foreach (var b in bits)
            {
                var fb = ((crc >> 15) & 1) ^ b;
                crc <<= 1; if (fb != 0) crc ^= 0x1021;
            }
            return (ushort)~crc;
        }

        public static byte[] BlockEncode(ReadOnlySpan<byte> b1)
        {
            var r = new byte[b1.Length + 16]; b1.CopyTo(r);
            var c = Crc16(b1);
            for (var i = 0; i < 16; i++) r[b1.Length + i] = (byte)((c >> (15 - i)) & 1);
            return r;
        }

        /// <summary>True when the last 16 bits are the code's check bits of the leading ones.</summary>
        public static bool BlockCheck(ReadOnlySpan<byte> b2)
        {
            var k1 = b2.Length - 16; var c = Crc16(b2[..k1]);
            for (var i = 0; i < 16; i++) if (b2[k1 + i] != ((c >> (15 - i)) & 1)) return false;
            return true;
        }

        // ---------- shortened (30,14) Reed-Muller code of the AACH (8.2.3.2): G = [ I14 | P ]

        private static readonly string[] RmP =
        {
            "1001101101100000", "0010110111100000", "1111110000100000", "1110000000111100", "1001100000111010",
            "0101010000110110", "0010110000101110", "1111111111011111", "1000001100111001", "0100001010110101",
            "0010000110101101", "0001001001110011", "0000100101101011", "0000010011100111",
        };
        private static readonly uint[] RmRows = BuildRmRows();
        private static uint[] BuildRmRows()
        {
            var rows = new uint[14];
            for (var r = 0; r < 14; r++)
            {
                uint w = 1u << (29 - r);                                  // identity part: bit r of the 30-bit word
                for (var c = 0; c < 16; c++) if (RmP[r][c] == '1') w |= 1u << (15 - c);
                rows[r] = w;
            }
            return rows;
        }

        public static byte[] RmEncode(int info14)
        {
            uint w = 0;
            for (var r = 0; r < 14; r++) if (((info14 >> (13 - r)) & 1) != 0) w ^= RmRows[r];
            var o = new byte[30]; for (var i = 0; i < 30; i++) o[i] = (byte)((w >> (29 - i)) & 1);
            return o;
        }

        /// <summary>Nearest-codeword decoding of the 30-bit block; returns the 14 information bits and the number of bits that differ.</summary>
        public static int RmDecode(ReadOnlySpan<byte> b2, out int distance)
        {
            uint rx = 0; for (var i = 0; i < 30; i++) rx = (rx << 1) | b2[i];
            var best = 0; distance = 99;
            for (var m = 0; m < (1 << 14); m++)
            {
                uint w = 0;
                for (var r = 0; r < 14; r++) if (((m >> (13 - r)) & 1) != 0) w ^= RmRows[r];
                var d = System.Numerics.BitOperations.PopCount(w ^ rx);
                if (d < distance) { distance = d; best = m; if (d == 0) break; }
            }
            return best;
        }

        // ---------- the BSCH (8.3.1.2) and the other full chains

        /// <summary>BSCH chain, encoder: 60 type-1 bits -> block code (76) + 4 zero tail bits -> RCPC 2/3 (120) -> interleave (120, 11) -> scramble with e = 0.</summary>
        public static byte[] BschEncode(ReadOnlySpan<byte> b1)
        {
            var b2 = new byte[80]; BlockEncode(b1).CopyTo(b2, 0);
            var b3 = RcpcEncode(b2, Rate.TwoThirds, 120);
            return Scramble(Interleave(b3, 11), new byte[30]);
        }

        /// <summary>BSCH, decoder: the 120 received (scrambled) bits -> the 60 type-1 bits, or null when the check bits do not agree.</summary>
        public static byte[]? BschDecode(ReadOnlySpan<byte> sb, out int errors)
        {
            var b4 = Scramble(sb, new byte[30]);
            var b3 = Deinterleave(b4, 11);
            var b2 = RcpcDecode(b3, 80, Rate.TwoThirds, out errors);
            return BlockCheck(b2.AsSpan(0, 76)) ? b2[..60] : null;
        }

        // ---------- SCH/HD (8.3.1.4.1, 124 bits in a half burst; also BNCH and STCH) and SCH/F (8.3.1.4.5, 268 bits over a whole burst)

        /// <summary>SCH/HD, decoder: 216 received bits of one block, <paramref name="e"/> the extended colour code -> the 124 type-1 bits, or null when the check bits disagree.</summary>
        public static byte[]? SchHdDecode(ReadOnlySpan<byte> block, ReadOnlySpan<byte> e, out int errors)
        {
            var b3 = Deinterleave(Scramble(block, e), 101);
            var b2 = RcpcDecode(b3, 144, Rate.TwoThirds, out errors);
            return BlockCheck(b2.AsSpan(0, 140)) ? b2[..124] : null;
        }

        public static byte[] SchHdEncode(ReadOnlySpan<byte> b1, ReadOnlySpan<byte> e)
        {
            var b2 = new byte[144]; BlockEncode(b1).CopyTo(b2, 0);
            return Scramble(Interleave(RcpcEncode(b2, Rate.TwoThirds, 216), 101), e);
        }

        /// <summary>SCH/F, decoder: block 1 followed by block 2 (432 bits) -> the 268 type-1 bits, or null.</summary>
        public static byte[]? SchFDecode(ReadOnlySpan<byte> blocks, ReadOnlySpan<byte> e, out int errors)
        {
            var b3 = Deinterleave(Scramble(blocks, e), 103);
            var b2 = RcpcDecode(b3, 288, Rate.TwoThirds, out errors);
            return BlockCheck(b2.AsSpan(0, 284)) ? b2[..268] : null;
        }

        public static byte[] SchFEncode(ReadOnlySpan<byte> b1, ReadOnlySpan<byte> e)
        {
            var b2 = new byte[288]; BlockEncode(b1).CopyTo(b2, 0);
            return Scramble(Interleave(RcpcEncode(b2, Rate.TwoThirds, 432), 103), e);
        }

        /// <summary>AACH (8.3.1.1): 30 scrambled bits -> the 14 type-1 bits as a number (first bit = most significant), and how many of the 30 bits had to be corrected.</summary>
        public static int AachDecode(ReadOnlySpan<byte> bb, ReadOnlySpan<byte> e, out int distance) => RmDecode(Scramble(bb, e), out distance);
        public static byte[] AachEncode(int info14, ReadOnlySpan<byte> e) => Scramble(RmEncode(info14), e);
    }
}
