using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>CCSDS space packets out of one virtual channel of 892-byte transfer frames (M_PDU).</summary>
    public static class SpacePackets
    {
        private const int VcduBytes = 892;

        /// <summary>The packets of <paramref name="virtualChannel"/>. <paramref name="headerAt"/> is where the first header pointer sits and
        /// <paramref name="zoneStart"/> where the packet zone begins. The pointer closes the packet in progress, so a broken length cannot swallow what follows.</summary>
        public static IEnumerable<byte[]> Read(IEnumerable<byte[]> vcdus, int virtualChannel, int headerAt, int zoneStart)
        {
            var buf = new List<byte>();
            var done = new List<byte[]>();
            var last = -1;
            void Take()
            {
                var at = 0;
                while (buf.Count - at >= 6)
                {
                    var n = 7 + ((buf[at + 4] << 8) | buf[at + 5]);
                    if (buf.Count - at < n) break;
                    done.Add(buf.GetRange(at, n).ToArray()); at += n;
                }
                buf.RemoveRange(0, at);
            }
            foreach (var v in vcdus)
            {
                if (v.Length < VcduBytes || (v[1] & 0x3F) != virtualChannel) continue;
                var count = (v[2] << 16) | (v[3] << 8) | v[4];
                if (last >= 0 && count != ((last + 1) & 0xFFFFFF)) buf.Clear();
                last = count;
                var first = ((v[headerAt] & 7) << 8) | v[headerAt + 1];
                var zone = new ArraySegment<byte>(v, zoneStart, v.Length - zoneStart);
                if (first < zone.Count)
                {
                    if (buf.Count > 0) { buf.AddRange(zone.Slice(0, first)); Take(); }
                    buf.Clear(); buf.AddRange(zone.Slice(first)); Take();
                }
                else if (buf.Count > 0) { buf.AddRange(zone); Take(); }
                foreach (var p in done) yield return p;
                done.Clear();
            }
        }
    }
}
