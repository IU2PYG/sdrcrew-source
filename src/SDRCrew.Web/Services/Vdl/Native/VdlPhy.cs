using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Vdl.Native
{
    /// <summary>Constants and small codes of the VDL Mode 2 physical layer (ICAO Annex 10 Vol. III, ETSI EN 301 841-1).</summary>
    public static class VdlTables
    {
        public const int SymbolRate = 10500;
        /// <summary>The 15 phase steps (in units of pi/4) between the 16 symbols of the unique word.</summary>
        public static readonly int[] UniqueWordSteps = { 3, 2, 4, 0, 1, 6, 4, 1, 7, 2, 5, 6, 5, 7, 3 };
        /// <summary>The 3-bit value sent for a phase step of k times pi/4 (Gray coded).</summary>
        public static readonly int[] Gray = { 0, 1, 3, 2, 6, 7, 5, 4 };

        private static readonly int[] HeaderParity =
        {
            0b0000000011111111111110000, 0b0011111100001111111101000, 0b1100011100110000111100100, 0b1101101101010011001100010, 0b0110100111100101010100001,
        };

        private static readonly Dictionary<int, int> HeaderTable = BuildHeaderTable();

        private static int Syndrome(int word)
        {
            var s = 0;
            for (var i = 0; i < 5; i++) s |= (System.Numerics.BitOperations.PopCount((uint)(word & HeaderParity[i])) & 1) << (4 - i);
            return s;
        }

        private static Dictionary<int, int> BuildHeaderTable()
        {
            var t = new Dictionary<int, int> { [0] = 0 };
            for (var i = 0; i < 25; i++) { var sy = Syndrome(1 << i); t.TryAdd(sy, 1 << i); }
            for (var i = 0; i < 25; i++) for (var j = i + 1; j < 25; j++) { var sy = Syndrome((1 << i) | (1 << j)); t.TryAdd(sy, (1 << i) | (1 << j)); }
            return t;
        }

        /// <summary>The 25 header bits (the first received is the most significant) -> the transmission length in bits, or -1 when the (25,20) code finds an error it cannot repair or the reserved bits are not 0.</summary>
        public static int DecodeHeader(int word25)
        {
            var sy = Syndrome(word25);
            if (!HeaderTable.TryGetValue(sy, out var err)) return -1;
            var w = word25 ^ err;
            if ((w >> 22) != 0) return -1;                       // the three reserved bits
            var len = 0; var v = (w >> 5) & 0x1FFFF;
            for (var i = 0; i < 17; i++) if ((v >> i & 1) != 0) len |= 1 << (16 - i);    // the length is sent least significant bit first
            return len;
        }

        /// <summary>Header word for a length (used by tests and by anything that builds a burst): reserved 000, 17 bits length LSB first, 5 check bits.</summary>
        public static int EncodeHeader(int len)
        {
            var v = 0; for (var i = 0; i < 17; i++) if ((len >> i & 1) != 0) v |= 1 << (16 - i);
            var w = v << 5;
            for (var f = 0; f < 32; f++) if (Syndrome(w | f) == 0) return w | f;
            return w;
        }
    }

    /// <summary>The 15 bit scrambler x^15 + x + 1 (seed 0x6959) that runs from the first header bit through the whole burst.</summary>
    public sealed class VdlScrambler
    {
        private int _lfsr = 0x6959;
        public int Next() { var b = (_lfsr ^ (_lfsr >> 14)) & 1; _lfsr = (_lfsr >> 1) | (b << 14); return b; }
    }

    /// <summary>Reed-Solomon (255,249) over GF(2^8) (field polynomial 0x187, first root alpha^120, six roots) with errors and erasures.</summary>
    public static class VdlReedSolomon
    {
        public const int Fcr = 120, Roots = 6;
        private static readonly byte[] Exp = new byte[512]; private static readonly int[] Log = new int[256];
        private static readonly byte[] Gen;

        static VdlReedSolomon()
        {
            var x = 1;
            for (var i = 0; i < 255; i++) { Exp[i] = (byte)x; Log[x] = i; x <<= 1; if ((x & 0x100) != 0) x ^= 0x187; }
            for (var i = 255; i < 512; i++) Exp[i] = Exp[i - 255];
            // generator polynomial: product of (x - alpha^(fcr+i)), i = 0..5; Gen[0] is the highest coefficient
            var g = new List<byte> { 1 };
            for (var i = 0; i < Roots; i++)
            {
                var root = Exp[(Fcr + i) % 255]; var ng = new byte[g.Count + 1];
                for (var j = 0; j < g.Count; j++) { ng[j] ^= g[j]; ng[j + 1] ^= Mul(g[j], root); }
                g = new List<byte>(ng);
            }
            Gen = g.ToArray();
        }

        public static byte Mul(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];
        private static byte Div(byte a, byte b) => a == 0 ? (byte)0 : Exp[(Log[a] + 255 - Log[b]) % 255];
        private static byte Pow(int e) => Exp[((e % 255) + 255) % 255];

        /// <summary>The six parity bytes of up to 249 data bytes (the data are taken as right aligned, i.e. zero padded in front).</summary>
        public static byte[] Parity(byte[] data)
        {
            var reg = new byte[Roots];
            foreach (var d in data)
            {
                var fb = (byte)(d ^ reg[0]);
                for (var i = 0; i < Roots - 1; i++) reg[i] = (byte)(reg[i + 1] ^ Mul(fb, Gen[i + 1]));
                reg[Roots - 1] = Mul(fb, Gen[Roots]);
            }
            return reg;
        }

        /// <summary>
        /// Corrects a block in place. <paramref name="block"/> is the 255 byte codeword (data first, zero padded in front for a shortened block, then 6 parity bytes);
        /// <paramref name="erased"/> lists positions known to be missing. Returns the number of corrected bytes, or -1 when it cannot be corrected.
        /// </summary>
        public static int Decode(byte[] block, IReadOnlyList<int>? erased = null)
        {
            // syndromes S_i = r(alpha^(fcr+i))
            var s = new byte[Roots]; var any = false;
            for (var i = 0; i < Roots; i++)
            {
                byte acc = 0; var root = Pow(Fcr + i);
                foreach (var b in block) acc = (byte)(Mul(acc, root) ^ b);
                s[i] = acc; if (acc != 0) any = true;
            }
            if (!any) return 0;
            var er = erased?.ToList() ?? new List<int>();
            // erasure locator
            var lambda = new byte[Roots + 1]; lambda[0] = 1;
            foreach (var pos in er)
            {
                var xloc = Pow(254 - pos);                                      // position p (0 = first byte) has locator alpha^(254-p)
                for (var j = Roots; j >= 1; j--) lambda[j] ^= Mul(xloc, lambda[j - 1]);
            }
            // Berlekamp-Massey from the erasure locator
            var b0 = (byte[])lambda.Clone(); var l = er.Count; var m = 1; byte bb = 1;
            for (var n = er.Count; n < Roots; n++)
            {
                byte d = s[n];
                for (var j = 1; j <= l; j++) d ^= Mul(lambda[j], s[n - j]);
                if (d == 0) { m++; continue; }
                var t = (byte[])lambda.Clone(); var coef = Div(d, bb);
                for (var j = 0; j + m <= Roots; j++) lambda[j + m] ^= Mul(coef, b0[j]);
                if (2 * (l - er.Count) <= n - er.Count) { l = n + 1 - l + er.Count; b0 = t; bb = d; m = 1; } else m++;
            }
            // Chien search over all positions
            var locs = new List<int>();
            for (var p = 0; p < 255; p++)
            {
                var xinv = Pow(-(254 - p)); byte v = 0; var pw = (byte)1;
                for (var j = 0; j <= Roots; j++) { v ^= Mul(lambda[j], pw); pw = Mul(pw, xinv); }
                if (v == 0) locs.Add(p);
            }
            if (locs.Count == 0 || locs.Count != l) return -1;
            // error evaluator omega = S(x) * lambda(x) mod x^6, then Forney
            var omega = new byte[Roots];
            for (var i = 0; i < Roots; i++) { byte a = 0; for (var j = 0; j <= i; j++) a ^= Mul(lambda[j], s[i - j]); omega[i] = a; }
            foreach (var p in locs)
            {
                var x = Pow(254 - p); var xinv = Pow(-(254 - p));
                byte num = 0, pw = 1; for (var i = 0; i < Roots; i++) { num ^= Mul(omega[i], pw); pw = Mul(pw, xinv); }
                byte den = 0; pw = 1;
                for (var j = 1; j <= Roots; j += 2) { den ^= Mul(lambda[j], Pow(-(254 - p) * (j - 1))); }
                if (den == 0) return -1;
                var mag = Div(num, den);
                // the first consecutive root is alpha^fcr: scale by x^(1-fcr)
                mag = Mul(mag, Pow((254 - p) * (1 - Fcr)));
                block[p] ^= mag;
            }
            // check
            for (var i = 0; i < Roots; i++)
            {
                byte acc = 0; var root = Pow(Fcr + i);
                foreach (var b in block) acc = (byte)(Mul(acc, root) ^ b);
                if (acc != 0) return -1;
            }
            return locs.Count;
        }
    }

    /// <summary>The 16 bit CRC of AVLC frames (HDLC FCS-16): good frames leave the residue 0xF0B8.</summary>
    public static class VdlCrc
    {
        public static ushort Compute(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFF;
            foreach (var b in data) { crc ^= b; for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1; }
            return (ushort)crc;
        }
        public static bool Good(ReadOnlySpan<byte> frameWithFcs) => frameWithFcs.Length >= 3 && Compute(frameWithFcs) == 0xF0B8;
        public static byte[] AppendFcs(byte[] data) { var c = (ushort)~Compute(data); var r = new byte[data.Length + 2]; data.CopyTo(r, 0); r[^2] = (byte)c; r[^1] = (byte)(c >> 8); return r; }
    }
}
