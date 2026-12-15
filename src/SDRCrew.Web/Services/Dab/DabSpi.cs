using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Dab
{
    // Station logos from the programme information service (SPI): packets (ETSI EN 300 401 clause 5.3.2) -> MSC data groups ->
    // MOT carousel in directory mode (EN 301 234) -> binary service information (TS 102 371). The reading of MOT and of the SPI
    // encoding follows AbracaDABra (Copyright (c) 2019-2026 Petr Kopecky, MIT licence). The FEC packets of the sub-channel are
    // not used: every packet has its own CRC and the carousel comes round again.
    public sealed class DabDataCarousel
    {
        private readonly Dictionary<int, MemoryStream> _packets = new();                  // by packet address
        private readonly Dictionary<(int Type, int Id), SortedDictionary<int, byte[]>> _segments = new();
        private readonly Dictionary<(int Type, int Id), int> _segmentCount = new();
        private readonly Dictionary<int, DabMotObject> _directory = new();                // by transport id
        private readonly Dictionary<string, byte[]> _images = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<uint, List<(string Url, int Width)>> _wanted = new();
        private int _directoryId = -1;

        /// <summary>Raised when the logo of a service is complete: SId and the picture file (PNG or JPEG).</summary>
        public event Action<uint, byte[]>? LogoFound;
        public int Packets { get; private set; }
        public int DataGroups { get; private set; }
        public int Objects => _directory.Count;

        /// <summary>One CIF of the data sub-channel.</summary>
        public void Push(byte[] frame)
        {
            var i = 0;
            while (i + 24 <= frame.Length)
            {
                var length = 24 * ((frame[i] >> 6) + 1);
                if (i + length > frame.Length || DabCrc16.Compute(new ReadOnlySpan<byte>(frame, i, length - 2)) != ((frame[i + length - 2] << 8) | frame[i + length - 1]))
                {
                    i += 24; // damaged, or a FEC packet: look for the next one
                    continue;
                }
                Packets++;
                var firstLast = (frame[i] >> 2) & 3;
                var address = ((frame[i] & 3) << 8) | frame[i + 1];
                var useful = Math.Min(frame[i + 2] & 0x7F, length - 5);
                if (address != 0 && address != 1022 && (frame[i + 2] & 0x80) == 0)
                {
                    if ((firstLast & 2) != 0) _packets[address] = new MemoryStream();
                    if (_packets.TryGetValue(address, out var group))
                    {
                        group.Write(frame, i + 3, useful);
                        if ((firstLast & 1) != 0) { DataGroup(group.ToArray()); _packets.Remove(address); }
                        else if (group.Length > 16384) _packets.Remove(address);
                    }
                }
                i += length;
            }
        }

        private void DataGroup(byte[] d)
        {
            if (d.Length < 6) return;
            var end = d.Length;
            if ((d[0] & 0x40) != 0)
            {
                end -= 2;
                if (DabCrc16.Compute(new ReadOnlySpan<byte>(d, 0, end)) != ((d[end] << 8) | d[end + 1])) return;
            }
            var type = d[0] & 0x0F;
            var i = (d[0] & 0x80) != 0 ? 4 : 2;
            if ((d[0] & 0x20) == 0 || (d[0] & 0x10) == 0 || i + 3 > end) return; // MOT always has a segment number and a transport id
            var last = (d[i] & 0x80) != 0;
            var segment = ((d[i] & 0x7F) << 8) | d[i + 1];
            i += 2;
            var indicator = d[i] & 0x0F;
            if ((d[i] & 0x10) == 0 || indicator < 2) return;
            var id = (d[i + 1] << 8) | d[i + 2];
            i += 1 + indicator;
            if (i + 2 > end || type is not (4 or 6 or 7)) return;
            var size = ((d[i] & 0x1F) << 8) | d[i + 1];
            i += 2;
            if (i + size > end) return;
            DataGroups++;

            var key = (type, id);
            if (!_segments.TryGetValue(key, out var parts))
            {
                if (_segments.Count > 400) { _segments.Clear(); _segmentCount.Clear(); }
                _segments[key] = parts = new SortedDictionary<int, byte[]>();
            }
            parts[segment] = d.AsSpan(i, size).ToArray();
            if (last) _segmentCount[key] = segment + 1;
            if (!_segmentCount.TryGetValue(key, out var count) || parts.Count < count || parts.Keys.Last() != count - 1) return;

            var body = parts.Values.SelectMany(p => p).ToArray();
            if (type == 4)
            {
                if (!_directory.TryGetValue(id, out var item)) return; // kept until its directory entry is known
                _segments.Remove(key); _segmentCount.Remove(key);
                Object(item, body);
            }
            else
            {
                _segments.Remove(key); _segmentCount.Remove(key);
                if (type == 7)
                {
                    if (body.Length < 12) return;
                    body = Unzip(body.AsSpan(9).ToArray());
                }
                if (id != _directoryId) Directory(id, body);
            }
        }

        private void Directory(int id, byte[] d)
        {
            if (d.Length < 13) return;
            var count = (d[4] << 8) | d[5];
            var i = 13 + ((d[11] << 8) | d[12]);
            _directory.Clear();
            for (var n = 0; n < count && i + 9 <= d.Length; n++)
            {
                var transportId = (ushort)((d[i] << 8) | d[i + 1]);
                i += 2;
                var headerSize = ((d[i + 3] & 0x0F) << 9) | (d[i + 4] << 1) | (d[i + 5] >> 7);
                if (headerSize < 7 || i + headerSize > d.Length) break;
                _directory[transportId] = new DabMotObject(transportId, d.AsSpan(i, headerSize).ToArray());
                i += headerSize;
            }
            _directoryId = id;
        }

        private static byte[] Unzip(byte[] data)
        {
            try
            {
                using var zip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
                var result = new MemoryStream();
                var buffer = new byte[4096];
                int read;
                while ((read = zip.Read(buffer, 0, buffer.Length)) > 0 && result.Length < 4_000_000) result.Write(buffer, 0, read);
                return result.ToArray();
            }
            catch (InvalidDataException) { return Array.Empty<byte>(); }
        }

        private void Object(DabMotObject item, byte[] body)
        {
            if (body.Length > 2 && body[0] == 0x1F && body[1] == 0x8B) body = Unzip(body);
            if (item.ContentType == 2) // image
            {
                if (_images.Count > 600) _images.Clear();
                _images[item.Name] = body;
                Deliver();
            }
            else if (item.ContentType == 7 && item.ContentSubType == 0) // SPI, service information
            {
                foreach (var (sid, logos) in ReadServiceInformation(body)) _wanted[sid] = logos;
                Deliver();
            }
        }

        private readonly Dictionary<uint, string> _delivered = new();

        private void Deliver()
        {
            foreach (var (sid, logos) in _wanted)
            {
                // the largest picture not wider than 320 pixels among those already here
                var best = logos.Where(l => _images.ContainsKey(l.Url)).OrderByDescending(l => l.Width <= 320 ? l.Width : -l.Width).FirstOrDefault();
                if (best.Url == null || (_delivered.TryGetValue(sid, out var had) && had == best.Url)) continue;
                _delivered[sid] = best.Url;
                LogoFound?.Invoke(sid, _images[best.Url]);
            }
        }

        /// <summary>The services of a binary SPI service information object with the pictures announced for them.</summary>
        public static Dictionary<uint, List<(string Url, int Width)>> ReadServiceInformation(byte[] data)
        {
            var result = new Dictionary<uint, List<(string, int)>>();
            var tokens = new Dictionary<byte, string>();

            string Text(ReadOnlySpan<byte> value)
            {
                var text = new StringBuilder(Encoding.UTF8.GetString(value));
                foreach (var (token, word) in tokens) text.Replace(((char)token).ToString(), word);
                return text.ToString();
            }

            // calls back for every element or attribute found in [start, end)
            void Walk(int start, int end, Action<int, int, int> found)
            {
                var i = start;
                while (i + 2 <= end)
                {
                    int tag = data[i], length = data[i + 1];
                    i += 2;
                    if (length == 0xFE) { if (i + 2 > end) return; length = (data[i] << 8) | data[i + 1]; i += 2; }
                    else if (length == 0xFF) { if (i + 3 > end) return; length = (data[i] << 16) | (data[i + 1] << 8) | data[i + 2]; i += 3; }
                    if (length > end - i) return;
                    found(tag, i, length);
                    i += length;
                }
            }

            void Element(int tag, int start, int length, int depth)
            {
                if (depth > 8) return;
                if (tag == 0x04) // string token table: token, length, text
                {
                    Walk(start, start + length, (token, at, n) => tokens[(byte)token] = Encoding.UTF8.GetString(data, at, n));
                    return;
                }
                if (tag == 0x28) // service
                {
                    var ids = new List<uint>();
                    var pictures = new List<(string, int)>();
                    Walk(start, start + length, (child, at, n) =>
                    {
                        if (child == 0x29) // bearer
                            Walk(at, at + n, (attribute, a, al) =>
                            {
                                if (attribute != 0x80 || al < 3) return;
                                var flags = data[a];
                                var p = a + 1 + ((flags & 0x40) != 0 ? 3 : 0); // ECC and EId
                                var size = (flags & 0x10) != 0 ? 4 : 2;
                                if (p + size > a + al) return;
                                uint sid = 0;
                                for (var k = 0; k < size; k++) sid = (sid << 8) | data[p + k];
                                ids.Add(sid);
                            });
                        else if (child == 0x13) // media description
                            Walk(at, at + n, (media, m, ml) =>
                            {
                                if (media != 0x2B) return; // multimedia
                                string? url = null; int width = 0, type = 0;
                                Walk(m, m + ml, (attribute, a, al) =>
                                {
                                    if (attribute == 0x82) url = Text(data.AsSpan(a, al));
                                    else if (attribute == 0x83 && al >= 1) type = data[a];
                                    else if (attribute == 0x84 && al >= 2) width = (data[a] << 8) | data[a + 1];
                                });
                                // types 4 and 6 are the two square 32 pixel logos, which carry no size
                                if (url != null) pictures.Add((url, width > 0 ? width : type is 4 or 6 ? 32 : 0));
                            });
                    });
                    foreach (var sid in ids) if (pictures.Count > 0) result[sid] = pictures;
                    return;
                }
                if (tag is 0x02 or 0x03 or 0x26) Walk(start, start + length, (child, at, n) => Element(child, at, n, depth + 1));
            }

            Walk(0, data.Length, (tag, at, n) => Element(tag, at, n, 0));
            return result;
        }
    }
}
