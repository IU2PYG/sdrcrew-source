using System;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Port of the two-dimensional bit buffer of rtl_433 (Tommy Vestermark, GPL-2.0-or-later). Bits are stored MSB first.
    /// <summary>Rows of bits, as produced by the pulse slicers and read by the device decoders.</summary>
    public sealed class BitBuffer
    {
        public const int Cols = 128, MaxRows = 50;
        public readonly byte[][] Bb = new byte[MaxRows][];
        public readonly int[] BitsPerRow = new int[MaxRows];
        public readonly int[] SyncsBeforeRow = new int[MaxRows];
        public int NumRows;

        public BitBuffer() { for (var i = 0; i < MaxRows; i++) Bb[i] = new byte[Cols + 2]; }

        public void Clear() { for (var i = 0; i < MaxRows; i++) { Array.Clear(Bb[i]); BitsPerRow[i] = 0; SyncsBeforeRow[i] = 0; } NumRows = 0; }

        public void AddBit(int bit)
        {
            if (NumRows == 0) NumRows = 1;
            var r = NumRows - 1; var n = BitsPerRow[r];
            if (n >= (Bb[r].Length - 2) * 8)
            {
                // the original stores rows back to back, so a long row (a sensor with a 14400-bit preamble) simply runs into the memory of the following
                // rows, up to BITBUF_MAX_ROW_BITS = 50 * 128 * 8 bits: here the row's own array grows instead
                if (n >= MaxRows * Cols * 8) return;
                var bigger = new byte[Math.Min(Bb[r].Length * 2, MaxRows * Cols + 2)]; Array.Copy(Bb[r], bigger, Bb[r].Length); Bb[r] = bigger;
            }
            if (bit != 0) Bb[r][n / 8] |= (byte)(1 << (7 - n % 8));
            BitsPerRow[r]++;
        }

        public void AddRow()
        {
            if (NumRows == 0) NumRows = 1;
            if (NumRows < MaxRows) NumRows++;
            else BitsPerRow[NumRows - 1] = 0;
        }

        public void AddSync()
        {
            if (NumRows == 0) NumRows = 1;
            if (BitsPerRow[NumRows - 1] != 0) AddRow();
            SyncsBeforeRow[NumRows - 1]++;
        }

        public void Invert()
        {
            for (var row = 0; row < NumRows; row++)
            {
                if (BitsPerRow[row] <= 0) continue;
                var b = Bb[row]; var lastCol = (BitsPerRow[row] - 1) / 8; var lastBits = (BitsPerRow[row] - 1) % 8 + 1;
                for (var c = 0; c <= lastCol; c++) b[c] = (byte)~b[c];
                b[lastCol] ^= (byte)(0xFF >> lastBits);
            }
        }

        public int Bit(int row, int pos) => (Bb[row][pos >> 3] >> (7 - (pos & 7))) & 1;

        /// <summary>Copies <paramref name="len"/> bits starting at bit <paramref name="pos"/> of a row into a byte array (unused bits of the last byte cleared).</summary>
        public void ExtractBytes(int row, int pos, byte[] outp, int len)
        {
            if (len == 0) return;
            var bits = Bb[row];
            if ((pos & 7) == 0) Array.Copy(bits, pos / 8, outp, 0, (len + 7) / 8);
            else
            {
                var shift = 8 - (pos & 7); var bytes = (len + 7) >> 3; var p = 0; var at = pos >> 3; int word = bits[at];
                while (bytes-- > 0) { word <<= 8; word |= bits[++at]; outp[p++] = (byte)((word >> shift) & 0xFF); }
            }
            if ((len & 7) != 0) outp[(len - 1) / 8] &= (byte)(0xFF00 >> (len & 7));
        }

        public void ExtractBytes(int row, int pos, ref byte outp, int len) { var t = new byte[(len + 7) / 8 + 1]; ExtractBytes(row, pos, t, len); outp = t[0]; }
        public void ExtractBytes(int row, int pos, Span<byte> outp, int len) { var t = new byte[(len + 7) / 8 + 1]; ExtractBytes(row, pos, t, len); t.AsSpan(0, Math.Min(t.Length, outp.Length)).CopyTo(outp); }
        public byte[] Extract(int row, int pos, int len) { var o = new byte[(len + 7) / 8 + 1]; ExtractBytes(row, pos, o, len); return o; }

        /// <summary>Position of the first occurrence of the pattern at or after <paramref name="start"/>, or the row length when not found.</summary>
        public int Search(int row, int start, byte[] pattern, int patternBits)
        {
            var len = BitsPerRow[row]; var ipos = start; var ppos = 0;
            while (ipos < len && ppos < patternBits)
            {
                if (Bit(row, ipos) == ((pattern[ppos >> 3] >> (7 - (ppos & 7))) & 1)) { ppos++; ipos++; if (ppos == patternBits) return ipos - patternBits; }
                else { ipos -= ppos; ipos++; ppos = 0; }
            }
            return len;
        }

        public int ManchesterDecode(int row, int start, BitBuffer outbuf, int max)
        {
            var len = BitsPerRow[row]; var ipos = start;
            if (max != 0 && len > start + max * 2) len = start + max * 2;
            while (ipos < len)
            {
                var b1 = Bit(row, ipos++); if (ipos >= len + 0 && ipos >= BitsPerRow[row]) { }
                var b2 = Bit(row, ipos++);
                if (b1 == b2) break;
                outbuf.AddBit(b2);
            }
            return ipos;
        }

        public int DifferentialManchesterDecode(int row, int start, BitBuffer outbuf, int max)
        {
            var len = BitsPerRow[row]; var ipos = start; int bit1, bit2 = 0;
            if (max != 0 && len > start + max * 2) len = start + max * 2;
            while (ipos < len)
            {
                bit1 = Bit(row, ipos++); bit2 = Bit(row, ipos++); var bit3 = Bit(row, ipos);
                if (bit1 != bit2)
                {
                    if (bit2 != bit3) outbuf.AddBit(0);
                    else { bit2 = bit1; ipos -= 1; break; }
                }
                else { bit2 = 1 - bit1; ipos -= 2; break; }
            }
            while (ipos < len)
            {
                bit1 = Bit(row, ipos++);
                if (bit1 == bit2) break;
                bit2 = Bit(row, ipos++);
                outbuf.AddBit(bit1 == bit2 ? 1 : 0);
            }
            return ipos;
        }

        public bool CompareRows(int a, int b, int maxBits)
        {
            if (maxBits == 0 || BitsPerRow[a] < maxBits || BitsPerRow[b] < maxBits)
            {
                if (BitsPerRow[a] != BitsPerRow[b]) return false;
                var n = (BitsPerRow[a] + 7) / 8;
                for (var i = 0; i < n; i++) if (Bb[a][i] != Bb[b][i]) return false;
                return true;
            }
            for (var i = 0; i < maxBits / 8; i++) if (Bb[a][i] != Bb[b][i]) return false;
            var last = (maxBits - 1) / 8; var mask = 0xFF00 >> (maxBits & 7);
            return (Bb[a][last] & mask) == (Bb[b][last] & mask);
        }

        public int CountRepeats(int row, int maxBits) { var cnt = 0; for (var i = 0; i < NumRows; i++) if (CompareRows(row, i, maxBits)) cnt++; return cnt; }

        public int FindRepeatedRow(int minRepeats, int minBits)
        {
            for (var i = 0; i < NumRows; i++) if (BitsPerRow[i] >= minBits && CountRepeats(i, 0) >= minRepeats) return i;
            return -1;
        }

        public int FindRepeatedPrefix(int minRepeats, int minBits)
        {
            for (var i = 0; i < NumRows; i++) if (BitsPerRow[i] >= minBits && CountRepeats(i, minBits) >= minRepeats) return i;
            return -1;
        }
    }
}
