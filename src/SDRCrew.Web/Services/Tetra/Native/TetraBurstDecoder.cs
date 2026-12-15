using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Tetra.Native
{
    public enum TetraBurstKind { Sync, NormalFull, NormalHalf }

    /// <summary>One 510-bit downlink burst cut into its fields (continuous downlink, EN 300 392-2 clause 9.4.4.2): the bits are still scrambled.</summary>
    public sealed record TetraBurst(long BitIndex, TetraBurstKind Kind, byte[] Aach, byte[] Block1, byte[] Block2, long SlotNumber, int TrainingErrors);

    /// <summary>
    /// Burst synchronisation: finds the synchronisation training sequence (eq. 9.11) in the demodulated bit stream, then follows the 510-bit slot grid and
    /// classifies every burst by its training sequence (sync y, normal 1 = full burst, normal 2 = two half bursts; clause 9.4.4.3). Works on a stream: feed bits as they come.
    /// </summary>
    public sealed class TetraBurstDecoder
    {
        public const int BurstBits = 510;
        private static readonly byte[] Y = Bits("11000001100111001110100111000001100111");
        private static readonly byte[] N1 = Bits("1101000011101001110100");     // normal training sequence 1 (9.4), n1..n22
        private static readonly byte[] P2 = Bits("0111101001000011011110");     // normal training sequence 2 (9.5), p1..p22
        private static byte[] Bits(string s) { var r = new byte[s.Length]; for (var i = 0; i < r.Length; i++) r[i] = (byte)(s[i] - '0'); return r; }

        private readonly List<byte> _buf = new();
        private long _base;                     // absolute bit index of _buf[0]
        private long _next = -1;                // absolute index of the start of the next burst when locked
        private int _bad;
        private long _slot;

        public bool Locked => _next >= 0;
        public long BurstsSeen { get; private set; }
        public event Action<TetraBurst>? Burst;

        private static int Errors(IReadOnlyList<byte> b, int at, byte[] pat) { var e = 0; for (var i = 0; i < pat.Length; i++) if (b[at + i] != pat[i]) e++; return e; }

        public void Feed(ReadOnlySpan<byte> bits)
        {
            foreach (var b in bits) _buf.Add(b);
            while (true)
            {
                if (_next < 0)
                {
                    // search for the sync training sequence: bursts need 214 bits before it and 296 after
                    var found = false;
                    for (var i = 214; i + 296 <= _buf.Count; i++)
                    {
                        if (Errors(_buf, i, Y) <= 3) { _next = _base + i - 214; _slot = 0; found = true; break; }
                        if (i > _buf.Count - 297) break;
                    }
                    if (!found)
                    {
                        // keep only what a future hit could still need
                        var drop = Math.Max(0, _buf.Count - (214 + 38 + 296));
                        if (drop > 0) { _buf.RemoveRange(0, drop); _base += drop; }
                        return;
                    }
                }
                var off = (int)(_next - _base);
                if (off < 0) { _next = -1; continue; }
                if (off + BurstBits > _buf.Count)
                {
                    if (off > 4096) { _buf.RemoveRange(0, off); _base += off; }
                    return;
                }
                Emit(off);
                _next += BurstBits; _slot++;
                var cut = (int)(_next - _base) - 600; if (cut > 4096) { _buf.RemoveRange(0, cut); _base += cut; }
            }
        }

        private void Emit(int o)
        {
            var ey = Errors(_buf, o + 214, Y); var e1 = Errors(_buf, o + 244, N1); var e2 = Errors(_buf, o + 244, P2);
            TetraBurstKind kind; int err;
            if (ey <= 4 && ey <= e1 && ey <= e2) { kind = TetraBurstKind.Sync; err = ey; }
            else if (e1 <= 5 && e1 < e2) { kind = TetraBurstKind.NormalFull; err = e1; }
            else if (e2 <= 5) { kind = TetraBurstKind.NormalHalf; err = e2; }
            else
            {
                if (++_bad >= 8) { _next = -1 - 0; _bad = 0; }     // lost the grid: look for the sync sequence again
                _next = _next < 0 ? -1 : _next;
                if (_next < 0) { _buf.RemoveRange(0, Math.Min(_buf.Count, o + BurstBits)); _base += o + BurstBits; _next = -1; }
                return;
            }
            _bad = 0; BurstsSeen++;
            byte[] Cut(int from, int n) { var r = new byte[n]; for (var i = 0; i < n; i++) r[i] = _buf[o + from + i]; return r; }
            byte[] aach;
            byte[] b1, b2;
            if (kind == TetraBurstKind.Sync)
            {
                // continuous synchronisation downlink burst (table 9.9): sb 95-214, y 215-252, bb 253-282, block 2 283-498
                aach = Cut(252, 30); b1 = Cut(94, 120); b2 = Cut(282, 216);
            }
            else
            {
                // normal continuous downlink burst (table 9.7): block 1 15-230, bb(1..14) 231-244, training 245-266, bb(15..30) 267-282, block 2 283-498
                var a = new byte[30]; Array.Copy(Cut(230, 14), 0, a, 0, 14); Array.Copy(Cut(266, 16), 0, a, 14, 16);
                aach = a; b1 = Cut(14, 216); b2 = Cut(282, 216);
            }
            Burst?.Invoke(new TetraBurst(_base + o, kind, aach, b1, b2, _slot, err));
        }
    }
}
