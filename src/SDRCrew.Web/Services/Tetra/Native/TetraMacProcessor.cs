using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>
    /// Walks the MAC PDUs of a decoded block (EN 300 392-2 clause 21.4.3): MAC-RESOURCE (one or several per block), MAC-FRAG and MAC-END for messages that do not fit in one block
    /// (reassembled per timeslot), and hands every complete TM-SDU (starting at the LLC header) to the layer above. Fill bits (a one followed by zeros) are removed.
    /// </summary>
    public sealed class TetraMacProcessor
    {
        private sealed class Fragment { public readonly List<byte> Bits = new(); public TetraMacPdu Head = null!; }
        private readonly Fragment?[] _frag = new Fragment?[4];

        public event Action<TetraMacPdu>? PduSeen;
        public event Action<byte[], TetraMacPdu>? SduReceived;
        public long FragmentedMessages { get; private set; }

        private static int Bit(byte[] b, int i) => b[i];
        private static int Get(byte[] b, int pos, int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | b[pos + i]; return v; }

        /// <summary>Bits [from, to) of the block without the fill bits at its end (a one followed by zeros) when <paramref name="fill"/> is set.</summary>
        private static byte[] Slice(byte[] b, int from, int to, bool fill)
        {
            to = Math.Min(to, b.Length);
            if (fill) { var e = to; while (e > from && b[e - 1] == 0) e--; if (e > from) e--; to = e; }       // drop the zeros, then the one that starts the fill
            if (to <= from) return Array.Empty<byte>();
            var r = new byte[to - from]; Array.Copy(b, from, r, 0, r.Length); return r;
        }

        /// <summary>Processes one decoded block (SCH/HD 124 bits or SCH/F 268 bits) received in timeslot <paramref name="slot"/> (0..3).</summary>
        public void Process(byte[] mac, int slot)
        {
            var pos = 0; slot &= 3;
            while (pos + 16 <= mac.Length)
            {
                var type = Get(mac, pos, 2);
                if (type == 0)
                {
                    var head = TetraMacPdu.Parse(mac, pos); if (head == null) return;
                    PduSeen?.Invoke(head);
                    if (head.NullPdu) return;
                    var fill = mac[pos + 2] == 1;
                    var sduStart = TetraMle.SduStart(mac, head); if (sduStart == null) return;      // channel allocation inside: not interpreted
                    if (head.LengthBits == -1) { _frag[slot] = new Fragment { Head = head }; _frag[slot]!.Bits.AddRange(Slice(mac, sduStart.Value, mac.Length, fill)); return; }   // start of fragmentation
                    if (head.LengthBits <= 0) return;
                    var end = Math.Min(mac.Length, pos + head.LengthBits);
                    if (sduStart.Value < end) SduReceived?.Invoke(Slice(mac, sduStart.Value, end, fill), head);
                    pos = end;
                }
                else if (type == 1)
                {
                    var isEnd = mac[pos + 2] == 1; var fill = mac[pos + 3] == 1;
                    var f = _frag[slot];
                    if (!isEnd)                                                                     // MAC-FRAG: the rest of the block
                    {
                        f?.Bits.AddRange(Slice(mac, pos + 4, mac.Length, fill));
                        return;
                    }
                    var li = Get(mac, pos + 5, 6); var p = pos + 11;
                    var octets = li == 0 ? 0 : li <= 18 ? li : li <= 58 ? 18 + (li - 18) * 2 : 0;
                    if (p + 2 > mac.Length || octets == 0) { _frag[slot] = null; return; }
                    if (mac[p++] == 1) p += 8;                                                      // basic slot granting
                    if (mac[p++] == 1) { _frag[slot] = null; return; }                              // channel allocation: not interpreted
                    var end = Math.Min(mac.Length, pos + octets * 8);
                    if (f != null)
                    {
                        f.Bits.AddRange(Slice(mac, p, end, fill));
                        FragmentedMessages++;
                        SduReceived?.Invoke(f.Bits.ToArray(), f.Head);
                        _frag[slot] = null;
                    }
                    pos = end;
                }
                else return;                                                                         // broadcast and supplementary PDUs: not interpreted here
            }
        }
    }
}
