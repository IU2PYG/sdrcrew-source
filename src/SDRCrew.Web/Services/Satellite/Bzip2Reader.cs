using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// A small bzip2 decompressor (the format used by the MetOp-SG administrative messages), written from the published format description: block header,
    /// Huffman groups with selectors, move-to-front and zero-run coding, then the inverse Burrows-Wheeler transform and the final run-length step.
    /// The checksums are not verified; a damaged stream gives an exception or wrong bytes.
    /// </summary>
    public static class Bzip2Reader
    {
        private sealed class Bits
        {
            private readonly byte[] _d; private int _pos; private int _bit;
            public Bits(byte[] d, int start) { _d = d; _pos = start; }
            public int One()
            {
                if (_pos >= _d.Length) throw new InvalidDataException("bzip2: unexpected end of data");
                var v = (_d[_pos] >> (7 - _bit)) & 1; if (++_bit == 8) { _bit = 0; _pos++; }
                return v;
            }
            public int Pos => _bit == 0 ? _pos : _pos + 1;
            public int Read(int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | One(); return v; }
        }

        /// <summary>Decompresses the file, which may hold several bzip2 streams one after the other (parallel compressors write it that way).</summary>
        public static byte[] Decompress(byte[] data, int start = 0)
        {
            var pos = start; var all = new MemoryStream();
            do { var part = DecompressOne(data, pos, out pos); all.Write(part, 0, part.Length); }
            while (pos + 4 <= data.Length && data[pos] == (byte)'B' && data[pos + 1] == (byte)'Z' && data[pos + 2] == (byte)'h');
            return all.ToArray();
        }

        private static byte[] DecompressOne(byte[] data, int start, out int end)
        {
            var br = new Bits(data, start);
            if (br.Read(8) != 'B' || br.Read(8) != 'Z' || br.Read(8) != 'h') throw new InvalidDataException("bzip2: wrong signature");
            var level = br.Read(8) - '0'; if (level < 1 || level > 9) throw new InvalidDataException("bzip2: wrong block size");
            var maxBlock = level * 100000; var output = new MemoryStream();
            while (true)
            {
                var magic = ((long)br.Read(24) << 24) | (uint)br.Read(24);
                if (magic == 0x177245385090L) { br.Read(32); break; }       // end of stream (and its CRC)
                if (magic != 0x314159265359L) throw new InvalidDataException("bzip2: wrong block header");
                br.Read(32);                                               // block CRC
                if (br.One() != 0) throw new InvalidDataException("bzip2: randomised blocks are not supported");
                var origPtr = br.Read(24);
                // symbols in use
                var used = br.Read(16); var seq = new List<byte>();
                for (var i = 0; i < 16; i++) if ((used & (0x8000 >> i)) != 0) { var m = br.Read(16); for (var j = 0; j < 16; j++) if ((m & (0x8000 >> j)) != 0) seq.Add((byte)(i * 16 + j)); }
                if (seq.Count == 0) throw new InvalidDataException("bzip2: no symbols");
                var alpha = seq.Count + 2;
                var groups = br.Read(3); var nSel = br.Read(15); if (groups < 2 || groups > 6 || nSel < 1) throw new InvalidDataException("bzip2: wrong tables");
                var mtfSel = new List<int>(); for (var i = 0; i < groups; i++) mtfSel.Add(i);
                var selectors = new int[nSel];
                for (var i = 0; i < nSel; i++)
                {
                    var j = 0; while (br.One() == 1) { j++; if (j >= groups) throw new InvalidDataException("bzip2: wrong selector"); }
                    var v = mtfSel[j]; mtfSel.RemoveAt(j); mtfSel.Insert(0, v); selectors[i] = v;
                }
                var lens = new int[groups][];
                for (var t = 0; t < groups; t++)
                {
                    lens[t] = new int[alpha]; var cur = br.Read(5);
                    for (var s = 0; s < alpha; s++)
                    {
                        while (true)
                        {
                            if (cur < 1 || cur > 20) throw new InvalidDataException("bzip2: wrong code length");
                            if (br.One() == 0) break;
                            cur += br.One() == 0 ? 1 : -1;
                        }
                        lens[t][s] = cur;
                    }
                }
                // canonical Huffman decoding tables
                var limit = new int[groups][]; var bas = new int[groups][]; var perm = new int[groups][]; var minLen = new int[groups];
                for (var t = 0; t < groups; t++)
                {
                    int mn = 32, mx = 0; foreach (var l in lens[t]) { mn = Math.Min(mn, l); mx = Math.Max(mx, l); }
                    minLen[t] = mn; perm[t] = new int[alpha]; var pp = 0;
                    for (var l = mn; l <= mx; l++) for (var s = 0; s < alpha; s++) if (lens[t][s] == l) perm[t][pp++] = s;
                    limit[t] = new int[23]; bas[t] = new int[23]; var count = new int[23]; foreach (var l in lens[t]) count[l]++;
                    var code = 0; var idx = 0;
                    for (var l = mn; l <= mx; l++) { bas[t][l] = idx - code; code += count[l]; idx += count[l]; limit[t][l] = code - 1; code <<= 1; }
                    for (var l = mx + 1; l < 23; l++) limit[t][l] = int.MaxValue;
                }
                // symbols: run lengths of zero (RUNA/RUNB), move-to-front, end of block
                var tt = new int[maxBlock]; var n = 0; var mtf = new byte[256]; for (var i = 0; i < seq.Count; i++) mtf[i] = seq[i];
                var counts = new int[256]; var eob = alpha - 1; var runLen = 0; var runBit = 1; var groupPos = 0; var selIdx = 0; var tbl = 0;
                while (true)
                {
                    if (groupPos == 0) { if (selIdx >= nSel) throw new InvalidDataException("bzip2: out of selectors"); tbl = selectors[selIdx++]; groupPos = 50; }
                    groupPos--;
                    var len = minLen[tbl]; var code2 = br.Read(len);
                    while (len < 23 && code2 > limit[tbl][len]) { code2 = (code2 << 1) | br.One(); len++; }
                    if (len >= 23) throw new InvalidDataException("bzip2: wrong code");
                    var sym = perm[tbl][code2 + bas[tbl][len]];
                    if (sym <= 1)
                    {
                        runLen += runBit << sym; runBit <<= 1; continue;          // RUNA = 1, RUNB = 2
                    }
                    if (runLen > 0)
                    {
                        var b = mtf[0]; if (n + runLen > maxBlock) throw new InvalidDataException("bzip2: block too large");
                        counts[b] += runLen; while (runLen-- > 0) tt[n++] = b; runLen = 0; runBit = 1;
                    }
                    if (sym == eob) break;
                    var pos = sym - 1; var v = mtf[pos]; Array.Copy(mtf, 0, mtf, 1, pos); mtf[0] = v;
                    if (n >= maxBlock) throw new InvalidDataException("bzip2: block too large");
                    counts[v]++; tt[n++] = v;
                }
                if (origPtr >= n && n > 0) throw new InvalidDataException("bzip2: wrong start pointer");
                // inverse Burrows-Wheeler transform
                var cum = new int[256]; var sum = 0; for (var i = 0; i < 256; i++) { cum[i] = sum; sum += counts[i]; }
                for (var i = 0; i < n; i++) { var b = tt[i] & 0xFF; tt[cum[b]++] |= i << 8; }
                var tPos = n == 0 ? 0 : tt[origPtr] >> 8; var run = 0; var last = -1;
                for (var i = 0; i < n; i++)
                {
                    var e = tt[tPos]; var b = e & 0xFF; tPos = e >> 8;
                    if (run == 4) { for (var k = 0; k < b; k++) output.WriteByte((byte)last); run = 0; last = -1; continue; }
                    if (b == last) run++; else { run = 1; last = b; }
                    output.WriteByte((byte)b);
                }
                // the final run-length byte of a block stays in "run"; each block starts afresh
            }
            end = br.Pos;
            return output.ToArray();
        }
    }
}
