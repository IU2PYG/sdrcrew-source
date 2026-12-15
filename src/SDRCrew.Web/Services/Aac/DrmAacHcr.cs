using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Aac
{
    /// <summary>
    /// Huffman codeword reordering (HCR, ISO/IEC 14496-3 Amd. 1, 8.5.3.3) of the spectral data of an error resilient AAC channel, with the virtual codebooks 16..31 (VCB11).
    /// The algorithm - pre-sorting of the codewords, priority codewords (PCW) placed at the start of fixed width segments, the other codewords filled in set by set with the
    /// reading direction alternating - is a port of <c>reordered_spectral_data()</c> of FAAD2 (libfaad/hcr.c, Copyright (c) 2003-2005 M. Bakker, Nero AG, GPL-2.0-or-later);
    /// the 64-bit word juggling of the original is replaced by plain bit arrays, which makes the same decisions for every valid frame.
    /// </summary>
    internal static class DrmAacHcr
    {
        // pre-sort order with VCB11: escape codebook, the 16 virtual codebooks, then the pair / quad books (8.5.3.3.1)
        private static readonly int[] PreSort = { 11, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17, 16, 9, 7, 5, 3, 1 };
        // longest codeword of every (virtual) codebook (8.5.3.3.2)
        private static readonly int[] MaxCwLen = { 0, 11, 9, 20, 16, 13, 11, 14, 12, 17, 14, 49, 0, 0, 0, 0, 14, 17, 21, 21, 25, 25, 29, 29, 29, 29, 33, 33, 33, 37, 37, 41 };
        // largest absolute value of the virtual codebooks 16..31
        private static readonly int[] Lav = { 16, 31, 47, 63, 95, 127, 159, 191, 223, 255, 319, 383, 511, 767, 1023, 2047 };

        private sealed class Seg { public byte[] B = Array.Empty<byte>(); public int Len; }                       // the bits still to be read, in reading order
        private sealed class Cw { public int Cb, Q; public bool Decoded; public byte[]? Pending; }

        private static bool IsGoodCb(int thisCb, int secCb)
        {
            if (!((secCb > 0 && secCb <= 11) || (secCb >= 16 && secCb <= 31))) return false;
            if (thisCb < 11) return secCb == thisCb || secCb == thisCb + 1;
            return secCb == thisCb;
        }

        /// <summary>
        /// Reads <paramref name="spLen"/> bits of reordered spectral data from <paramref name="br"/> and stores the quantised values into <paramref name="q"/>, which is laid out
        /// window after window (<paramref name="wl"/> values per window) like the integer spectrum of <see cref="AacDecoder"/>.
        /// </summary>
        public static void Decode(AacBitReader br, AacDecoder.Ics ics, int spLen, int longest, int[] q, int wl)
        {
            if (spLen == 0) return;                                                   // no data (silence)
            if (longest == 0 || spLen < longest) throw new AacException("HCR: bad lengths");
            var groupOff = new int[ics.NumGroups]; for (var g = 1; g < ics.NumGroups; g++) groupOff[g] = groupOff[g - 1] + ics.GroupLen[g - 1] * wl;
            var segs = new List<Seg>(); var cws = new List<Cw>(); var pcwsDone = false; var bitsRead = 0; var buf = new int[4];

            // step 1: the priority codewords (one per segment) are decoded straight away, every other codeword is only recorded
            foreach (var thisCb in PreSort)
                for (var sfb = 0; sfb < ics.MaxSfb; sfb++)
                {
                    var start = ics.Swb[sfb]; var width = ics.Swb[sfb + 1] - start;
                    for (var wIdx = 0; 4 * wIdx < width; wIdx++)
                        for (var g = 0; g < ics.NumGroups; g++)
                        {
                            var secCb = ics.Cb[g * ics.MaxSfb + sfb];
                            if (!IsGoodCb(thisCb, secCb)) continue;
                            var inc = secCb < 5 ? 4 : 2; var glen = ics.GroupLen[g]; var sectSize = width * glen; var perStep = 4 * glen / inc; var segWidth = Math.Min(MaxCwLen[secCb], longest);
                            for (var c = 0; c < perStep && c + wIdx * perStep < sectSize; c++)
                            {
                                var local = inc * (c + wIdx * perStep);
                                var qi = groupOff[g] + local / width * wl + start + local % width;       // window of the group and line of that window
                                if (!pcwsDone)
                                {
                                    if (bitsRead + segWidth <= spLen)
                                    {
                                        var s = new Seg { B = new byte[segWidth], Len = segWidth };
                                        for (var i = 0; i < segWidth; i++) s.B[i] = (byte)br.ReadBit();
                                        bitsRead += segWidth;
                                        var off = 0;
                                        if (DrmAacHcr.TryDecode(secCb, s.B, 0, s.Len, buf, out var used, out var partial)) { Store(q, qi, secCb, buf); off = used; } else { if (partial) Store(q, qi, secCb, buf); off = s.Len; }
                                        var rest = new byte[s.Len - off]; Array.Copy(s.B, off, rest, 0, rest.Length); Array.Reverse(rest);     // keep what is left, to be read backwards
                                        segs.Add(new Seg { B = rest, Len = rest.Length });
                                    }
                                    else
                                    {
                                        // what is left after the last full segment belongs to that segment (it is read first when going backwards)
                                        if (bitsRead < spLen && segs.Count > 0)
                                        {
                                            var extra = spLen - bitsRead; var a = new byte[extra]; for (var i = 0; i < extra; i++) a[extra - 1 - i] = (byte)br.ReadBit();
                                            var last = segs[^1]; var nb = new byte[extra + last.Len]; Array.Copy(a, nb, extra); Array.Copy(last.B, 0, nb, extra, last.Len); last.B = nb; last.Len = nb.Length;
                                        }
                                        bitsRead = spLen; pcwsDone = true;
                                        cws.Add(new Cw { Cb = secCb, Q = qi });
                                    }
                                }
                                else cws.Add(new Cw { Cb = secCb, Q = qi });
                            }
                        }
                }
            var nSeg = segs.Count; if (nSeg == 0) throw new AacException("HCR: no segment");
            var total = nSeg + cws.Count; var sets = total / nSeg;

            // step 2: the remaining codewords, set after set; a codeword that does not fit the segment it is tried on keeps the bits it has seen and moves on to the next segment
            for (var set = 1; set <= sets; set++)
            {
                for (var trial = 0; trial < nSeg; trial++)
                    for (var cwBase = 0; cwBase < nSeg; cwBase++)
                    {
                        var si = (trial + cwBase) % nSeg; var ci = cwBase + set * nSeg - nSeg;
                        if (ci >= cws.Count) break;
                        var cw = cws[ci]; var seg = segs[si];
                        if (cw.Decoded || seg.Len == 0) continue;
                        byte[] comb; var pl = cw.Pending?.Length ?? 0;
                        if (pl == 0) comb = seg.B; else { comb = new byte[pl + seg.Len]; Array.Copy(cw.Pending!, comb, pl); Array.Copy(seg.B, 0, comb, pl, seg.Len); }
                        var clen = pl + seg.Len;
                        if (TryDecode(cw.Cb, comb, 0, clen, buf, out var used, out var partial))
                        {
                            Store(q, cw.Q, cw.Cb, buf); cw.Decoded = true; cw.Pending = null;
                            var rest = new byte[clen - used]; Array.Copy(comb, used, rest, 0, rest.Length); seg.B = rest; seg.Len = rest.Length;
                        }
                        else { if (partial) Store(q, cw.Q, cw.Cb, buf); var keep = new byte[clen]; Array.Copy(comb, keep, clen); cw.Pending = keep; seg.B = Array.Empty<byte>(); seg.Len = 0; }
                    }
                foreach (var s in segs) Array.Reverse(s.B, 0, s.Len);                  // the next set reads the other way round
            }
        }

        private static bool TryDecode(int cb, byte[] bits, int pos, int len, int[] o, out int used, out bool partial)
        {
            var book = cb >= 16 ? 11 : cb;
            if (!AacHuffman.TryDecodeSpectral(bits, pos, len, book, o, out used, out partial)) return false;
            if (cb >= 16) { var max = Lav[cb - 16]; if (Math.Abs(o[0]) > max || Math.Abs(o[1]) > max) { o[0] = 0; o[1] = 0; } }       // VCB11: an out-of-range escape value is a transmission error
            return true;
        }

        private static void Store(int[] q, int qi, int cb, int[] v)
        {
            var n = cb < 5 ? 4 : 2; for (var i = 0; i < n; i++) q[qi + i] = v[i];
        }
    }
}
