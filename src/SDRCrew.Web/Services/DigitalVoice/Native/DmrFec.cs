using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Error-correcting codes of DMR, written from ETSI TS 102 361-1 annex B: Golay (20,8) of the slot type, Hamming (15,11,3) and (13,9,3) of the block product turbo code,
    /// the BPTC (196,96) itself (with its interleaver), the Reed-Solomon (12,9) code of the link control and the data-type CRC masks. Bits are 0/1 in byte arrays, first bit first.
    /// </summary>
    public static class DmrFec
    {
        // ---------- Golay (20,8): generator matrix table B.11, systematic [I8 | 12 parity bits]
        private static readonly int[] GolayRows =
        {
            Bits("001111011010"), Bits("110110011001"), Bits("011011001101"), Bits("001101100111"),
            Bits("110111000110"), Bits("101010010111"), Bits("100100111110"), Bits("100011101011"),
        };
        private static int Bits(string s) { var v = 0; foreach (var c in s) if (c is '0' or '1') v = (v << 1) | (c - '0'); return v; }
        private static readonly int[] GolayTable = BuildGolay();
        private static int[] BuildGolay()
        {
            var t = new int[256];
            for (var m = 0; m < 256; m++) { var p = 0; for (var r = 0; r < 8; r++) if (((m >> (7 - r)) & 1) != 0) p ^= GolayRows[r]; t[m] = (m << 12) | p; }
            return t;
        }

        /// <summary>Golay (20,8): the 20 received bits (first bit first) -> the 8 information bits, or -1 when more than 2 bits are wrong.</summary>
        public static int GolayDecode(ReadOnlySpan<byte> bits20, out int corrected)
        {
            var rx = 0; for (var i = 0; i < 20; i++) rx = (rx << 1) | bits20[i];
            var best = -1; var bestD = 99;
            for (var m = 0; m < 256; m++) { var d = System.Numerics.BitOperations.PopCount((uint)(GolayTable[m] ^ rx)); if (d < bestD) { bestD = d; best = m; } }
            corrected = bestD; return bestD <= 2 ? best : -1;
        }

        public static byte[] GolayEncode(int info8) { var w = GolayTable[info8 & 255]; var r = new byte[20]; for (var i = 0; i < 20; i++) r[i] = (byte)((w >> (19 - i)) & 1); return r; }

        // ---------- Hamming codes: parity bits (4) from the information bits, table B.14 (13,9) and B.15 (15,11); columns of the parity part left to right
        private static readonly string[] H1511 =
        {
            "1001", "1101", "1111", "1110", "0111", "1010", "0101", "1011", "1100", "0110", "0011",
        };
        private static readonly string[] H139 =
        {
            "1111", "1110", "0111", "1010", "0101", "1011", "1100", "0110", "0011",
        };
        private static int Parity(string[] rows, ReadOnlySpan<byte> info)
        {
            var p = 0; for (var r = 0; r < rows.Length; r++) if (info[r] != 0) p ^= Bits(rows[r]); return p;
        }

        /// <summary>Corrects one wrong bit of a Hamming codeword in place (n = 15: 11 + 4 bits, n = 13: 9 + 4 bits). Returns false when the syndrome points nowhere (two or more errors).</summary>
        public static bool HammingCorrect(Span<byte> word, bool is15)
        {
            var rows = is15 ? H1511 : H139; var k = rows.Length;
            var syn = Parity(rows, word[..k]);
            var got = 0; for (var i = 0; i < 4; i++) got = (got << 1) | word[k + i];
            syn ^= got;
            if (syn == 0) return true;
            // the syndrome of an error in information bit r equals the parity row r; in parity bit j it is a single bit
            for (var r = 0; r < k; r++) if (Bits(rows[r]) == syn) { word[r] ^= 1; return true; }
            for (var j = 0; j < 4; j++) if (syn == (1 << (3 - j))) { word[k + j] ^= 1; return true; }
            return false;
        }

        // ---------- BPTC (196,96) (annex B.1.1): 13 rows x 15 columns, rows 0..8 carry data (11 bits) + Hamming (15,11), rows 9..12 are column checks (13,9)

        /// <summary>
        /// Decodes the 196 payload bits of a data burst (98 bits before and 98 after the middle field, in transmission order) into the 96 information bits.
        /// Returns null when the product code still has errors after correction.
        /// </summary>
        public static byte[]? BptcDecode(ReadOnlySpan<byte> rx196)
        {
            var m = new byte[196];                                        // deinterleave: matrix bit i was sent at position (i * 181) mod 196   (B.1)
            for (var i = 0; i < 196; i++) m[i] = rx196[(i * 181) % 196];
            var g = new byte[13, 15];                                     // matrix bit 0 is the reserved bit R(3); bits 1..195 fill the matrix row by row
            for (var i = 1; i < 196; i++) g[(i - 1) / 15, (i - 1) % 15] = m[i];
            var row = new byte[15]; var col = new byte[13];
            for (var pass = 0; pass < 4; pass++)
            {
                var clean = true;
                for (var r = 0; r < 9; r++) { for (var c = 0; c < 15; c++) row[c] = g[r, c]; if (!HammingCorrect(row, true)) clean = false; for (var c = 0; c < 15; c++) g[r, c] = row[c]; }
                for (var c = 0; c < 15; c++) { for (var r = 0; r < 13; r++) col[r] = g[r, c]; if (!HammingCorrect(col, false)) clean = false; for (var r = 0; r < 13; r++) g[r, c] = col[r]; }
                if (clean && Syndromes(g)) break;
            }
            if (!Syndromes(g)) return null;
            var info = new byte[96]; var n = 0;
            for (var r = 0; r < 9; r++) for (var c = (r == 0 ? 3 : 0); c < 11; c++) info[n++] = g[r, c];
            return info;
        }

        private static bool Syndromes(byte[,] g)
        {
            var row = new byte[15]; var col = new byte[13];
            for (var r = 0; r < 9; r++) { for (var c = 0; c < 15; c++) row[c] = g[r, c]; var s = Parity(H1511, row.AsSpan(0, 11)); var got = 0; for (var i = 0; i < 4; i++) got = (got << 1) | row[11 + i]; if (s != got) return false; }
            for (var c = 0; c < 15; c++) { for (var r = 0; r < 13; r++) col[r] = g[r, c]; var s = Parity(H139, col.AsSpan(0, 9)); var got = 0; for (var i = 0; i < 4; i++) got = (got << 1) | col[9 + i]; if (s != got) return false; }
            return true;
        }

        /// <summary>Encoder (for tests): 96 information bits -> the 196 bits as transmitted.</summary>
        public static byte[] BptcEncode(ReadOnlySpan<byte> info96)
        {
            var g = new byte[13, 15]; var n = 0;
            for (var r = 0; r < 9; r++) for (var c = (r == 0 ? 3 : 0); c < 11; c++) g[r, c] = info96[n++];
            var row = new byte[15];
            for (var r = 0; r < 9; r++) { for (var c = 0; c < 11; c++) row[c] = g[r, c]; var p = Parity(H1511, row.AsSpan(0, 11)); for (var i = 0; i < 4; i++) g[r, 11 + i] = (byte)((p >> (3 - i)) & 1); }
            var col = new byte[13];
            for (var c = 0; c < 15; c++) { for (var r = 0; r < 9; r++) col[r] = g[r, c]; var p = Parity(H139, col.AsSpan(0, 9)); for (var i = 0; i < 4; i++) g[9 + i, c] = (byte)((p >> (3 - i)) & 1); }
            var m = new byte[196]; for (var i = 1; i < 196; i++) m[i] = g[(i - 1) / 15, (i - 1) % 15];
            var tx = new byte[196]; for (var i = 0; i < 196; i++) tx[(i * 181) % 196] = m[i];
            return tx;
        }

        // ---------- Reed-Solomon (12,9) over GF(2^8) (B.3.6): g(x) = x^3 + 0x0e x^2 + 0x38 x + 0x40, field polynomial x^8+x^4+x^3+x^2+1

        private static readonly byte[] Exp = new byte[512]; private static readonly byte[] Log = new byte[256];
        static DmrFec() { var x = 1; for (var i = 0; i < 255; i++) { Exp[i] = (byte)x; Log[x] = (byte)i; x <<= 1; if (x >= 256) x ^= 0x11D; } for (var i = 255; i < 512; i++) Exp[i] = Exp[i - 255]; }
        private static byte Mul(int a, int b) => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];

        /// <summary>The three parity bytes of nine message bytes.</summary>
        public static byte[] Rs129Parity(ReadOnlySpan<byte> m9)
        {
            // remainder of m(x) * x^3 divided by g(x), message byte 0 is the highest power
            var reg = new byte[3];
            foreach (var b in m9)
            {
                var fb = (byte)(b ^ reg[0]);
                reg[0] = (byte)(reg[1] ^ Mul(fb, 0x0e)); reg[1] = (byte)(reg[2] ^ Mul(fb, 0x38)); reg[2] = Mul(fb, 0x40);
            }
            return reg;
        }

        /// <summary>Checks 12 bytes (9 message + 3 parity); <paramref name="mask"/> is XORed onto the parity bytes first (the data-type CRC mask of table B.21: 0x96 voice header, 0x99 terminator).</summary>
        public static bool Rs129Check(ReadOnlySpan<byte> b12, byte mask)
        {
            var p = Rs129Parity(b12[..9]);
            return p[0] == (b12[9] ^ mask) && p[1] == (b12[10] ^ mask) && p[2] == (b12[11] ^ mask);
        }

        // ---------- Quadratic residue (16,7,6) of the EMB field (table B.12): 7 information bits (colour code 4, PI 1, LCSS 2) + 9 parity bits

        private static readonly int[] QrRows = { Bits("001001111"), Bits("100011110"), Bits("110110111"), Bits("111100010"), Bits("111001001"), Bits("011100101"), Bits("001110011") };
        private static int QrWord(int info7) { var p = 0; for (var r = 0; r < 7; r++) if (((info7 >> (6 - r)) & 1) != 0) p ^= QrRows[r]; return (info7 << 9) | p; }

        /// <summary>EMB: 16 received bits -> 7 information bits (colour code, PI, LCSS), or -1 when more than 2 bits are wrong.</summary>
        public static int QrDecode(ReadOnlySpan<byte> bits16)
        {
            var rx = 0; for (var i = 0; i < 16; i++) rx = (rx << 1) | bits16[i];
            var best = -1; var bestD = 99;
            for (var m = 0; m < 128; m++) { var d = System.Numerics.BitOperations.PopCount((uint)(QrWord(m) ^ rx)); if (d < bestD) { bestD = d; best = m; } }
            return bestD <= 2 ? best : -1;
        }

        public static byte[] QrEncode(int info7) { var w = QrWord(info7); var r = new byte[16]; for (var i = 0; i < 16; i++) r[i] = (byte)((w >> (15 - i)) & 1); return r; }

        // ---------- Hamming (16,11,4) (table B.16): the embedded link control rows, 5 parity bits
        private static readonly string[] H1611 = { "10011", "11010", "11111", "11100", "01110", "10101", "01011", "10110", "11001", "01101", "00111" };

        private static int Parity5(ReadOnlySpan<byte> info11) { var p = 0; for (var r = 0; r < 11; r++) if (info11[r] != 0) p ^= Bits(H1611[r]); return p; }

        /// <summary>Corrects one wrong bit of a row (11 + 5 bits); false when the row has two or more errors.</summary>
        public static bool Hamming1611Correct(Span<byte> row16)
        {
            var syn = Parity5(row16[..11]); var got = 0; for (var i = 0; i < 5; i++) got = (got << 1) | row16[11 + i]; syn ^= got;
            if (syn == 0) return true;
            for (var r = 0; r < 11; r++) if (Bits(H1611[r]) == syn) { row16[r] ^= 1; return true; }
            for (var j = 0; j < 5; j++) if (syn == (1 << (4 - j))) { row16[11 + j] ^= 1; return true; }
            return false;
        }

        // ---------- embedded link control (B.2.1, figure B.3): four 32-bit fields -> 72 bits of link control, checksum mod 31

        /// <summary>Decodes the four embedded fields of a voice superframe (bursts B, C, D, E; 32 bits each, in order) into the 72-bit link control, or null.</summary>
        public static byte[]? EmbeddedLcDecode(ReadOnlySpan<byte> fields128)
        {
            var g = new byte[8, 16];
            for (var j = 0; j < 128; j++) g[j % 8, j / 8] = fields128[j];       // the transmit sequence is the matrix read column by column
            var row = new byte[16];
            for (var r = 0; r < 7; r++) { for (var c = 0; c < 16; c++) row[c] = g[r, c]; if (!Hamming1611Correct(row)) return null; for (var c = 0; c < 16; c++) g[r, c] = row[c]; }
            for (var c = 0; c < 16; c++) { var x = 0; for (var r = 0; r < 8; r++) x ^= g[r, c]; if (x != 0) return null; }     // every column has an even number of ones
            var lc = new byte[72]; var n = 0; var cs = 0;
            for (var r = 0; r < 7; r++) { var cols = r < 2 ? 11 : 10; for (var c = 0; c < cols; c++) lc[n++] = g[r, c]; if (r >= 2) cs = (cs << 1) | g[r, 10]; }
            var by = ToBytes(lc); var sum = 0; foreach (var b in by) sum += b;
            return sum % 31 == cs ? lc : null;
        }

        /// <summary>Encoder for tests: 72 bits of link control -> the four embedded fields (128 bits).</summary>
        public static byte[] EmbeddedLcEncode(ReadOnlySpan<byte> lc72)
        {
            var g = new byte[8, 16]; var n = 0; var by = ToBytes(lc72); var sum = 0; foreach (var b in by) sum += b; var cs = sum % 31;
            for (var r = 0; r < 7; r++)
            {
                var cols = r < 2 ? 11 : 10; for (var c = 0; c < cols; c++) g[r, c] = lc72[n++];
                if (r >= 2) g[r, 10] = (byte)((cs >> (6 - r)) & 1);
                var info = new byte[11]; for (var c = 0; c < 11; c++) info[c] = g[r, c]; var p = Parity5(info); for (var i = 0; i < 5; i++) g[r, 11 + i] = (byte)((p >> (4 - i)) & 1);
            }
            for (var c = 0; c < 16; c++) { var x = 0; for (var r = 0; r < 7; r++) x ^= g[r, c]; g[7, c] = (byte)x; }
            var tx = new byte[128]; for (var j = 0; j < 128; j++) tx[j] = g[j % 8, j / 8];
            return tx;
        }

        // ---------- Hamming (7,4,3) of the TACT field of the CACH (table B.17): AT, TC, LCSS(2) + 3 parity bits

        private static readonly int[] H74 = { 0b101, 0b111, 0b110, 0b011 };

        /// <summary>TACT: the 7 received bits (AT, TC, LS1, LS0, H2, H1, H0) -> the 4 information bits (AT TC LS1 LS0), single error corrected; -1 when the word does not match any codeword within one bit.</summary>
        public static int TactDecode(ReadOnlySpan<byte> bits7)
        {
            var rx = 0; for (var i = 0; i < 7; i++) rx = (rx << 1) | bits7[i];
            for (var m = 0; m < 16; m++)
            {
                var p = 0; for (var r = 0; r < 4; r++) if (((m >> (3 - r)) & 1) != 0) p ^= H74[r];
                if (System.Numerics.BitOperations.PopCount((uint)((((m << 3) | p)) ^ rx)) <= 1) return m;
            }
            return -1;
        }

        /// <summary>The 24 bits of a CACH in transmission order -> (TACT bits AT, TC, LS1, LS0, H2, H1, H0) and the 17 payload bits P(16)..P(0), figure B.9.</summary>
        public static (byte[] tact, byte[] payload) CachDeinterleave(ReadOnlySpan<byte> bits24)
        {
            // positions in the transmitted order: index 0 = AT, 4 = TC, 8 = LS1, 12 = LS0, 14 = H2, 18 = H1, 22 = H0; the rest is payload P16..P0
            var tactIdx = new[] { 0, 4, 8, 12, 14, 18, 22 };
            var tact = new byte[7]; for (var i = 0; i < 7; i++) tact[i] = bits24[tactIdx[i]];
            var payload = new byte[17]; var n = 0; for (var i = 0; i < 24; i++) if (Array.IndexOf(tactIdx, i) < 0) payload[n++] = bits24[i];
            return (tact, payload);
        }

        public static byte[] ToBytes(ReadOnlySpan<byte> bits) { var r = new byte[(bits.Length + 7) / 8]; for (var i = 0; i < bits.Length; i++) r[i >> 3] |= (byte)(bits[i] << (7 - (i & 7))); return r; }
    }
}
