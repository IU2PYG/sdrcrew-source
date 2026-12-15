using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Aac
{
    public sealed class AacException : Exception { public AacException(string m) : base(m) { } }

    /// <summary>MSB-first bit reader over a byte array.</summary>
    public sealed class AacBitReader
    {
        private readonly byte[] _d; private readonly int _endBit; public int Pos;
        public AacBitReader(byte[] data, int offset, int length) { _d = data; Pos = offset * 8; _endBit = (offset + length) * 8; }
        public int BitsLeft => _endBit - Pos;
        public int Read(int n)
        {
            if (n == 0) return 0;
            if (Pos + n > _endBit) throw new AacException("end of data");
            uint v = 0; var left = n;
            while (left > 0)
            {
                var b = _d[Pos >> 3]; var avail = 8 - (Pos & 7); var take = Math.Min(avail, left);
                v = (v << take) | (uint)((b >> (avail - take)) & ((1 << take) - 1)); Pos += take; left -= take;
            }
            return (int)v;
        }
        public int ReadBit() { if (Pos >= _endBit) throw new AacException("end of data"); var v = (_d[Pos >> 3] >> (7 - (Pos & 7))) & 1; Pos++; return v; }
        public bool ReadBool() => ReadBit() != 0;
        public void Skip(int n) { if (Pos + n > _endBit) throw new AacException("end of data"); Pos += n; }
        public void ByteAlign() { Pos = (Pos + 7) & ~7; }
    }

    /// <summary>Huffman decoder for the AAC spectral and scale factor codebooks (tables from JAAD, public domain), built as binary trees.</summary>
    internal static class AacHuffman
    {
        private sealed class Tree
        {
            public int[] Child = new int[2 * 1024]; public int Nodes = 1; public int[][] Entries = null!;
            public Tree() { Array.Fill(Child, 0); }
            public void Add(int len, int cw, int leaf)
            {
                var node = 0;
                for (var i = len - 1; i >= 0; i--)
                {
                    var bit = (cw >> i) & 1; var idx = node * 2 + bit;
                    if (i == 0) { Child[idx] = -(leaf + 1); return; }
                    if (Child[idx] <= 0) { if (Nodes * 2 + 2 > Child.Length) Array.Resize(ref Child, Child.Length * 2); Child[idx] = Nodes++; }
                    node = Child[idx];
                }
            }
        }

        private static readonly Tree[] Books = new Tree[11]; private static readonly Tree Sf = Build(Codebooks.HCB_SF);
        private static readonly bool[] Unsigned = { false, false, true, true, false, false, true, true, true, true, true };

        static AacHuffman() { for (var i = 0; i < 11; i++) Books[i] = Build(Codebooks.CODEBOOKS[i]); }

        private static Tree Build(int[][] table)
        {
            var t = new Tree { Entries = table };
            for (var i = 0; i < table.Length; i++) t.Add(table[i][0], table[i][1], i);
            return t;
        }

        private static int Walk(AacBitReader br, Tree t)
        {
            var node = 0;
            for (var n = 0; n < 32; n++)
            {
                var c = t.Child[node * 2 + br.ReadBit()];
                if (c < 0) return -c - 1;
                if (c == 0) throw new AacException("bad Huffman code");
                node = c;
            }
            throw new AacException("bad Huffman code");
        }

        /// <summary>Scale factor delta + 60 (0..120).</summary>
        public static int DecodeScaleFactor(AacBitReader br) => Sf.Entries[Walk(br, Sf)][2];

        /// <summary>Decodes one tuple (4 values for books 1-4, 2 for 5-11) into out[0..], already signed and escape-expanded.</summary>
        public static void DecodeSpectral(AacBitReader br, int cb, int[] o)
        {
            var t = Books[cb - 1]; var e = t.Entries[Walk(br, t)];
            var n = cb < 5 ? 4 : 2;
            for (var i = 0; i < n; i++) o[i] = e[2 + i];
            if (Unsigned[cb - 1]) for (var i = 0; i < n; i++) if (o[i] != 0 && br.ReadBool()) o[i] = -o[i];
            if (cb == 11) for (var i = 0; i < 2; i++) if (Math.Abs(o[i]) == 16) o[i] = Escape(br, o[i]);
        }

        /// <summary>
        /// Decodes one tuple from a bit-per-byte buffer (bits[pos .. pos+len)) without throwing: false when the codeword is longer than the bits left or invalid.
        /// This is the form the DRM Huffman codeword reordering needs (a codeword may not fit in the segment it is tried on). Same code layout as <see cref="DecodeSpectral"/>;
        /// escape sequences follow faad2's huffman_spectral_data_2 (at most 11 prefix ones). <paramref name="used"/> is the number of bits consumed.
        /// </summary>
        public static bool TryDecodeSpectral(byte[] bits, int pos, int len, int cb, int[] o, out int used, out bool partial)
        {
            used = 0; partial = false; var t = Books[cb - 1]; var node = 0; var n = 0; int leaf;
            for (; ; )
            {
                if (n >= len) return false;
                var c = t.Child[node * 2 + bits[pos + n]]; n++;
                if (c < 0) { leaf = -c - 1; break; }
                if (c == 0 || n > 32) return false;
                node = c;
            }
            var e = t.Entries[leaf]; var cnt = cb < 5 ? 4 : 2; partial = true;       // from here on a failure leaves the values decoded so far in o (as faad2 does)
            for (var i = 0; i < cnt; i++) o[i] = e[2 + i];
            if (Unsigned[cb - 1]) for (var i = 0; i < cnt; i++) if (o[i] != 0) { if (n >= len) return false; if (bits[pos + n++] != 0) o[i] = -o[i]; }
            if (cb == 11)
                for (var k = 0; k < 2; k++)
                {
                    if (Math.Abs(o[k]) != 16) continue;
                    var neg = o[k] < 0; var i = 4;
                    for (; i < 16; i++) { if (n >= len) return false; if (bits[pos + n++] == 0) break; }
                    if (i >= 16 || n + i > len) return false;
                    var off = 0; for (var b = 0; b < i; b++) off = off << 1 | bits[pos + n++];
                    var j = off + (1 << i); o[k] = neg ? -j : j;
                }
            used = n; partial = false; return true;
        }

        private static int Escape(AacBitReader br, int s)
        {
            var i = 4; while (br.ReadBool()) { i++; if (i > 16) throw new AacException("bad escape"); }
            var j = br.Read(i) | (1 << i); return s < 0 ? -j : j;
        }
    }
}
