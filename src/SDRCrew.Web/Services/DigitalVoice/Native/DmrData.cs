using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// DMR data calls: data header, data blocks of rate 1/2, 3/4 and 1, their CRC-32, and inside them Motorola text messages (TMS, UDP 4007), Motorola positions (LRRP,
    /// UDP 4001) and ETSI short data text. Ported from dsd-neo (src/protocol/dmr, GPL-3.0-or-later). A message is reported only when its CRC-32 matches; encrypted
    /// content is not read.
    /// </summary>
    public sealed class DmrDataAssembler
    {
        public event Action<int, string>? MessageReceived;        // (slot, text)

        private sealed class Packet
        {
            public int Format, Sap, Pad, Blocks, Target, Source, DataFormat; public bool Group;
            public readonly List<byte> Bytes = new(); public int Seen;
        }
        private readonly Packet?[] _open = new Packet?[3];

        /// <summary>A data burst of one slot: data type (6 header, 7 rate 1/2, 8 rate 3/4, 10 rate 1) and its 196 coded bits.</summary>
        public void Burst(int slot, int dataType, byte[] bits196)
        {
            var s = Math.Clamp(slot, 0, 2);
            if (dataType == 6) { Header(s, bits196); return; }
            var packet = _open[s];
            if (packet == null) return;
            var block = dataType switch { 7 => Half(bits196), 8 => ThreeQuarters(bits196), 10 => Full(bits196), _ => null };
            if (block == null) { _open[s] = null; return; }
            packet.Bytes.AddRange(packet.Format == 3 ? block.Skip(2) : block);     // confirmed blocks start with a serial number and their own CRC
            if (++packet.Seen < packet.Blocks) return;
            _open[s] = null;
            Finish(s, packet);
        }

        private void Header(int slot, byte[] bits196)
        {
            _open[slot] = null;
            var b = Half(bits196);
            if (b == null || DmrCsbkCrc.Compute(b.AsSpan(0, 10)) != ((b[10] << 8 | b[11]) ^ 0xCCCC)) return;
            var format = b[0] & 0x0F;
            var p = new Packet { Format = format, Group = (b[0] & 0x80) != 0, Target = b[2] << 16 | b[3] << 8 | b[4], Source = b[5] << 16 | b[6] << 8 | b[7] };
            if (format is 2 or 3) { p.Sap = b[1] >> 4; p.Pad = (b[0] & 0x10) | (b[1] & 0x0F); p.Blocks = b[8] & 0x7F; }
            else if (format == 0x0D) { p.Blocks = (b[0] & 0x30) | (b[1] & 0x0F); p.DataFormat = b[8] >> 2; p.Pad = (b[9] + 7) / 8; }
            else return;
            if (p.Blocks is > 0 and <= 64) _open[slot] = p;
        }

        private void Finish(int slot, Packet p)
        {
            var length = p.Bytes.Count - 4;
            if (length < 1) return;
            var all = p.Bytes.ToArray();
            if (Crc32(all.AsSpan(0, length)) != (uint)(all[length] << 24 | all[length + 1] << 16 | all[length + 2] << 8 | all[length + 3])) return;
            var count = length - p.Pad;
            if (count < 1) return;
            var data = all.AsSpan(0, count).ToArray();
            var who = $"{p.Source} -> {(p.Group ? "TG " : "")}{p.Target}";
            string? text = null;
            if (p.Format == 0x0D) text = Clean(p.DataFormat switch { 0x03 => Encoding.Latin1.GetString(data), 0x12 => Encoding.UTF8.GetString(data), 0x13 or 0x14 => Encoding.BigEndianUnicode.GetString(data), 0x15 => Encoding.Unicode.GetString(data), _ => "" }) is { Length: > 0 } t ? $"message {who}: {t}" : null;
            else if (p.Sap == 4) text = Ip(data, p.Source, who);
            if (text != null) MessageReceived?.Invoke(slot, text);
        }

        private static string? Ip(byte[] d, int source, string who)
        {
            if (d.Length < 28 || d[0] >> 4 != 4) return null;
            var header = (d[0] & 0x0F) * 4; var total = Math.Min(d.Length, d[2] << 8 | d[3]);
            if (header < 20 || d[9] != 17 || total < header + 8) return null;
            var port = d[header + 2] << 8 | d[header + 3];
            var payload = d.AsSpan(header + 8, total - header - 8).ToArray();
            return port switch { 4007 => Tms(payload) is { } t ? $"message {who}: {t}" : null, 4001 => Lrrp(payload) is { } g ? $"position of {source}: {g}" : null, _ => null };
        }

        // Motorola TMS: length (2), header, address length and address, header extensions (bit 7 = another follows), UTF-16LE text
        internal static string? Tms(byte[] p)
        {
            if (p.Length < 6) return null;
            var length = p[0] << 8 | p[1]; var head = p[2];
            if ((head & 0x0F) != 0) return null;                                   // acknowledgements and service messages
            var at = 4 + p[3];
            if ((head & 0x80) != 0) { byte more; do { if (at >= p.Length) return null; more = p[at++]; } while ((more & 0x80) != 0); }
            var span = Math.Min(length - (at - 2), p.Length - at) & ~1;
            if (span <= 0) return null;
            var text = Clean(Encoding.Unicode.GetString(p, at, span));
            return text.Length > 0 ? text : null;
        }

        // LRRP: document type, length, tokens. The first position token holds latitude (sign and magnitude, 90 degrees = 2^31) and longitude (two's complement, 180 degrees = 2^31)
        internal static string? Lrrp(byte[] p)
        {
            var at = 1;
            if (p.Length < 3 || !Number(p, ref at, out _)) return null;
            while (at < p.Length)
            {
                var token = p[at++];
                switch (token)
                {
                    case 0x51 or 0x53 or 0x55 or 0x66 or 0x67 or 0x69:
                        if (at + 8 > p.Length) return null;
                        var lat = (uint)(p[at] << 24 | p[at + 1] << 16 | p[at + 2] << 8 | p[at + 3]);
                        var lon = p[at + 4] << 24 | p[at + 5] << 16 | p[at + 6] << 8 | p[at + 7];
                        var latitude = (lat & 0x7FFFFFFF) * 90.0 / 2147483648.0 * ((lat & 0x80000000) != 0 ? -1 : 1);
                        var longitude = lon * 180.0 / 2147483648.0;
                        if (latitude == 0 && longitude == 0) return null;
                        return Position(latitude, longitude);
                    case 0x22: if (!Number(p, ref at, out var size)) return null; at += size; break;
                    case 0x34: at += 5; break;
                    case 0x38 or 0x3A or 0x42 or 0x57 or 0x62 or 0x64: break;
                    case 0x23 or 0x31 or 0x36 or 0x4A or 0x61 or 0x73 or 0x78 or 0x56: at += 1; break;
                    case 0x37 or 0x65 or 0x6B: if (!Number(p, ref at, out _)) return null; break;
                    case 0x6C or 0x70: if (!Number(p, ref at, out _)) return null; at++; break;
                    default: return null;
                }
            }
            return null;
        }

        // unsigned number of 7 bits per byte, bit 7 = more
        private static bool Number(byte[] p, ref int at, out int value)
        {
            value = 0;
            for (var i = 0; i < 4 && at < p.Length; i++) { var b = p[at++]; value = value << 7 | (b & 0x7F); if ((b & 0x80) == 0) return true; }
            return false;
        }

        public static string Position(double latitude, double longitude) => string.Format(CultureInfo.InvariantCulture, "{0:0.00000}, {1:0.00000}", latitude, longitude);

        private static string Clean(string s) => new string(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();

        // ----- coding of the blocks -----
        private static byte[]? Half(byte[] bits196) => DmrFec.BptcDecode(bits196) is { } b ? DmrFec.ToBytes(b) : null;

        private static byte[] Full(byte[] bits196)
        {
            var bits = bits196.Take(96).Concat(bits196.Skip(100).Take(96)).ToArray();
            return Pack(bits);
        }

        private static byte[] Pack(byte[] bits)
        {
            var r = new byte[bits.Length / 8];
            for (var i = 0; i < r.Length * 8; i++) r[i / 8] = (byte)(r[i / 8] << 1 | bits[i]);
            return r;
        }

        internal static readonly int[] TrellisInterleave =
        {
            0, 1, 8, 9, 16, 17, 24, 25, 32, 33, 40, 41, 48, 49, 56, 57, 64, 65, 72, 73, 80, 81, 88, 89, 96, 97, 2, 3, 10, 11, 18, 19, 26, 27, 34, 35, 42, 43, 50, 51, 58, 59, 66, 67, 74, 75, 82, 83, 90, 91,
            4, 5, 12, 13, 20, 21, 28, 29, 36, 37, 44, 45, 52, 53, 60, 61, 68, 69, 76, 77, 84, 85, 92, 93, 6, 7, 14, 15, 22, 23, 30, 31, 38, 39, 46, 47, 54, 55, 62, 63, 70, 71, 78, 79, 86, 87, 94, 95,
        };
        internal static readonly int[] TrellisPoint = { 11, 12, 0, 7, 14, 9, 5, 2, 10, 13, 1, 6, 15, 8, 4, 3 };
        internal static readonly int[] TrellisNext =
        {
            0, 8, 4, 12, 2, 10, 6, 14, 4, 12, 2, 10, 6, 14, 0, 8, 1, 9, 5, 13, 3, 11, 7, 15, 5, 13, 3, 11, 7, 15, 1, 9, 3, 11, 7, 15, 1, 9, 5, 13, 7, 15, 1, 9, 5, 13, 3, 11, 2, 10, 6, 14, 0, 8, 4, 12, 6, 14, 0, 8, 4, 12, 2, 10,
        };

        // rate 3/4 trellis code: 98 dibits -> 49 constellation points -> 8 state Viterbi; 48 tribits of data and one flush tribit
        internal static byte[]? ThreeQuarters(byte[] bits196)
        {
            var dibits = new int[98];
            for (var i = 0; i < 98; i++) dibits[TrellisInterleave[i]] = bits196[2 * i] << 1 | bits196[2 * i + 1];
            var metric = new int[8]; for (var s = 1; s < 8; s++) metric[s] = 1000;
            var back = new int[49, 8];
            for (var t = 0; t < 49; t++)
            {
                var point = TrellisPoint[dibits[2 * t] << 2 | dibits[2 * t + 1]];
                var next = new int[8];
                for (var ns = 0; ns < 8; ns++)
                {
                    next[ns] = int.MaxValue;
                    for (var ps = 0; ps < 8; ps++)
                    {
                        var m = metric[ps] + System.Numerics.BitOperations.PopCount((uint)(TrellisNext[ps * 8 + ns] ^ point));
                        if (m < next[ns]) { next[ns] = m; back[t, ns] = ps; }
                    }
                }
                metric = next;
            }
            if (metric[0] > 12) return null;
            var tribits = new int[49]; var state = 0;
            for (var t = 48; t >= 0; t--) { tribits[t] = state; state = back[t, state]; }
            var bits = new byte[144];
            for (var t = 0; t < 48; t++) for (var k = 0; k < 3; k++) bits[3 * t + k] = (byte)((tribits[t] >> (2 - k)) & 1);
            return Pack(bits);
        }

        // CRC-32 of the data blocks (TS 102 361-1 B.3.9): each pair of octets is taken second octet first, and the result is sent lowest byte first
        internal static uint Crc32(ReadOnlySpan<byte> data)
        {
            var crc = 0u;
            for (var i = 0; i < data.Length; i += 2)
            {
                for (var half = 1; half >= 0; half--)
                {
                    var value = i + half < data.Length ? data[i + half] : (byte)0;
                    for (var bit = 7; bit >= 0; bit--) crc = ((crc >> 31) ^ ((uint)(value >> bit) & 1)) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
                }
            }
            return System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(crc);
        }
    }

    /// <summary>The name of the talker and the position sent inside the link control of a voice call (ETSI TS 102 361-2 7.2.15 to 7.2.18). Ported from dsd-neo.</summary>
    public sealed class DmrTalkerInfo
    {
        private sealed class Slot { public readonly byte[]?[] Piece = new byte[]?[4]; public string Name = ""; }
        private readonly Slot[] _slots = { new(), new(), new() };

        public void Reset(int slot) { var s = _slots[Math.Clamp(slot, 0, 2)]; Array.Clear(s.Piece); s.Name = ""; }

        /// <summary>One link control of 9 bytes with FLCO 4..8; returns a line to show, or null.</summary>
        public string? Add(int slot, ReadOnlySpan<byte> lc)
        {
            var flco = lc[0] & 0x3F;
            if (flco == 8)
            {
                var lonRaw = (lc[2] & 1) << 24 | lc[3] << 16 | lc[4] << 8 | lc[5];
                var latRaw = lc[6] << 16 | lc[7] << 8 | lc[8];
                var lon = (lonRaw >= 1 << 24 ? lonRaw - (1 << 25) : lonRaw) * 360.0 / (1 << 25);
                var lat = (latRaw >= 1 << 23 ? latRaw - (1 << 24) : latRaw) * 180.0 / (1 << 24);
                if (lat == 0 && lon == 0 || (lc[0] & 0x80) != 0) return null;
                return "position: " + DmrDataAssembler.Position(lat, lon);
            }
            if (flco is < 4 or > 7) return null;
            var s = _slots[Math.Clamp(slot, 0, 2)];
            var piece = lc[2..9].ToArray();
            if (flco == 4 && s.Piece[0] is { } before && !before.AsSpan().SequenceEqual(piece)) Reset(slot);    // another name starts
            s.Piece[flco - 4] = piece;
            if (s.Piece[0] is not { } head) return null;
            var format = head[0] >> 6; var length = (head[0] >> 1) & 0x1F; var size = format == 0 ? 7 : format == 3 ? 16 : 8;
            if (length == 0) return null;
            var bits = new List<int>();
            void Push(byte value, int count) { for (var i = count - 1; i >= 0; i--) bits.Add((value >> i) & 1); }
            if (size == 7) Push(head[0], 1);
            for (var i = 1; i < 7; i++) Push(head[i], 8);
            for (var k = 1; k < 4 && s.Piece[k] is { } block; k++) foreach (var value in block) Push(value, 8);
            if (bits.Count < length * size) return null;
            var units = Enumerable.Range(0, length).Select(c => { var v = 0; for (var i = 0; i < size; i++) v = v << 1 | bits[c * size + i]; return v; }).ToArray();
            var name = format switch
            {
                2 => Encoding.UTF8.GetString(units.Select(u => (byte)u).ToArray()),
                _ => new string(units.Select(u => (char)u).ToArray()),
            };
            name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (name.Length == 0 || name == s.Name) return null;
            s.Name = name;
            return "Talker Alias: " + name;
        }
    }
}
