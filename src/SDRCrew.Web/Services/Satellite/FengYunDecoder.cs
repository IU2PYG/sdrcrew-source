using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// FengYun-3 AHRPT / DPT / MPT (and Yunhai): the in-phase and the quadrature rail each carry their own convolutional code (rate 3/4, MPT 1/2); the two
    /// decoded streams are combined differentially and then hold ordinary CCSDS frames. Follows SatDump's <c>fengyun_ahrpt_decoder</c> and
    /// <c>fengyun_mpt_decoder</c> (GPL-3).
    /// </summary>
    public sealed class FengYunDecoder
    {
        public CcsdsLink Link { get; }
        private readonly bool _mpt;
        private readonly Ccsds.ReedSolomon _rs = new(false);
        public FengYunDecoder(CcsdsLink link) { Link = link; _mpt = link.Coding == "fy3mpt"; }

        /// <summary>Case bits: 0 = rails exchanged, 1 = first rail inverted, 2 = second rail inverted, 3 = second bit of each code pair inverted, 4-5 = start in the puncture pattern.</summary>
        public IEnumerable<int> Cases()
        {
            for (var start = 0; start < (_mpt ? 2 : 4); start++) for (var v = 0; v < 16; v++) yield return start << 4 | v;
        }

        /// <summary>The decoded bits of one rail.</summary>
        private byte[] Rail(float[] soft, int rail, bool invert, int c)
        {
            var n = soft.Length / 2; var start = c >> 4; var flipSecond = (c & 8) != 0;
            var x = new float[n]; var sign = invert ? -1f : 1f;
            for (var i = 0; i < n; i++) x[i] = soft[2 * i + rail] * sign;
            float[] coded;
            if (_mpt)
            {
                coded = new float[Math.Max(0, (n - start) / 2 * 2)];
                Array.Copy(x, start, coded, 0, coded.Length);
            }
            else
            {
                // rate 3/4: every four values are a b c d and stand for a b . c d . (a dot = not sent)
                var blocks = Math.Max(0, (n - start) / 4); coded = new float[blocks * 6];
                for (var k = 0; k < blocks; k++)
                {
                    var i = start + 4 * k; var o = 6 * k;
                    coded[o] = x[i]; coded[o + 1] = x[i + 1]; coded[o + 3] = x[i + 2]; coded[o + 4] = x[i + 3];
                }
                // FengYun sends the 171 output first and the 133 second, the other way round from CCSDS (MPT sends them the CCSDS way)
                for (var i = 0; i + 1 < coded.Length; i += 2) (coded[i], coded[i + 1]) = (coded[i + 1], coded[i]);
            }
            if (flipSecond) for (var i = 1; i < coded.Length; i += 2) coded[i] = -coded[i];
            return Ccsds.Conv.Decode(coded);
        }

        public List<CcsdsFrameDecoder.Frame> Decode(float[] soft, int c)
        {
            var swap = (c & 1) != 0;
            byte[] first = Array.Empty<byte>(), second = Array.Empty<byte>();
            System.Threading.Tasks.Parallel.Invoke(() => first = Rail(soft, swap ? 1 : 0, (c & 2) != 0, c), () => second = Rail(soft, swap ? 0 : 1, (c & 4) != 0, c));
            var n = Math.Min(first.Length, second.Length); var bits = new byte[Math.Max(0, n - 1) * 2];
            for (var k = 1; k < n; k++)
            {
                int x1 = second[k - 1] << 1, y1 = first[k - 1], x = second[k] << 1, y = first[k];
                var v = ((x >> 1) ^ y) == 1 ? ((y1 ^ y) << 1) + ((x1 ^ x) >> 1) : (x1 ^ x) + (y1 ^ y);
                bits[2 * (k - 1)] = (byte)(v >> 1); bits[2 * (k - 1) + 1] = (byte)(v & 1);
            }
            var o = new List<CcsdsFrameDecoder.Frame>();
            foreach (var cadu in CcsdsFrameDecoder.Deframe(bits, 8192, Ccsds.Asm))
            {
                Ccsds.Randomize(cadu.AsSpan(4));
                var valid = _rs.DecodeShortened(cadu.AsSpan(4), 4, 0, true, out var errors);
                o.Add(new CcsdsFrameDecoder.Frame(cadu, valid, errors));
            }
            return o;
        }

        /// <summary>The arrangement that gives frames passing the Reed-Solomon check, or -1.</summary>
        public int Probe(float[] soft)
        {
            const int Length = 1 << 16;
            foreach (var from in new[] { 0, Math.Max(0, soft.Length / 2 - Length / 2) & ~3, Math.Max(0, soft.Length - Length) & ~3 })
            {
                var part = soft.AsSpan(from, Math.Min(Length, soft.Length - from)).ToArray();
                foreach (var c in Cases())
                {
                    var good = 0; foreach (var f in Decode(part, c)) if (f.Valid) good++;
                    if (good >= 2) return c;
                }
            }
            return -1;
        }
    }
}
