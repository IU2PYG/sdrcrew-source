using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// MDC-1200 (Motorola Data Communications, "Stat-Alert", unit ID on push-to-talk) on the audio of an NBFM receiver: 1200 bit/s FFSK
    /// (1200 / 1800 Hz). The framing was worked out from real recordings and checked with the packet CRC: the 40-bit synchronisation word 07 09 2A 44 6F
    /// is sent as the difference of consecutive bits (so the data are the running sum of the tone bits), followed by 112 bits that are
    /// de-interleaved (14 rows x 8 columns, written by rows and read by columns) and decoded with a rate 1/2, constraint length 7
    /// convolutional code (outputs: the bit itself and the parity of taps 0, 2, 5, 6) into 7 bytes sent least significant bit first:
    /// op, argument, unit ID (2 bytes), CRC-16 (reflected 0x8408, start 0, inverted; 2 bytes) and a status byte.
    /// Only the 7-byte packets are read; the 14-byte extended packets are not.
    /// </summary>
    public sealed class MdcDecoder : IStreamDecoder
    {
        public event Action<string>? Text;
        public event Action<string>? Info;
        public Action<string>? Trace;
        public void Dispose() { }

        private const int Phases = Ffsk1200Slicer.Phases;
        private readonly Ffsk1200Slicer _slicer = new();

        // the channel-bit image of the sync word: differences of consecutive bits of 07 09 2A 44 6F, bits 1..39
        private static readonly ulong SyncImage = BuildSync(out SyncMask);
        private static ulong SyncMask;
        private static ulong BuildSync(out ulong mask)
        {
            ulong s = 0x07092A446F; ulong img = 0;
            for (var i = 1; i < 40; i++)
            {
                var bi = (s >> (39 - i)) & 1; var bp = (s >> (39 - i + 1)) & 1;
                img = (img << 1) | (bi ^ bp);
            }
            mask = (1UL << 39) - 1; return img;
        }

        private sealed class Machine { public readonly List<byte> Bits = new(); public ulong Reg; public int DataStart = -1; public int Pol; }
        private readonly Machine[] _m = new Machine[Phases * 2];
        private readonly List<(string key, long at)> _recent = new();
        private int _messages; private string _lastInfo = "";

        public MdcDecoder()
        {
            for (var i = 0; i < _m.Length; i++) _m[i] = new Machine { Pol = i % 2 };
            _slicer.OnBit = Bit;
            Status(Loc.T("MDC-1200: in ascolto…", "MDC-1200: listening…"));
        }
        private void Status(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }
        public void Feed(ReadOnlySpan<short> pcm) => _slicer.Feed(pcm);

        private void Bit(int phase, byte bit, long at)
        {
            for (var pol = 0; pol < 2; pol++)
            {
                var m = _m[phase * 2 + pol]; var b = (byte)(bit ^ pol);
                m.Bits.Add(b); m.Reg = (m.Reg << 1) | b;
                var n = m.Bits.Count;
                if (m.DataStart < 0 && n >= 40 && BitOperations.PopCount((m.Reg & SyncMask) ^ SyncImage) <= 3) m.DataStart = n;
                else if (m.DataStart >= 0 && n >= m.DataStart + 112)
                {
                    var c = new int[112]; for (var i = 0; i < 112; i++) c[i] = m.Bits[m.DataStart + i];
                    m.DataStart = -1;
                    Packet(c, at);
                }
                if (n > 3000 && m.DataStart < 0) m.Bits.RemoveRange(0, n - 100);
            }
        }

        // ---- packet decoding ------------------------------------------------------------------------------------------------------------------
        private static readonly int[] Perm = BuildPerm();
        private static int[] BuildPerm() { var p = new int[112]; var k = 0; for (var c = 0; c < 8; c++) for (var r = 0; r < 14; r++) p[k++] = r * 8 + c; return p; }

        private static ushort Crc(byte[] b, int n)
        {
            ushort c = 0;
            for (var i = 0; i < n; i++) { c ^= b[i]; for (var k = 0; k < 8; k++) c = (ushort)((c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1); }
            return (ushort)(c ^ 0xFFFF);
        }

        private static byte[]? DecodeChannel(int[] c)
        {
            // running sum from the last sync bit (1), de-interleave, Viterbi
            var d = new int[112]; var prev = 1;
            for (var i = 0; i < 112; i++) { prev ^= c[i]; d[i] = prev; }
            var coded = new int[112]; for (var i = 0; i < 112; i++) coded[i] = d[Perm[i]];
            var u = Viterbi(coded); if (u == null) return null;
            var bytes = new byte[7]; for (var i = 0; i < 56; i++) if (u[i] != 0) bytes[i / 8] |= (byte)(1 << (i % 8));
            return Crc(bytes, 4) == (ushort)(bytes[4] | bytes[5] << 8) ? bytes : null;
        }

        private static int[]? Viterbi(int[] coded)
        {
            const int S = 64, G1 = 0x65; var n = coded.Length / 2;
            var pm = new int[S]; var nw = new int[S]; var bp = new byte[n, S];
            for (var i = 1; i < S; i++) pm[i] = 1000;
            for (var t = 0; t < n; t++)
            {
                Array.Fill(nw, int.MaxValue);
                for (var st = 0; st < S; st++)
                    for (var u = 0; u < 2; u++)
                    {
                        var reg = ((st << 1) | u) & 0x7F;
                        var o0 = reg & 1; var o1 = BitOperations.PopCount((uint)(reg & G1)) & 1;
                        var ns = reg & 0x3F;
                        var m = pm[st] + (o0 != coded[2 * t] ? 1 : 0) + (o1 != coded[2 * t + 1] ? 1 : 0);
                        if (m < nw[ns]) { nw[ns] = m; bp[t, ns] = (byte)(st | (u << 6)); }
                    }
                (pm, nw) = (nw, pm);
            }
            var best = 0; for (var i = 1; i < S; i++) if (pm[i] < pm[best]) best = i;
            if (pm[best] > 14) return null;
            var res = new int[n]; var s = best;
            for (var t = n - 1; t >= 0; t--) { var v = bp[t, s]; res[t] = v >> 6; s = v & 0x3F; }
            return res;
        }

        private void Packet(int[] c, long at)
        {
            var bytes = DecodeChannel(c);
            if (bytes == null)
            {
                // the running sum turns one wrong tone bit into a wrong tail: try every single-bit correction
                for (var j = 0; j < 112 && bytes == null; j++) { c[j] ^= 1; bytes = DecodeChannel(c); c[j] ^= 1; }
            }
            if (bytes == null) return;
            var key = Convert.ToHexString(bytes);
            _recent.RemoveAll(r => at - r.at > 4000);
            foreach (var r in _recent) if (r.key == key) return;
            _recent.Add((key, at));
            _messages++;
            var op = bytes[0]; var arg = bytes[1]; var id = bytes[2] << 8 | bytes[3];
            var name = op switch { 0x01 => Loc.T("ID di chi trasmette (PTT)", "push-to-talk ID"), _ => "" };
            Emit(string.Format(CultureInfo.InvariantCulture, "[{0:HH:mm:ss}] MDC-1200 · op {1:X2} · arg {2:X2} · ID {3:X4}{4}{5}\n", DateTime.UtcNow, op, arg, id,
                name.Length > 0 ? " · " + name : "", bytes[6] != 0 ? string.Format(" · {0} {1:X2}", Loc.T("stato", "status"), bytes[6]) : ""));
            Status(string.Format(CultureInfo.InvariantCulture, "MDC-1200 · {0} {1} · {2} {3:X4}", _messages, Loc.T("pacchetti", "packets"), Loc.T("ultimo ID", "last ID"), id));
        }

        private void Emit(string s) => Text?.Invoke(s);
    }
}
