using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The transport layer of the LRIT/HRIT broadcasts (GOES, Elektro-L, GK-2A, FengYun-4...): CCSDS VCDUs (6-byte header, M_PDU with the first-header
    /// pointer, packets across frames), CCSDS source packets, and the LRIT files that they carry: the first two bytes of every packet's data are a file
    /// counter, the files are sent as first / continuation / last packets, each with its own two-byte CRC. A file begins with its header records
    /// (type 0 = primary header: file type, total header length, data length), followed by the data.
    /// </summary>
    public sealed class HritAssembler
    {
        public sealed class LritFile
        {
            public int VcId, Apid, FileCounter; public byte[] Bytes = Array.Empty<byte>();
            public int FileType, HeaderLength; public long DataLength;
            public string Name = ""; public Dictionary<int, byte[]> Headers = new();
            public bool Complete;
        /// <summary>Image structure record (type 1): bits per pixel, columns, lines, compression flag.</summary>
        public (int Bits, int Columns, int Lines, int Compression)? ImageStructure
        {
            get { if (!Headers.TryGetValue(1, out var h) || h.Length < 6) return null; return (h[0], (h[1] << 8) | h[2], (h[3] << 8) | h[4], h[5]); }
        }
        /// <summary>The image of a file whose data are a JPEG 2000 codestream (GOES-R ABI segments); null otherwise.</summary>
        public Jpeg2000.Image? DecodeJpeg2000()
        {
            var d = Data; if (d.Length < 12) return null;
            var raw = d[0] == 0xFF && d[1] == 0x4F; var jp2 = d.Length > 12 && d[4] == 'j' && d[5] == 'P';
            if (!raw && !jp2) return null;
            try { return Jpeg2000.Decode(d); } catch { return null; }
        }
        /// <summary>
        /// One image line of a GOES-R ABI file sent as Rice (CCSDS 121) packets: every source packet of the file (OnPacketData, data after the 6-byte header)
        /// holds one line, compressed on its own with 8 bits, 32-pixel blocks and nearest-neighbour preprocessing. Returns <paramref name="width"/> pixels
        /// (zero-filled when the packet is short).
        /// </summary>
        public static byte[] DecodeRiceLine(byte[] packetData, int width = 5424)
        {
            var line = new byte[width];
            var s = Rice121.Decode(packetData, 0, packetData.Length, 8, 32, true, 339);
            for (var x = 0; x < width && x < s.Count; x++) line[x] = (byte)s[x];
            return line;
        }
        /// <summary>The data field (after the header records).</summary>
        public byte[] Data => HeaderLength > 0 && HeaderLength <= Bytes.Length ? Bytes.AsSpan(HeaderLength).ToArray() : Array.Empty<byte>();
        }
        private sealed class VcState { public byte[] Buf = new byte[1 << 16]; public int Len; public long Last = -1; public bool Lost; }
        private readonly Dictionary<int, VcState> _vc = new();
        private readonly Dictionary<(int vc, int apid), MemoryStreamLike> _open = new();
        private sealed class MemoryStreamLike { public List<byte> Data = new(); public int Counter = -1; public int NextSeq = -1; }
        public Action<LritFile>? OnFile;
        /// <summary>Every CCSDS source packet: virtual channel, APID, sequence flags, sequence count and the packet data (after the 6-byte header).</summary>
        public Action<int, int, int, int, byte[]>? OnPacketData;
        public int Frames, Packets, PacketsLost, FilesDone, FilesBroken;

        public void PushVcdu(byte[] frame)
        {
            if (frame.Length < 10) return;
            Frames++;
            var vcid = frame[1] & 0x3F; if (vcid == 63) return;
            var counter = (frame[2] << 16) | (frame[3] << 8) | frame[4];
            if (!_vc.TryGetValue(vcid, out var st)) _vc[vcid] = st = new VcState();
            if (st.Last >= 0 && counter != ((st.Last + 1) & 0xFFFFFF)) { st.Len = 0; st.Lost = true; }
            st.Last = counter;
            var ptr = ((frame[6] & 0x07) << 8) | frame[7];
            var zone = frame.AsSpan(8);
            if (st.Lost)
            {
                st.Lost = false; PacketsLost++;
                if (ptr == 0x7FF || ptr >= zone.Length) return;
                Append(st, zone.Slice(ptr)); Drain(vcid, st); return;
            }
            if (ptr == 0x7FF) { Append(st, zone); Drain(vcid, st); return; }
            if (st.Len > 0) { Append(st, zone.Slice(0, Math.Min(ptr, zone.Length))); Drain(vcid, st); st.Len = 0; }
            if (ptr < zone.Length) { Append(st, zone.Slice(ptr)); Drain(vcid, st); }
        }

        private static void Append(VcState s, ReadOnlySpan<byte> d)
        {
            if (s.Len + d.Length > s.Buf.Length) { s.Len = 0; return; }
            d.CopyTo(s.Buf.AsSpan(s.Len)); s.Len += d.Length;
        }

        private void Drain(int vcid, VcState s)
        {
            var pos = 0;
            while (s.Len - pos >= 6)
            {
                var len = ((s.Buf[pos + 4] << 8) | s.Buf[pos + 5]) + 1;
                if (s.Len - pos < 6 + len) break;
                OnPacket(vcid, s.Buf.AsSpan(pos, 6 + len)); pos += 6 + len;
            }
            if (pos > 0) { Buffer.BlockCopy(s.Buf, pos, s.Buf, 0, s.Len - pos); s.Len -= pos; }
        }

        private void OnPacket(int vc, ReadOnlySpan<byte> p)
        {
            Packets++;
            var apid = ((p[0] & 0x07) << 8) | p[1]; var flags = p[2] >> 6; var seq = ((p[2] & 0x3F) << 8) | p[3];
            if (apid == 2047) return;                         // idle packet
            var data = p.Slice(6);
            OnPacketData?.Invoke(vc, apid, flags, seq, data.ToArray());
            var key = (vc, apid);
            // every packet ends with its own CRC-16, which is not part of the file
            var body = data.Slice(0, Math.Max(0, data.Length - 2));
            if (flags == 1 || flags == 3)                      // first or only packet of a file
            {
                if (_open.TryGetValue(key, out var old) && old.Data.Count > 0) FilesBroken++;
                var m = new MemoryStreamLike { NextSeq = (seq + 1) & 0x3FFF };
                if (body.Length >= 2) m.Counter = (body[0] << 8) | body[1];          // the transport header of the file: counter and length
                m.Data.AddRange(body.Slice(Math.Min(2, body.Length)).ToArray()); _open[key] = m;
                if (flags == 3) Finish(vc, apid, m);
                return;
            }
            if (!_open.TryGetValue(key, out var cur)) return;
            if (seq != cur.NextSeq) { _open.Remove(key); FilesBroken++; return; }
            cur.NextSeq = (seq + 1) & 0x3FFF;
            cur.Data.AddRange(body.ToArray());
            if (flags == 2) { Finish(vc, apid, cur); _open.Remove(key); }
        }

        private void Finish(int vc, int apid, MemoryStreamLike m)
        {
            var b = m.Data.ToArray();
            var f = new LritFile { VcId = vc, Apid = apid, FileCounter = m.Counter, Bytes = b, Complete = true };
            ParseHeaders(f); FilesDone++; OnFile?.Invoke(f);
        }

        /// <summary>An LRIT/HRIT file read from disk (already assembled): parses its header records.</summary>
        public static LritFile FromBytes(byte[] bytes) { var f = new LritFile { Bytes = bytes, Complete = true }; ParseHeaders(f); return f; }

        private static void ParseHeaders(LritFile f)
        {
            // GOES-R puts an eight-byte transport header in front of the LRIT file; the file itself starts with the primary header record (type 0, length 16)
            if (f.Bytes.Length > 24 && f.Bytes[8] == 0 && f.Bytes[9] == 0 && f.Bytes[10] == 0x10) f.Bytes = f.Bytes.AsSpan(8).ToArray();
            var b = f.Bytes; if (b.Length < 16 || b[0] != 0 || ((b[1] << 8) | b[2]) != 16) return;
            f.FileType = b[3]; f.HeaderLength = (int)(((long)b[4] << 24) | ((long)b[5] << 16) | ((long)b[6] << 8) | b[7]);
            f.DataLength = 0; for (var i = 8; i < 16; i++) f.DataLength = (f.DataLength << 8) | b[i];
            var pos = 16;
            while (pos + 3 <= f.HeaderLength && pos + 3 <= b.Length)
            {
                int t = b[pos], l = (b[pos + 1] << 8) | b[pos + 2]; if (l < 3 || pos + l > b.Length) break;
                f.Headers[t] = b.AsSpan(pos + 3, l - 3).ToArray();
                if (t == 4) f.Name = Encoding.ASCII.GetString(b, pos + 3, l - 3).TrimEnd('\0', ' ');
                pos += l;
            }
        }
    }
}
