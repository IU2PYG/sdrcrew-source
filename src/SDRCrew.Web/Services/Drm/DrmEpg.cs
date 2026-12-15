// Electronic programme guide of a DRM broadcast (ETSI TS 102 371 binary encoding of ETSI TS 102 818 SPI documents, carried as MOT objects in directory mode).
// Service information (SI) gives the names of the services, programme information (PI) the schedule; an advanced-profile object adds descriptions to the programmes of the basic one.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Drm
{
    public sealed class DrmEpgServiceInfo
    {
        public int Sid; public string ShortName = "", MediumName = "", LongName = "";
        public string Name => MediumName.Length > 0 ? MediumName : LongName.Length > 0 ? LongName : ShortName;
    }

    public sealed class DrmEpgProgramme
    {
        public int Sid, ShortId; public string Name = "", Description = "", Genre = "";
        /// <summary>Start in UTC, null when the object carries no absolute time.</summary>
        public DateTime? Start; public int DurationSeconds; public int LocalOffsetMinutes;
        public DateTime? End => Start?.AddSeconds(DurationSeconds);
        public DateTime? LocalStart => Start?.AddMinutes(LocalOffsetMinutes);
    }

    internal sealed class SpiNode
    {
        public int Tag; public readonly List<(int tag, byte[] data)> Attrs = new(); public readonly List<SpiNode> Kids = new();
        public byte[]? Attr(int tag) { foreach (var a in Attrs) if (a.tag == tag) return a.data; return null; }
        public SpiNode? Kid(int tag) => Kids.FirstOrDefault(k => k.Tag == tag);
        public IEnumerable<SpiNode> All(int tag) => Kids.Where(k => k.Tag == tag);
    }

    internal static class DrmSpi
    {
        public const int Epg = 0x02, ServiceInformation = 0x03, ShortName = 0x10, MediumName = 0x11, LongName = 0x12, MediaDescription = 0x13, Genre = 0x14, Location = 0x19, ShortDescription = 0x1A, LongDescription = 0x1B,
            Programme = 0x1C, Schedule = 0x21, Scope = 0x24, ServiceScope = 0x25, Ensemble = 0x26, Service = 0x28, Bearer = 0x29, Time = 0x2C, BearerLocation = 0x2D;

        /// <summary>Reads one tag-length-value item at <paramref name="p"/>; returns tag and data span, or false when it does not fit.</summary>
        private static bool Item(byte[] d, ref int p, int end, out int tag, out int start, out int len)
        {
            tag = 0; start = 0; len = 0; if (p + 2 > end) return false;
            tag = d[p]; len = d[p + 1]; var q = p + 2;
            if (len == 0xFE) { if (q + 2 > end) return false; len = d[q] << 8 | d[q + 1]; q += 2; }
            else if (len == 0xFF) { if (q + 3 > end) return false; len = d[q] << 16 | d[q + 1] << 8 | d[q + 2]; q += 3; }
            if (q + len > end) return false; start = q; p = q + len; return true;
        }

        /// <summary>Decodes a binary object into its tree of elements and attributes (TS 102 371 5.2): attributes carry tag 0x01 (text) or 0x80 and up; the token table (0x04) and the default language (0x06) are attributes of the top-level element.</summary>
        public static SpiNode? Parse(byte[] d)
        {
            var p = 0; if (!Item(d, ref p, d.Length, out var tag, out var s, out var l)) return null;
            if (tag != Epg && tag != ServiceInformation) return null; return Element(d, tag, s, s + l, true, 0);
        }

        private static SpiNode Element(byte[] d, int tag, int p, int end, bool top, int depth)
        {
            var n = new SpiNode { Tag = tag };
            while (p < end)
            {
                var t = d[p]; var isAttr = t == 0x01 || t >= 0x80 || (top && (t == 0x04 || t == 0x06));
                if (!Item(d, ref p, end, out var itag, out var s, out var l)) break;
                if (isAttr) { var a = new byte[l]; Array.Copy(d, s, a, 0, l); n.Attrs.Add((itag, a)); }
                else if (depth < 12) n.Kids.Add(Element(d, itag, s, s + l, false, depth + 1));
            }
            return n;
        }

        /// <summary>The token table of a top-level element (TS 102 371 5.5): token tag -> replacement text.</summary>
        public static Dictionary<int, byte[]> Tokens(SpiNode root)
        {
            var t = new Dictionary<int, byte[]>(); var d = root.Attr(0x04); if (d == null) return t;
            for (var p = 0; p + 2 <= d.Length;) { var tg = d[p]; var l = d[p + 1]; p += 2; if (p + l > d.Length) break; var v = new byte[l]; Array.Copy(d, p, v, 0, l); t[tg] = v; p += l; }
            return t;
        }

        /// <summary>Text of a string attribute with the tokens replaced.</summary>
        public static string Text(byte[]? data, Dictionary<int, byte[]> tokens)
        {
            if (data == null) return ""; var ms = new MemoryStream();
            foreach (var b in data) { if (tokens.TryGetValue(b, out var r)) ms.Write(r, 0, r.Length); else ms.WriteByte(b); }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public static string CData(SpiNode? n, Dictionary<int, byte[]> tokens) => n == null ? "" : Text(n.Attr(0x01), tokens);

        /// <summary>Date and time of TS 102 371 5.4.5.2: UTC time and local time offset (minutes).</summary>
        public static bool TryTime(byte[]? b, out DateTime utc, out int ltoMinutes)
        {
            utc = default; ltoMinutes = 0; if (b == null || b.Length < 4) return false;
            var v = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); var mjd = (int)(v >> 14 & 0x1FFFF); var lto = (v >> 12 & 1) != 0; var longForm = (v >> 11 & 1) != 0;
            int h, m, s = 0, used;
            if (!longForm) { h = (int)(v >> 6 & 31); m = (int)(v & 63); used = 4; }
            else
            {
                if (b.Length < 6) return false;                                     // hours, minutes in the first word, then seconds (6 bits) and 10 reserved bits
                h = (int)(v >> 6 & 31); m = (int)(v & 63); s = b[4] >> 2 & 63; used = 6;
            }
            if (lto) { if (b.Length < used + 1) return false; var o = b[used]; var half = o & 31; ltoMinutes = ((o & 0x20) != 0 ? -1 : 1) * half * 30; }
            if (h > 23 || m > 59 || s > 59 || mjd < 40000) return false;
            utc = new DateTime(1858, 11, 17, 0, 0, 0, DateTimeKind.Utc).AddDays(mjd).AddHours(h).AddMinutes(m).AddSeconds(s); return true;
        }
    }

    /// <summary>The guide of one DRM channel as it arrives from the carousel.</summary>
    public sealed class DrmEpgService
    {
        private readonly object _lock = new(); private readonly Dictionary<int, DrmEpgServiceInfo> _services = new(); private readonly Dictionary<(int sid, int id), DrmEpgProgramme> _programmes = new();
        public int Objects, BadObjects, Updates;
        public event Action? Updated;

        public List<DrmEpgServiceInfo> Services { get { lock (_lock) return _services.Values.OrderBy(s => s.Sid).ToList(); } }
        public int ProgrammeCount { get { lock (_lock) return _programmes.Count; } }
        public List<DrmEpgProgramme> Programmes(int sid) { lock (_lock) return _programmes.Values.Where(p => p.Sid == sid).OrderBy(p => p.Start ?? DateTime.MaxValue).ThenBy(p => p.ShortId).ToList(); }
        public string ServiceName(int sid) { lock (_lock) return _services.TryGetValue(sid, out var s) ? s.Name : ""; }

        internal void Feed(DrmMotObject o)
        {
            if (o.ContentType != 7 || o.ContentSubType > 2) return;
            Objects++; var body = o.Body;
            if (o.Params.TryGetValue(0x11, out var c) && c.Length > 0 && c[0] == 1)       // CompressionType: GZIP
            {
                try { using var gz = new GZipStream(new MemoryStream(body), CompressionMode.Decompress); using var ms = new MemoryStream(); gz.CopyTo(ms); body = ms.ToArray(); }
                catch (Exception) { BadObjects++; return; }
            }
            var root = DrmSpi.Parse(body); if (root == null) { BadObjects++; return; }
            var tokens = DrmSpi.Tokens(root); var changed = false;
            lock (_lock)
            {
                if (root.Tag == DrmSpi.ServiceInformation) changed = ReadServices(root, tokens);
                else if (root.Tag == DrmSpi.Epg) foreach (var sch in root.All(DrmSpi.Schedule)) changed |= ReadSchedule(sch, tokens);
            }
            if (changed) { Updates++; Updated?.Invoke(); }
        }

        private static int? Sid(SpiNode n)
        {
            var id = n.Attr(0x80); if (id == null || id.Length != 3) return null; return id[0] << 16 | id[1] << 8 | id[2];       // DRM bearer / scope: 24-bit service identifier
        }

        private bool ReadServices(SpiNode node, Dictionary<int, byte[]> tokens)
        {
            var changed = false;
            foreach (var k in node.Kids)
            {
                if (k.Tag == DrmSpi.Service)
                {
                    var bearer = k.Kids.Where(b => b.Tag == DrmSpi.Bearer || b.Tag == DrmSpi.BearerLocation).Select(Sid).FirstOrDefault(s => s != null); if (bearer == null) continue;
                    if (!_services.TryGetValue(bearer.Value, out var s)) { _services[bearer.Value] = s = new DrmEpgServiceInfo { Sid = bearer.Value }; changed = true; }
                    var sn = DrmSpi.CData(k.Kid(DrmSpi.ShortName), tokens); var mn = DrmSpi.CData(k.Kid(DrmSpi.MediumName), tokens); var ln = DrmSpi.CData(k.Kid(DrmSpi.LongName), tokens);
                    if ((sn.Length > 0 && sn != s.ShortName) || (mn.Length > 0 && mn != s.MediumName) || (ln.Length > 0 && ln != s.LongName)) changed = true;
                    if (sn.Length > 0) s.ShortName = sn; if (mn.Length > 0) s.MediumName = mn; if (ln.Length > 0) s.LongName = ln;
                }
                else if (k.Tag == DrmSpi.Ensemble) changed |= ReadServices(k, tokens);
            }
            return changed;
        }

        private bool ReadSchedule(SpiNode sch, Dictionary<int, byte[]> tokens)
        {
            var sid = sch.All(DrmSpi.Scope).SelectMany(s => s.All(DrmSpi.ServiceScope)).Select(Sid).FirstOrDefault(s => s != null); if (sid == null) return false;
            var changed = false;
            foreach (var pn in sch.All(DrmSpi.Programme))
            {
                var sidAttr = pn.Attr(0x81); if (sidAttr == null || sidAttr.Length != 3) continue; var id = sidAttr[0] << 16 | sidAttr[1] << 8 | sidAttr[2];
                if (!_programmes.TryGetValue((sid.Value, id), out var p)) { if (_programmes.Count > 20000) continue; _programmes[(sid.Value, id)] = p = new DrmEpgProgramme { Sid = sid.Value, ShortId = id }; changed = true; }
                string name = DrmSpi.CData(pn.Kid(DrmSpi.MediumName), tokens); if (name.Length == 0) name = DrmSpi.CData(pn.Kid(DrmSpi.LongName), tokens); if (name.Length == 0) name = DrmSpi.CData(pn.Kid(DrmSpi.ShortName), tokens);
                if (name.Length > 0 && name != p.Name) { p.Name = name; changed = true; }
                var md = pn.All(DrmSpi.MediaDescription).FirstOrDefault();
                if (md != null)
                {
                    var d = DrmSpi.CData(md.Kid(DrmSpi.LongDescription), tokens); if (d.Length == 0) d = DrmSpi.CData(md.Kid(DrmSpi.ShortDescription), tokens);
                    if (d.Length > 0 && d != p.Description) { p.Description = d; changed = true; }
                }
                var loc = pn.Kid(DrmSpi.Location); var tm = loc?.Kid(DrmSpi.Time);
                if (tm != null && DrmSpi.TryTime(tm.Attr(0x80), out var start, out var lto))
                {
                    var dur = tm.Attr(0x81); var secs = dur != null && dur.Length >= 2 ? dur[0] << 8 | dur[1] : 0;
                    if (p.Start != start || p.DurationSeconds != secs) changed = true;
                    p.Start = start; p.LocalOffsetMinutes = lto; p.DurationSeconds = secs;
                }
            }
            return changed;
        }
    }
}
