using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// P25 phase 1 (TIA-102 common air interface) channel coding, receive side: NID with its BCH(63,16) code, status symbol removal, the rate 1/2 trellis code of the control channel
    /// blocks, CRC-CCITT and the Hamming/Golay/Reed-Solomon codes of voice frame headers. Written from the public bit-level facts of the air interface.
    /// </summary>
    public static class P25Fec
    {
        // ---- NID: 12-bit NAC, 4-bit DUID, 47 BCH parity bits, 1 extra bit.  g(x) = 1+x+x4+x5+x7+x8+x11+x14+x15+x20+x22+x23+x24+x25+x27+x28+x29+x31+x34+x35+x36+x38+x39+x42+x44+x46+x47
        private static readonly int[] GenExp = { 0, 1, 4, 5, 7, 8, 11, 14, 15, 20, 22, 23, 24, 25, 27, 28, 29, 31, 34, 35, 36, 38, 39, 42, 44, 46, 47 };
        private static readonly ulong Gen = BuildGen();
        private static ulong BuildGen() { ulong g = 0; foreach (var e in GenExp) g |= 1UL << e; return g; }

        /// <summary>The 64 NID bits (MSB first as bytes of bits) for a NAC and DUID: data, remainder of x^47 * data(x) mod g(x), extra bit.</summary>
        public static byte[] NidWord(int nac, int duid, int extraBit)
        {
            var m = ((nac & 0xFFF) << 4) | (duid & 0xF);                       // 16 data bits, bit 0 of the sequence = NAC MSB
            ulong rem = 0;
            for (var i = 0; i < 16; i++)                                        // the air order is lowest power first: the reversed word is the polynomial codeword
            {
                var bit = (ulong)((m >> i) & 1);
                var top = (rem >> 46) & 1; rem = (rem << 1) & ((1UL << 47) - 1);
                if ((top ^ bit) != 0) rem ^= Gen & ((1UL << 47) - 1);
            }
            var w = new byte[64];
            for (var i = 0; i < 16; i++) w[i] = (byte)((m >> (15 - i)) & 1);
            for (var i = 0; i < 47; i++) w[16 + i] = (byte)((rem >> i) & 1);    // parity bits lowest power first
            w[63] = (byte)extraBit; return w;
        }

        public static readonly int[] ValidDuids = { 0x0, 0x3, 0x5, 0x7, 0xA, 0xC, 0xF };

        /// <summary>Best (NAC, DUID) for received NID bits; distance over the 63 BCH bits. Accepts only when at most <paramref name="maxErrors"/> bits differ.</summary>
        public static bool DecodeNid(byte[] nid, int maxErrors, out int nac, out int duid, out int errors)
        {
            nac = 0; duid = -1; errors = 99;
            var rawNac = 0; for (var i = 0; i < 12; i++) rawNac = (rawNac << 1) | nid[i];
            var cands = new List<int> { rawNac };
            for (var b = 0; b < 12; b++) cands.Add(rawNac ^ (1 << b));
            foreach (var cn in cands)
                foreach (var d in ValidDuids)
                {
                    var w = NidWord(cn, d, 0); var e = 0; for (var i = 0; i < 63; i++) if (w[i] != nid[i]) e++;
                    if (e < errors) { errors = e; nac = cn; duid = d; }
                }
            return errors <= maxErrors;
        }

        // ---- trellis code 1/2 (control channel blocks): 196 bits, deinterleave, 4-bit codeword per dibit, state = previous dibit
        private static readonly int[] Deint = BuildDeint();
        private static int[] BuildDeint()
        {
            var t = new List<int>();
            for (var r = 0; r < 12; r++) for (var c = 0; c < 4; c++) for (var k = 0; k < 4; k++) t.Add(c * 48 + 4 * r + k);
            for (var k = 0; k < 4; k++) t.Add(48 + k);
            // the table is built column-major: row r holds 4r..4r+3, 52+4r.., 100+4r.., 148+4r..
            var res = new List<int>(); for (var r = 0; r < 12; r++) for (var c = 0; c < 4; c++) for (var k = 0; k < 4; k++) res.Add((c == 0 ? 0 : c == 1 ? 52 : c == 2 ? 100 : 148) + 4 * r + k);
            for (var k = 0; k < 4; k++) res.Add(48 + k);
            return res.ToArray();
        }
        private static readonly int[,] NextWords = { { 0x2, 0xC, 0x1, 0xF }, { 0xE, 0x0, 0xD, 0x3 }, { 0x9, 0x7, 0xA, 0x4 }, { 0x5, 0xB, 0x6, 0x8 } };
        private static int Pop(int v) { var c = 0; while (v != 0) { c += v & 1; v >>= 1; } return c; }

        /// <summary>Decodes one 196-bit trellis block (status symbols already removed) into 12 bytes (48 dibits). <paramref name="inverse"/> selects the direction of the deinterleave table.</summary>
        public static byte[]? TrellisDecode(byte[] bits196, bool inverse, out int cost)
        {
            var d = new byte[196];
            for (var j = 0; j < 196; j++) { if (inverse) d[Deint[j]] = bits196[j]; else d[j] = bits196[Deint[j]]; }
            var cw = new int[49]; for (var k = 0; k < 49; k++) cw[k] = (d[4 * k] << 3) | (d[4 * k + 1] << 2) | (d[4 * k + 2] << 1) | d[4 * k + 3];
            var inf = 1 << 20; var pm = new int[4] { 0, inf, inf, inf }; var back = new byte[49, 4]; var dib = new byte[49, 4];
            for (var k = 0; k < 49; k++)
            {
                var np = new int[4] { inf, inf, inf, inf };
                for (var s = 0; s < 4; s++)
                {
                    if (pm[s] >= inf) continue;
                    for (var x = 0; x < 4; x++)
                    {
                        var c = pm[s] + Pop(cw[k] ^ NextWords[s, x]);
                        if (c < np[x]) { np[x] = c; back[k, x] = (byte)s; dib[k, x] = (byte)x; }
                    }
                }
                pm = np;
            }
            var best = 0; for (var s = 1; s < 4; s++) if (pm[s] < pm[best]) best = s;
            cost = pm[best]; var o = new int[49]; var st = best;
            for (var k = 48; k >= 0; k--) { o[k] = dib[k, st]; st = back[k, st]; }
            var bytes = new byte[12];
            for (var i = 0; i < 48; i++) { bytes[i >> 2] |= (byte)(o[i] << (6 - 2 * (i & 3))); }
            return bytes;
        }

        /// <summary>CRC-CCITT of a 12-byte control block: polynomial 0x1021, initial value 0, final XOR 0xFFFF over the first 10 bytes; compared to the last two bytes.</summary>
        public static bool BlockCrcOk(byte[] b)
        {
            var reg = 0;
            for (var i = 0; i < 10; i++) { reg ^= b[i] << 8; for (var k = 0; k < 8; k++) reg = (reg & 0x8000) != 0 ? ((reg << 1) ^ 0x1021) & 0xFFFF : (reg << 1) & 0xFFFF; }
            return ((reg ^ 0xFFFF) & 0xFFFF) == ((b[10] << 8) | b[11]);
        }
    }
}
