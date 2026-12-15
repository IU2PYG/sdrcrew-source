// Journaline (ETSI TS 102 979): the text information service of DRM/DAB. Every object (menu, text message, title-only message, list) travels as one MSC data group
// (type 0, CRC mandatory, no segmentation); blocks of management data (type 6) carry the table of contents. Object content is UTF-8 text structured by JML codes,
// optionally deflate-compressed (raw deflate, window 4096).
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Drm
{
    public enum JmlType { Menu = 1, PlainText = 2, TitleOnly = 3, List = 4 }

    /// <summary>One Journaline object: the parts it can carry depend on <see cref="Type"/> (menu: title + links, plain text: title + body, title-only: title, list: title + rows of columns).</summary>
    public sealed class DrmJmlObject
    {
        public int Id, Revision; public JmlType Type; public bool Static, Compressed;
        public string Title = "", Body = "";
        public readonly List<(int target, string text)> Links = new();
        public readonly List<string[]> Rows = new();
        public int Size;

        public string TypeName => Type switch { JmlType.Menu => "menu", JmlType.PlainText => "text", JmlType.TitleOnly => "headline", JmlType.List => "list", _ => "?" };

        /// <summary>The whole object as plain text, for display and tests.</summary>
        public string ToText()
        {
            var sb = new StringBuilder(); sb.AppendLine(Title);
            foreach (var l in Links) sb.AppendLine($"  > {l.text}  [{l.target:X4}]");
            if (Body.Length > 0) { sb.AppendLine(); sb.AppendLine(Body); }
            foreach (var r in Rows) sb.AppendLine("  " + string.Join("   ", r));
            return sb.ToString().TrimEnd();
        }
    }

    /// <summary>One block of Journaline table-of-contents data (management data type 'T').</summary>
    internal sealed class DrmJmlToc
    {
        public int Revision, BlockCount, BlockIndex, PrecedingId, ObjectCount, TimeoutMinutes;
        public readonly List<(int id, int description)> Entities = new();
    }

    internal static class DrmJournalineParser
    {
        /// <summary>Checks an MSC data group of Journaline (the restrictions of TS 102 979 8.1.1) and returns its type (0 object, 6 management data) and data field.</summary>
        public static bool TryGroup(byte[] g, out int type, out byte[] field)
        {
            type = -1; field = Array.Empty<byte>(); if (g.Length < 5) return false;
            if ((g[0] & 0xF0) != 0x40) return false;                                  // extension 0, CRC 1, segment 0, user access 0
            if (DrmCrc16.Compute(g, 0, g.Length - 2) != (g[^2] << 8 | g[^1])) return false;
            type = g[0] & 15; if (type != 0 && type != 6) return false;
            field = new byte[g.Length - 4]; Array.Copy(g, 2, field, 0, field.Length); return field.Length <= 4092;
        }

        public static DrmJmlToc? ParseToc(byte[] d)
        {
            if (d.Length < 16 || d[0] != 0x54) return null;
            var t = new DrmJmlToc { Revision = d[1], BlockCount = d[2], BlockIndex = d[3], PrecedingId = d[4] << 8 | d[5], ObjectCount = d[6] << 8 | d[7], TimeoutMinutes = d[8] << 8 | d[9] };
            var entLen = d[10]; var extLen = d[11] << 8 | d[12]; var p = 13 + extLen; if (entLen < 3) return null;
            for (; p + entLen <= d.Length; p += entLen) t.Entities.Add((d[p] << 8 | d[p + 1], d[p + 2]));
            return t;
        }

        /// <summary>Decodes a JML object (header, optional decompression, JML codes). Returns null for objects of unknown type or with a broken compressed section.</summary>
        public static DrmJmlObject? ParseObject(byte[] d, int extendedHeaderLength = 0)
        {
            if (d.Length < 3 + extendedHeaderLength) return null;
            var desc = d[2]; var type = desc >> 5; if (type < 1 || type > 4) return null;
            var o = new DrmJmlObject { Id = d[0] << 8 | d[1], Type = (JmlType)type, Static = (desc & 0x10) != 0, Compressed = (desc & 8) != 0, Revision = desc & 7, Size = d.Length };
            var p = 3 + extendedHeaderLength; byte[] content;
            if (o.Compressed)
            {
                if (p >= d.Length || d[p] != 0x08) return null; p++;
                try
                {
                    using var ds = new DeflateStream(new MemoryStream(d, p, d.Length - p), CompressionMode.Decompress); using var ms = new MemoryStream();
                    var buf = new byte[1024]; int n; while ((n = ds.Read(buf, 0, buf.Length)) > 0) { ms.Write(buf, 0, n); if (ms.Length > 8192) return null; }
                    content = ms.ToArray();
                }
                catch (InvalidDataException) { return null; }
            }
            else { content = new byte[d.Length - p]; Array.Copy(d, p, content, 0, content.Length); }
            ParseContent(o, content); return o;
        }

        private static void ParseContent(DrmJmlObject o, byte[] c)
        {
            var cur = new List<byte>(); var block = -1; var linkTarget = 0; var cells = new List<string>();
            string Text(bool keepBreaks) { var s = Encoding.UTF8.GetString(cur.ToArray()); return (keepBreaks ? s : s.Replace('\n', ' ')).Trim(); }
            void Flush()
            {
                switch (block)
                {
                    case 1: o.Title = Text(false); break;
                    case 2: o.Links.Add((linkTarget, Text(false))); break;
                    case 3: o.Body = Text(true); break;
                    case 4: cells.Add(Text(false)); o.Rows.Add(cells.ToArray()); cells.Clear(); break;
                }
                cur.Clear();
            }
            for (var i = 0; i < c.Length; i++)
            {
                var b = c[i];
                if (b < 0x10)
                {
                    if (block == 4 && b == 5) { cells.Add(Text(false)); cur.Clear(); continue; }
                    Flush(); block = b == 0 ? -1 : b;
                    if (b == 2) { if (i + 2 >= c.Length) break; linkTarget = c[i + 1] << 8 | c[i + 2]; i += 2; }
                    continue;
                }
                if (b < 0x20)
                {
                    switch (b)
                    {
                        case 0x10: case 0x14: cur.Add((byte)'\n'); break;                      // preferred line break, end of introductory section
                        case 0x1A: case 0x1B: if (i + 1 < c.Length) i += 1 + c[i + 1] + 1; break;   // data section: length byte (bytes - 1), skipped for a simple receiver
                        case 0x1C: case 0x1D: i++; break;                                      // extended code
                    }
                    continue;                                                                  // 0x11 word break, 0x12/0x13 highlight and reserved codes: nothing to show
                }
                cur.Add(b);
            }
            Flush();
        }
    }

    /// <summary>The objects of one Journaline service as they arrive from the carousel.</summary>
    public sealed class DrmJournalineService
    {
        private readonly Dictionary<int, DrmJmlObject> _objects = new(); private readonly object _lock = new();
        public int Groups, BadGroups, Updates;
        /// <summary>Number of objects of the service according to the table of contents (0 until a TOC block was received).</summary>
        public int TocObjectCount { get; private set; }
        public event Action<DrmJmlObject>? ObjectUpdated;
        public int ExtendedHeaderLength;

        public int Count { get { lock (_lock) return _objects.Count; } }
        public DrmJmlObject? Get(int id) { lock (_lock) return _objects.TryGetValue(id, out var o) ? o : null; }
        public bool Has(int id) { lock (_lock) return _objects.ContainsKey(id); }
        public List<DrmJmlObject> Snapshot() { lock (_lock) return _objects.Values.OrderBy(o => o.Id).ToList(); }

        public void Feed(byte[] unit)
        {
            if (!DrmJournalineParser.TryGroup(unit, out var type, out var field)) { BadGroups++; return; }
            Groups++;
            if (type == 6) { var t = DrmJournalineParser.ParseToc(field); if (t != null) TocObjectCount = t.ObjectCount; return; }
            var o = DrmJournalineParser.ParseObject(field, ExtendedHeaderLength); if (o == null) return;
            lock (_lock)
            {
                if (_objects.TryGetValue(o.Id, out var old) && old.Revision == o.Revision && old.Size == o.Size && old.Type == o.Type) return;
                _objects[o.Id] = o; Updates++;
            }
            ObjectUpdated?.Invoke(o);
        }
    }
}
