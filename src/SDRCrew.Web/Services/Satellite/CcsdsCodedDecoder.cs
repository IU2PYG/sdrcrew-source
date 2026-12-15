using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Frames of a link protected by LDPC or turbo codes: the sync marker is found on the soft symbols, the codeword after it is derandomized and decoded. The frame
    /// layouts follow SatDump's <c>ccsds_ldpc_decoder</c> and <c>ccsds_turbo_decoder</c>; some LDPC links carry their own CCSDS frames inside the decoded bits.
    /// </summary>
    public sealed class CcsdsCodedDecoder
    {
        public CcsdsLink Link { get; }
        private readonly CcsdsLdpc? _ldpc; private readonly CcsdsTurbo? _turbo;
        public byte[] Marker { get; }
        private readonly float[] _marker; private readonly float[] _pn;
        /// <summary>Symbols of one frame on the air, marker included.</summary>
        public int AirSymbols => _marker.Length + CodewordBits;
        private int CodewordBits => _turbo?.CodewordBits ?? _ldpc!.Transmitted;

        public CcsdsCodedDecoder(CcsdsLink link)
        {
            Link = link;
            if (link.Coding == "turbo")
            {
                _turbo = new CcsdsTurbo(link.CodeRate, link.CodeBlock);
                Marker = Convert.FromHexString(link.CodeRate switch
                {
                    "1/2" => "034776C7272895B0", "1/3" => "25D5C0CE8990F6C9461BF79C",
                    "1/4" => "034776C7272895B0FCB88938D8D76A4F", _ => "25D5C0CE8990F6C9461BF79CDA2A3F31766F0936B9E40863",
                });
            }
            else
            {
                _ldpc = new CcsdsLdpc(link.CodeRate, link.CodeBlock);
                Marker = Convert.FromHexString(link.CodeRate == "7/8" ? "1ACFFC1D" : "034776C7272895B0");
            }
            _marker = Marker.SelectMany(b => Enumerable.Range(0, 8).Select(i => ((b >> (7 - i)) & 1) != 0 ? 1f : -1f)).ToArray();
            var pn = new byte[(CodewordBits + 7) / 8]; Ccsds.Randomize(pn);
            _pn = Enumerable.Range(0, CodewordBits).Select(i => ((pn[i >> 3] >> (7 - (i & 7))) & 1) != 0 ? -1f : 1f).ToArray();
        }

        /// <summary>Case bits: 0 = the two rails swapped, 1 = the second rail inverted, 2 = pairing one symbol later, 3 = second rail one symbol late (offset QPSK).</summary>
        private float[] Arrange(float[] soft, int c)
        {
            if (!Link.Quadrature) return soft;
            bool swap = (c & 1) != 0, flip = (c & 2) != 0; var start = (c >> 2) & 1; var late = (c >> 3) & 1;
            var n = (soft.Length - start) / 2 * 2; var v = new float[Math.Max(0, n - 2 * late)];
            for (var i = 0; i + 1 < v.Length; i += 2)
            {
                float a = soft[start + i], b = soft[start + i + 1 + 2 * late];
                if (swap) (a, b) = (b, a);
                v[i] = a; v[i + 1] = flip ? -b : b;
            }
            return v;
        }

        private IEnumerable<int> Cases() => Enumerable.Range(0, !Link.Quadrature ? 1 : Link.Demod == "oqpsk" ? 16 : 8);

        /// <summary>Correlation of the marker at <paramref name="at"/>, -1 to 1.</summary>
        private float Correlation(float[] v, int at)
        {
            float sum = 0, abs = 1e-9f;
            for (var i = 0; i < _marker.Length; i++) { sum += v[at + i] * _marker[i]; abs += Math.Abs(v[at + i]); }
            return sum / abs;
        }

        /// <summary>Best marker position in [from, to), keeping <paramref name="expected"/> unless another is clearly better.</summary>
        private (int At, float Score) Find(float[] v, int from, int to, int expected)
        {
            var best = -1; var score = 0f;
            for (var p = Math.Max(0, from); p < to && p + _marker.Length <= v.Length; p++) { var s = Correlation(v, p); if (Math.Abs(s) > Math.Abs(score)) { score = s; best = p; } }
            if (expected >= 0 && expected + _marker.Length <= v.Length) { var s = Correlation(v, expected); if (Math.Abs(s) >= 0.85f * Math.Abs(score)) return (expected, s); }
            return (best, score);
        }

        private (byte[] Payload, bool Ok) DecodeAt(float[] v, int at, float sign)
        {
            var word = new float[CodewordBits]; var s = sign < 0 ? -1f : 1f;
            for (var i = 0; i < word.Length; i++) word[i] = v[at + _marker.Length + i] * s * (Link.Derandomize ? _pn[i] : 1);
            if (_turbo != null)
            {
                var bits = _turbo.Decode(word, Math.Max(Link.Iterations, 8));
                var bytes = Pack(bits, Link.CodeBlock);
                var ok = Crc(bytes.AsSpan(0, bytes.Length - 2)) == (bytes[^2] << 8 | bytes[^1]);
                return (bytes, ok);
            }
            var decoded = _ldpc!.Decode(word, Math.Max(Link.Iterations, 25), out var good);
            return (decoded, good);
        }

        private static byte[] Pack(byte[] bits, int bytes)
        {
            var o = new byte[bytes];
            for (var i = 0; i < bytes * 8 && i < bits.Length; i++) o[i >> 3] |= (byte)(bits[i] << (7 - (i & 7)));
            return o;
        }

        /// <summary>CRC-16 of the CCSDS frame error control field (polynomial 0x1021, start 0xFFFF).</summary>
        public static int Crc(ReadOnlySpan<byte> data)
        {
            var c = 0xFFFF;
            foreach (var b in data) { c ^= b << 8; for (var i = 0; i < 8; i++) c = ((c & 0x8000) != 0 ? (c << 1) ^ 0x1021 : c << 1) & 0xFFFF; }
            return c;
        }

        /// <summary>Which arrangement of the symbols decodes, or -1. The demodulator may still be locking at the start: the middle and the end are tried too.</summary>
        public int Probe(float[] soft)
        {
            var span = 6 * AirSymbols * (Link.Quadrature ? 1 : 1) + 64;
            foreach (var from in new[] { 0, Math.Max(0, soft.Length / 2 - span / 2) & ~3, Math.Max(0, soft.Length - span) & ~3 })
            {
                var part = soft.AsSpan(from, Math.Min(span, soft.Length - from)).ToArray();
                var c = ProbePart(part); if (c >= 0) return c;
            }
            return -1;
        }

        private int ProbePart(float[] soft)
        {
            var ranked = new List<(int Case, float Score)>();
            foreach (var c in Cases())
            {
                var v = Arrange(soft, c); if (v.Length < 2 * AirSymbols) continue;
                var (at, score) = Find(v, 0, AirSymbols, -1); if (at < 0) continue;
                var next = at + AirSymbols + _marker.Length <= v.Length ? Math.Abs(Correlation(v, at + AirSymbols)) : 0;
                ranked.Add((c, Math.Abs(score) + next));
            }
            foreach (var (c, _) in ranked.OrderByDescending(r => r.Score).Take(3))
            {
                var v = Arrange(soft, c); var (at, score) = Find(v, 0, AirSymbols, -1);
                for (var k = 0; k < 4 && at >= 0 && at + AirSymbols <= v.Length; k++, at += AirSymbols)
                    if (DecodeAt(v, at, k == 0 ? score : Correlation(v, at)).Ok) return c;
            }
            return -1;
        }

        public List<CcsdsFrameDecoder.Frame> Decode(float[] soft, int c)
        {
            var v = Arrange(soft, c); var o = new List<CcsdsFrameDecoder.Frame>(); var L = AirSymbols;
            var inner = Link.InternalBits > 0 ? new List<byte>() : null;
            var expected = -1;
            for (var p = 0; p + L <= v.Length;)
            {
                var (at, score) = Find(v, p - 4, p + L, expected);
                if (at < 0 || at + L > v.Length) break;
                var (payload, ok) = DecodeAt(v, at, score);
                if (inner != null) inner.AddRange(payload.Take(_ldpc!.DataBits));
                else if (ok)
                {
                    if (_turbo != null) o.Add(new CcsdsFrameDecoder.Frame(new byte[] { 0x1A, 0xCF, 0xFC, 0x1D }.Concat(payload).ToArray(), true, 0));
                    else o.Add(new CcsdsFrameDecoder.Frame(Marker.Concat(Pack(payload, _ldpc!.Transmitted / 8)).ToArray(), true, 0));
                }
                p = at + L; expected = ok ? p : -1;
            }
            if (inner != null)
                foreach (var cadu in CcsdsFrameDecoder.Deframe(inner.ToArray(), Link.InternalBits, Link.InternalAsm)) o.Add(new CcsdsFrameDecoder.Frame(cadu, true, 0));
            return o;
        }
    }
}
