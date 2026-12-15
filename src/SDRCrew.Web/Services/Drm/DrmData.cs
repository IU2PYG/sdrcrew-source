// Data applications of a DRM broadcast: packet mode (ETSI ES 201 980 6.6), MSC data groups (ETSI TS 101 756 / EN 301 234 5), MOT objects (ETSI EN 301 234), e.g. the slideshow.
using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Drm
{
    internal static class DrmCrc16
    {
        /// <summary>CRC-16 of the packet and data group checks: x^16 + x^12 + x^5 + 1, register preset to ones, result inverted.</summary>
        public static ushort Compute(byte[] d, int off, int len)
        {
            uint crc = 0xFFFF;
            for (var i = 0; i < len; i++) { crc ^= (uint)d[off + i] << 8; for (var b = 0; b < 8; b++) crc = (crc & 0x8000) != 0 ? crc << 1 ^ 0x1021 : crc << 1; crc &= 0xFFFF; }
            return (ushort)(crc ^ 0xFFFF);
        }
    }

    /// <summary>Packets of one packet mode data stream: header (first, last, packet id, padding, continuity), data field, CRC-16. Collects the data units (here: MSC data groups) per packet id.</summary>
    internal sealed class DrmPacketReceiver
    {
        private readonly Dictionary<int, List<byte>> _unit = new(); private readonly Dictionary<int, int> _ci = new();
        public int GoodPackets, BadPackets;
        /// <summary>A complete data unit: packet id and bytes.</summary>
        public event Action<int, byte[]>? DataUnit;

        /// <summary>One logical frame of the stream; <paramref name="dataLen"/> is the data field length of the packet (SDC), the packet itself is 3 bytes longer.</summary>
        public void Feed(byte[] stream, int dataLen)
        {
            var size = dataLen + 3; if (dataLen < 1) return;
            for (var p = 0; p + size <= stream.Length; p += size)
            {
                if (DrmCrc16.Compute(stream, p, size - 2) != (stream[p + size - 2] << 8 | stream[p + size - 1])) { BadPackets++; continue; }
                GoodPackets++; Packet(stream, p, size);
            }
        }

        private void Packet(byte[] s, int p, int size)
        {
            var h = s[p]; var first = (h & 0x80) != 0; var last = (h & 0x40) != 0; var id = h >> 4 & 3; var ppi = (h & 8) != 0; var ci = h & 7;
            var off = p + 1; var len = size - 3;
            if (ppi) { if (len < 1) return; var useful = s[off]; off++; len = Math.Min(useful, len - 1); }
            if (len < 0) return;
            if (len == 0 && !first && !last) return;                                  // padding packet
            var expected = _ci.TryGetValue(id, out var c) ? (c + 1) & 7 : ci; _ci[id] = ci;
            if (first || !_unit.ContainsKey(id)) { if (!first) { _unit.Remove(id); return; } _unit[id] = new List<byte>(); }
            else if (ci != expected) { _unit.Remove(id); return; }                      // a packet went missing: drop the unit in progress
            var u = _unit[id]; for (var i = 0; i < len; i++) u.Add(s[off + i]);
            if (last) { _unit.Remove(id); DataUnit?.Invoke(id, u.ToArray()); }
        }
    }

    /// <summary>One MOT object: content type/subtype, name and body.</summary>
    internal sealed class DrmMotObject
    {
        public int TransportId, ContentType, ContentSubType; public string Name = ""; public byte[] Body = Array.Empty<byte>();
        /// <summary>Header extension parameters by parameter id (ContentName 0x0C, CompressionType 0x11, ProfileSubset 0x21, ScopeStart 0x25, ScopeEnd 0x26, ScopeID 0x27...), data without the length bytes.</summary>
        public readonly Dictionary<int, byte[]> Params = new();
        public bool IsImage => ContentType == 2;
        public string Extension => ContentType == 2 ? ContentSubType switch { 0 => "gif", 1 => "jpg", 2 => "bmp", 3 => "png", _ => "img" } : ContentType == 1 ? "txt" : "bin";
        public string Mime => ContentType == 2 ? ContentSubType switch { 0 => "image/gif", 1 => "image/jpeg", 2 => "image/bmp", 3 => "image/png", _ => "application/octet-stream" } : ContentType == 1 ? "text/plain" : "application/octet-stream";
    }

    /// <summary>MSC data groups -> MOT objects in header mode (data group type 3 = header, 4 = body, segmented, one transport id per object).</summary>
    internal sealed class DrmMotAssembler
    {
        private sealed class Segments
        {
            public readonly SortedDictionary<int, byte[]> Parts = new(); public int Last = -1;
            public bool Complete => Last >= 0 && Parts.Count == Last + 1;
            public byte[] Join() { var l = new List<byte>(); foreach (var v in Parts.Values) l.AddRange(v); return l.ToArray(); }
        }
        private readonly Dictionary<int, Segments> _hdr = new(), _body = new(), _dir = new(); private readonly HashSet<int> _dirSeen = new(); private readonly Queue<int> _done = new(); private readonly HashSet<int> _doneSet = new();
        public int Groups, BadGroups, Directories;
        public event Action<DrmMotObject>? ObjectReceived;

        public void Feed(byte[] g)
        {
            if (g.Length < 2) return;
            var ext = (g[0] & 0x80) != 0; var crcFlag = (g[0] & 0x40) != 0; var segFlag = (g[0] & 0x20) != 0; var ua = (g[0] & 0x10) != 0; var type = g[0] & 15;
            var end = g.Length;
            if (crcFlag) { if (end < 4 || DrmCrc16.Compute(g, 0, end - 2) != (g[end - 2] << 8 | g[end - 1])) { BadGroups++; return; } end -= 2; }
            var pos = 2 + (ext ? 2 : 0); var last = false; var segNo = 0; var tid = -1;
            if (segFlag) { if (pos + 2 > end) return; last = (g[pos] & 0x80) != 0; segNo = (g[pos] & 0x7F) << 8 | g[pos + 1]; pos += 2; }
            if (ua)
            {
                if (pos + 1 > end) return; var tidFlag = (g[pos] & 0x10) != 0; var li = g[pos] & 15; pos++;
                if (tidFlag && pos + 2 <= end) tid = g[pos] << 8 | g[pos + 1];
                pos += li; if (pos > end) return;
            }
            Groups++;
            if (tid < 0 || (type != 3 && type != 4 && type != 6 && type != 7)) return;
            if ((type == 6 || type == 7) ? _dirSeen.Contains(tid) : _doneSet.Contains(tid)) return;
            // segmentation header of the MOT segment: repetition count (3) and segment size (13)
            if (pos + 2 > end) return; var size = (g[pos] & 0x1F) << 8 | g[pos + 1]; pos += 2; if (pos + size > end) size = end - pos; if (size < 0) return;
            var seg = new byte[size]; Array.Copy(g, pos, seg, 0, size);
            var table = type == 3 ? _hdr : type == 4 ? _body : _dir; if (!table.TryGetValue(tid, out var sg)) { if (table.Count > 1024) table.Clear(); table[tid] = sg = new Segments(); }
            sg.Parts[segNo] = seg; if (last) sg.Last = segNo;
            if (type == 6 || type == 7) { if (sg.Complete) FinishDirectory(tid, sg.Join(), type == 7); return; }
            TryFinish(tid);
        }

        /// <summary>A whole MOT directory (EN 301 234 7.2.3): the header information of every object is stored as if a header group had arrived, so the objects complete as soon as their bodies do.</summary>
        private void FinishDirectory(int dirTid, byte[] d, bool compressed)
        {
            _dir.Remove(dirTid); if (d.Length < 13) return;
            if ((d[0] & 0x80) != 0 || compressed)                                   // compressed directory: flag, size(30), compression id, 2 rfu + uncompressed length(30), data
            {
                if (d.Length < 10) return; var raw = new byte[d.Length - 9]; Array.Copy(d, 9, raw, 0, raw.Length);
                try { using var gz = new System.IO.Compression.GZipStream(new System.IO.MemoryStream(raw), System.IO.Compression.CompressionMode.Decompress); using var ms = new System.IO.MemoryStream(); gz.CopyTo(ms); d = ms.ToArray(); }
                catch (Exception) { return; }
                if (d.Length < 13) return;
            }
            var n = d[4] << 8 | d[5]; var extLen = d[11] << 8 | d[12]; var p = 13 + extLen; if (p > d.Length || n > 4096) return;
            _dirSeen.Add(dirTid); if (_dirSeen.Count > 64) _dirSeen.Clear(); _dirSeen.Add(dirTid);
            Directories++;
            for (var i = 0; i < n && p + 9 <= d.Length; i++)
            {
                var tid = d[p] << 8 | d[p + 1]; var hs = (d[p + 5] & 15) << 9 | d[p + 6] << 1 | d[p + 7] >> 7;
                if (hs < 7 || p + 2 + hs > d.Length) return;
                var h = new byte[hs]; Array.Copy(d, p + 2, h, 0, hs); p += 2 + hs;
                if (_doneSet.Contains(tid)) continue;
                var sg = new Segments { Last = 0 }; sg.Parts[0] = h; _hdr[tid] = sg; TryFinish(tid);
            }
        }

        private void TryFinish(int tid)
        {
            if (!_hdr.TryGetValue(tid, out var h) || !h.Complete || !_body.TryGetValue(tid, out var b) || !b.Complete) return;
            var hd = h.Join(); var body = b.Join(); if (hd.Length < 7) return;
            long bodySize = (long)hd[0] << 20 | (long)hd[1] << 12 | (long)hd[2] << 4 | (long)(hd[3] >> 4); var hdrSize = (hd[3] & 15) << 9 | hd[4] << 1 | hd[5] >> 7;
            var o = new DrmMotObject { TransportId = tid, ContentType = hd[5] >> 1 & 0x3F, ContentSubType = (hd[5] & 1) << 8 | hd[6], Body = body };
            var p = 7; var stop = Math.Min(hd.Length, Math.Max(hdrSize, 7));
            while (p < stop)
            {
                var pli = hd[p] >> 6; var id = hd[p] & 0x3F; p++; int len;
                if (pli == 0) len = 0; else if (pli == 1) len = 1; else if (pli == 2) len = 4;
                else { if (p >= stop) break; if ((hd[p] & 0x80) != 0) { if (p + 2 > stop) break; len = (hd[p] & 0x7F) << 8 | hd[p + 1]; p += 2; } else { len = hd[p] & 0x7F; p++; } }
                if (p + len > hd.Length) break;
                if (id == 0x0C && len >= 1) o.Name = Encoding.UTF8.GetString(hd, p + 1, len - 1);
                var pd = new byte[len]; Array.Copy(hd, p, pd, 0, len); o.Params[id] = pd;
                p += len;
            }
            if (body.Length < bodySize) return;                                          // body longer than declared is fine, shorter is not (yet) complete
            if (bodySize > 0 && body.Length > bodySize) { var t = new byte[bodySize]; Array.Copy(body, t, (int)bodySize); o.Body = t; }
            _hdr.Remove(tid); _body.Remove(tid); _done.Enqueue(tid); _doneSet.Add(tid); if (_done.Count > 256) _doneSet.Remove(_done.Dequeue());
            ObjectReceived?.Invoke(o);
        }
    }
}
