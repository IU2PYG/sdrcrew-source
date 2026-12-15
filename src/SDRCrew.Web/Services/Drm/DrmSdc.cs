using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>Audio description of one service (SDC data entity 9).</summary>
    internal sealed class DrmAudioInfo
    {
        public int ShortId, StreamId;
        public int Coding;                  // 0 AAC, 1 Opus (not in the standard), 3 xHE-AAC
        public bool Sbr, TextFlag, EnhancementFlag; public int Mode;        // 0 mono, 1 parametric stereo, 2 stereo
        public int SampleRateHz; public int Surround; public byte[] Config = Array.Empty<byte>();
        public string CodingName => Coding switch { 0 => "AAC", 1 => "Opus", 3 => "xHE-AAC", _ => "?" };
        public override string ToString() => $"service {ShortId}: {CodingName}{(Sbr ? "+SBR" : "")} {(Mode switch { 0 => "mono", 1 => "parametric stereo", 2 => "stereo", _ => "?" })} {SampleRateHz} Hz, stream {StreamId}{(TextFlag ? ", text" : "")}";
    }

    /// <summary>Data application of a service (SDC data entity 5): the stream it travels on, packet mode parameters and, for the DAB application domain, the user application type (0x002 slideshow, 0x44A Journaline...).</summary>
    internal readonly record struct DrmDataApp(int shortId, int stream, bool packet, int packetLen, int packetId, int domain, int userApp)
    {
        public const int Slideshow = 0x002, Journaline = 0x44A, Bws = 0x003, Epg = 0x007;
        public bool IsJournaline => domain == 1 && userApp == Journaline;
        public bool IsEpg => domain == 1 && userApp == Epg;
        public string Name => domain == 1 ? userApp switch { Slideshow => "slideshow", Journaline => "Journaline", Bws => "broadcast website", Epg => "EPG", _ => "app 0x" + userApp.ToString("X3") } : "domain " + domain;
    }

    public sealed record DrmAltFreq(int Khz, bool Synchronous, bool Restricted, bool Regional, int Region = 0, int Schedule = 0);

    /// <summary>Schedule (type 4): days (bit 6 = Monday ... bit 0 = Sunday), start in minutes since midnight UTC, duration in minutes (may exceed a day).</summary>
    public sealed record DrmSchedule(int Id, int DayMask, int StartMinute, int DurationMinutes)
    {
        public string Days { get { var n = new[] { "Lun", "Mar", "Mer", "Gio", "Ven", "Sab", "Dom" }; var l = new List<string>(); for (var i = 0; i < 7; i++) if ((DayMask >> (6 - i) & 1) != 0) l.Add(n[i]); return string.Join(",", l); } }
        public override string ToString() => $"{Id}: {Days} {StartMinute / 60:00}:{StartMinute % 60:00} UTC, {DurationMinutes / 60}h{DurationMinutes % 60:00}";
    }

    /// <summary>Geographic area of a region (types 7 and 13): south-west corner and extent to the north and east, degrees; plus CIRAF zones (type 7, optional).</summary>
    public sealed record DrmRegionArea(int Id, double South, double West, double NorthExtent, double EastExtent, string CirafZones = "")
    {
        public override string ToString() => $"{Id}: {South:0.##}..{South + NorthExtent:0.##}N, {West:0.##}..{West + EastExtent:0.##}E" + (CirafZones.Length > 0 ? ", CIRAF " + CirafZones : "");
    }

    /// <summary>Announcement support (type 6): which services of the multiplex (short id mask, bit 3 = id 3) it applies to, where the programme comes from, which types are supported and which are active now.</summary>
    public sealed record DrmAnnouncement(int ShortIdMask, bool Elsewhere, int Ref, int Support, int Switching)
    {
        public static readonly string[] Names = { "Travel", "News flash", "Weather flash", "Warning/Alarm", "Warning/Alarm test" };
        private static string List(int f) { var l = new List<string>(); for (var i = 0; i < Names.Length; i++) if ((f >> i & 1) != 0) l.Add(Names[i]); return string.Join(", ", l); }
        public string SupportedText => List(Support); public string ActiveText => List(Switching);
        public override string ToString() => $"services {Convert.ToString(ShortIdMask, 2).PadLeft(4, '0')}: {SupportedText}{(Switching != 0 ? " [ACTIVE: " + ActiveText + "]" : "")}";
    }

    /// <summary>Service linking (type 15, extension 0): services carrying the same (hard link) or related (soft link) content; LSN is the linkage set number, Ids the DAB/RDS/DRM identifiers in hex.</summary>
    public sealed record DrmServiceLink(int Lsn, bool Active, bool Hard, bool International, int IdKind, bool DataFlag, string Ids)
    {
        public string Kind => IdKind switch { 0 => "DAB", 1 => "RDS", 3 => "DRM/AMSS", _ => "?" };
    }

    /// <summary>Other services (type 11): the same or an alternative programme on another service id or broadcast system (DRM, AM, FM, DAB), with its frequencies.</summary>
    public sealed record DrmOtherService(bool ForAnnouncement, int Ref, bool SameService, int SystemId, long OtherId, int Region, int Schedule, string Frequencies)
    {
        public string System => SystemId switch { 0 => "DRM", 1 => "AMSS", 2 => "AM", 3 or 4 or 5 => "FM", 6 or 7 or 8 => "FM (Asia)", 9 or 10 or 11 => "DAB", _ => "?" };
    }

    /// <summary>What a valid SDC block says (ES 201 980 6.4): multiplex description, labels, audio and data parameters, time.</summary>
    internal sealed class DrmSdcInfo
    {
        public int AfsIndex;
        public int ProtectionA, ProtectionB;                                    // protection levels of the two MSC parts
        public bool Hierarchical; public int HierProtection, HierBytes;       // hierarchical MSC modes: stream 0 sits in the hierarchical frame (very strongly protected)
        public readonly List<(int lenA, int lenB)> Streams = new();            // bytes per stream and part, per multiplex frame
        public readonly Dictionary<int, string> Labels = new();
        public readonly Dictionary<int, DrmAudioInfo> Audio = new();
        public readonly Dictionary<int, string> LanguageCountry = new();
        public readonly List<DrmDataApp> DataApps = new();
        public DateTime? UtcTime;
        /// <summary>Alternative frequencies of this multiplex (entity type 3), kHz, base layer only; Restricted = only some services, Regional = valid only in some area or at some times.</summary>
        public readonly List<DrmAltFreq> AltFreqs = new();
        public readonly List<DrmSchedule> Schedules = new();
        public readonly List<DrmRegionArea> Regions = new();
        public readonly List<DrmAnnouncement> Announcements = new();
        public readonly List<DrmOtherService> OtherServices = new();
        public readonly List<DrmServiceLink> ServiceLinks = new();
        /// <summary>Adds an announcement entry, replacing one that differs only in the (changing) switching flags.</summary>
        public void AddAnnouncement(DrmAnnouncement a) { var i = Announcements.FindIndex(x => x.ShortIdMask == a.ShortIdMask && x.Elsewhere == a.Elsewhere && x.Ref == a.Ref && x.Support == a.Support); if (i >= 0) Announcements[i] = a; else Announcements.Add(a); }
        public override string ToString() => $"AFS {AfsIndex}, protection {ProtectionA}/{ProtectionB}, streams [{string.Join(", ", Streams.ConvertAll(s => $"{s.lenA}+{s.lenB}"))}], labels [{string.Join(", ", Labels)}], audio [{string.Join("; ", Audio.Values)}]{(UtcTime != null ? ", UTC " + UtcTime : "")}";
    }

    /// <summary>The SDC channel: the 4-QAM cells of the superframe's first frame -> Viterbi (rate 1/2) -> energy dispersal -> CRC-16 -> data entities.</summary>
    internal static class DrmSdc
    {
        /// <summary>Decodes an SDC block made of 4-QAM cells (equalised, times the conjugate channel); the number of cells is the one of the cell map.</summary>
        public static bool TryDecode4Qam(Complex[] cells, out DrmSdcInfo? info, double[]? weights = null, bool hierarchical = false)
        {
            info = null; var n = cells.Length;
            if (n < 20) return false;
            var m = DrmMlcTables.PuncturingPatterns[DrmMlcTables.CodRateCombSDC4SM][0] * ((2 * n - 12) / DrmMlcTables.PuncturingPatterns[DrmMlcTables.CodRateCombSDC4SM][1]);
            var steps = DrmCoding.PunctureSteps(0, m, 0, DrmMlcTables.CodRateCombSDC4SM, false, 0, n, 0);
            var llr = new double[2 * n]; for (var i = 0; i < n; i++) { var w = weights != null ? weights[i] : 1.0; llr[2 * i] = cells[i].Real * w; llr[2 * i + 1] = cells[i].Imaginary * w; }
            var table = DrmCoding.InterleaverTable(2 * n, 21); var d = new double[2 * n]; for (var i = 0; i < 2 * n; i++) d[table[i]] = llr[i];
            var bits = DrmCoding.Viterbi(d, steps, out _);
            DrmCoding.Disperse(bits);
            return Check(bits, out info, hierarchical);
        }

        /// <summary>Same for a 16-QAM SDC (two levels, rates 1/3 and 2/3).</summary>
        public static bool TryDecode16Qam(Complex[] cells, out DrmSdcInfo? info, double[]? weights = null, bool hierarchical = false)
        {
            info = null; if (cells.Length < 40) return false;
            var w = weights ?? new double[cells.Length]; if (weights == null) Array.Fill(w, 1.0);
            var bits = DrmMlcSm.Decode(cells, w, DrmMlcSm.MakeSdc16Layout(cells.Length));
            return Check(bits, out info, hierarchical);
        }

        /// <summary>CRC-16 over the AFS index (as a byte) and the data field, then the data entities.</summary>
        internal static bool Check(byte[] bits, out DrmSdcInfo? info, bool hierarchical = false)
        {
            info = null; var m = bits.Length; var dataBytes = (m - 20) / 8; if (dataBytes < 1) return false;
            var buf = new byte[4 + 4 + dataBytes * 8]; Array.Copy(bits, 0, buf, 4, 4 + dataBytes * 8);       // four zero bits + AFS nibble = first byte
            var crc = DrmCoding.Crc(buf, buf.Length, 16); uint got = 0; var p = 4 + dataBytes * 8; for (var i = 0; i < 16; i++) got = got << 1 | bits[p + i];
            if (crc != got) return false;
            info = Parse(bits, 20 + dataBytes * 8, hierarchical); return true;
        }

        private sealed class Bits
        {
            private readonly byte[] _b; public int Pos; public Bits(byte[] b) { _b = b; }
            public int Get(int n) { var v = 0; for (var i = 0; i < n; i++) v = v << 1 | (Pos < _b.Length ? _b[Pos] : 0); return v; }
            public int Read(int n) { var v = 0; for (var i = 0; i < n; i++) v = v << 1 | (Pos < _b.Length ? _b[Pos++] : 0); return v; }
        }

        private static int Signed(int v, int bits) => (v & 1 << bits - 1) != 0 ? v - (1 << bits) : v;

        /// <summary>Frequency of a type 11 list in the unit of the target system: DRM/AM kHz (DRM with the x10 multiplier bit), FM from 87.5 MHz (or 76.0 MHz in Asia) in 100 kHz steps, DAB channel from its code.</summary>
        internal static string FormatFreq(int system, int v)
        {
            if (system == 0) return ((v & 0x7FFF) * ((v >> 15 & 1) == 1 ? 10 : 1)) + " kHz";
            if (system is 1 or 2) return (v & 0x7FFF) + " kHz";
            if (system is 3 or 4 or 5) return (87.5 + 0.1 * v).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MHz";
            if (system is 6 or 7 or 8) return (76.0 + 0.1 * v).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MHz";
            if (v >= 64 && v <= 95) return "DAB " + (5 + (v - 64) / 4) + (char)('A' + (v - 64) % 4);
            if (v >= 96 && v <= 101) return "DAB 13" + (char)('A' + v - 96);
            return "DAB ?" + v;
        }

        private static DrmSdcInfo Parse(byte[] bits, int usefulBits, bool hierarchical = false)
        {
            var r = new Bits(bits); var info = new DrmSdcInfo { AfsIndex = r.Read(4), Hierarchical = hierarchical }; var consumed = 4; var withoutCrc = usefulBits - 16;
            while (consumed < withoutCrc)
            {
                var len = r.Read(7); if (len == 0) break;
                r.Read(1);                                  // version flag
                var type = r.Read(4); var entityBits = len * 8 + 4; var end = r.Pos + entityBits;
                if (end > bits.Length) break;
                switch (type)
                {
                    case 0:
                    {
                        info.ProtectionA = r.Read(2); info.ProtectionB = r.Read(2); var streams = len / 3;
                        for (var i = 0; i < streams; i++)
                        {
                            if (i == 0 && hierarchical) { info.HierProtection = r.Read(2); r.Read(10); info.HierBytes = r.Read(12); info.Streams.Add((0, 0)); continue; }   // stream 0 lives in the hierarchical frame
                            var a = r.Read(12); var b = r.Read(12); info.Streams.Add((a, b));
                        }
                        break;
                    }
                    case 1:
                    {
                        var id = r.Read(2); r.Read(2); var sb = new byte[Math.Min(len, 64)]; for (var i = 0; i < sb.Length; i++) sb[i] = (byte)r.Read(8);
                        info.Labels[id] = Encoding.UTF8.GetString(sb).TrimEnd('\0'); break;
                    }
                    case 3:
                    {
                        var sync = r.Read(1) == 1; var enh = r.Read(1) == 1; var restr = r.Read(1) == 1; var reg = r.Read(1) == 1; var left = len;
                        var mask = 0xF; var region = 0; var sched = 0;
                        if (restr) { mask = r.Read(4); if (r.Read(4) != 0) break; left--; }
                        if (reg) { region = r.Read(4); sched = r.Read(4); left--; }
                        if (left < 0 || left % 2 != 0 || enh) break;
                        for (var i = 0; i < left / 2; i++)
                        {
                            var mult = r.Read(1) == 1 ? 10 : 1; var khz = r.Read(15) * mult;          // multiplier 1: 10 kHz steps (robustness mode E)
                            if (khz > 0 && !info.AltFreqs.Exists(a => a.Khz == khz)) info.AltFreqs.Add(new DrmAltFreq(khz, sync, mask != 0xF, region != 0 || sched != 0, region, sched));
                        }
                        break;
                    }
                    case 4:
                    {
                        if (len != 4) break;
                        var s = new DrmSchedule(r.Read(4), r.Read(7), r.Read(11), r.Read(14));
                        if (s.Id != 0 && s.DayMask != 0 && s.StartMinute < 1440 && s.DurationMinutes >= 1 && !info.Schedules.Contains(s)) info.Schedules.Add(s);
                        break;
                    }
                    case 6:
                    {
                        if (len != 3) break;
                        var mask = r.Read(4); var elsewhere = r.Read(1) == 1; var rf = r.Read(2); r.Read(1); var sup = r.Read(10); var sw = r.Read(10);
                        info.AddAnnouncement(new DrmAnnouncement(mask, elsewhere, rf, sup, sw)); break;
                    }
                    case 7:
                    {
                        if (len < 4 || len > 20) break;
                        var id = r.Read(4); var lat = Signed(r.Read(8), 8); var lon = Signed(r.Read(9), 9); var latExt = r.Read(7); var lonExt = r.Read(8);
                        var zones = new List<int>(); for (var i = 0; i < len - 4; i++) zones.Add(r.Read(8));
                        var a = new DrmRegionArea(id, lat, lon, latExt, lonExt, string.Join(",", zones));
                        if (id != 0 && !info.Regions.Contains(a)) info.Regions.Add(a);
                        break;
                    }
                    case 11:
                    {
                        var forAnn = r.Read(1) == 1; var rf = r.Read(2); var hasRs = r.Read(1) == 1; var same = r.Read(1) == 1; r.Read(2); var sys = r.Read(5);
                        if (sys > 11) break;
                        var region = 0; var sched = 0; if (hasRs) { region = r.Read(4); sched = r.Read(4); }
                        var idBits = sys switch { 0 or 1 or 3 or 6 or 9 => 24, 4 or 7 or 10 => 16, 11 => 32, _ => 0 };
                        long other = -1; if (idBits > 0) { other = 0; for (var i = 0; i < idBits; i += 8) other = other << 8 | (uint)r.Read(8); }
                        var fbits = sys <= 2 ? 16 : 8; var left = end - r.Pos; var n = left / fbits; var fs = new List<string>();
                        for (var i = 0; i < n; i++) fs.Add(FormatFreq(sys, r.Read(fbits)));
                        var os = new DrmOtherService(forAnn, rf, same, sys, other, region, sched, string.Join(", ", fs));
                        if (!info.OtherServices.Contains(os)) info.OtherServices.Add(os);
                        break;
                    }
                    case 15:
                    {
                        if (len < 2 || r.Read(4) != 0) break;                          // only extension 0 (service linking) is defined
                        var hasIds = r.Read(1) == 1; var la = r.Read(1) == 1; var hard = r.Read(1) == 1; var ils = r.Read(1) == 1; var lsn = r.Read(12);
                        var kind = 0; var data = false; var ids = new List<string>();
                        if (hasIds)
                        {
                            r.Read(1); kind = r.Read(2); data = r.Read(1) == 1; var n = r.Read(4);
                            var idBitsN = kind == 3 ? 24 : kind == 1 ? (ils ? 24 : 16) : data ? 32 : ils ? 24 : 16;
                            for (var i = 0; i < n && r.Pos + idBitsN <= end; i++) ids.Add(r.Read(idBitsN).ToString(idBitsN == 32 ? "X8" : idBitsN == 24 ? "X6" : "X4"));
                        }
                        var l = new DrmServiceLink(lsn, la, hard, ils, kind, data, string.Join(",", ids));
                        if (lsn != 0 && !info.ServiceLinks.Contains(l)) info.ServiceLinks.Add(l);
                        break;
                    }
                    case 13:
                    {
                        var id = r.Read(4); var m = (len * 8 + 4 - 4) / 48;
                        for (var i = 0; i < m && i < 16; i++)
                        {
                            r.Read(1); var lat = Signed(r.Read(12), 12) / 16.0; var lon = Signed(r.Read(13), 13) / 16.0; var le = r.Read(11) / 16.0; var oe = r.Read(11) / 16.0;
                            var a = new DrmRegionArea(id, lat, lon, le, oe); if (id != 0 && !info.Regions.Contains(a)) info.Regions.Add(a);
                        }
                        break;
                    }
                    case 5:
                    {
                        var id = r.Read(2); var stream = r.Read(2); var packet = r.Read(1) == 1; var plen = 0; var pid = 0; var domain = 0;
                        if (packet) { r.Read(1); pid = r.Read(2); r.Read(1); domain = r.Read(3); plen = r.Read(8); } else { r.Read(1); domain = r.Read(3); r.Read(3); }
                        var app = r.Pos + 16 <= end ? r.Read(16) & 0x7FF : 0;
                        info.DataApps.Add(new DrmDataApp(id, stream, packet, plen, pid, domain, app)); break;
                    }
                    case 8:
                    {
                        if (len < 3 || len > 4) break;
                        var mjd = r.Read(17); var h = r.Read(5); var mi = r.Read(6);
                        try { info.UtcTime = new DateTime(1858, 11, 17, 0, 0, 0, DateTimeKind.Utc).AddDays(mjd).AddHours(h).AddMinutes(mi); } catch { }
                        break;
                    }
                    case 9:
                    {
                        if (len < 2) break;
                        var a = new DrmAudioInfo { ShortId = r.Read(2), StreamId = r.Read(2), Coding = r.Read(2), Sbr = r.Read(1) == 1, Mode = r.Read(2) };
                        var asr = r.Read(3);
                        a.SampleRateHz = a.Coding == 3 ? asr switch { 0 => 9600, 1 => 12000, 2 => 16000, 3 => 19200, 4 => 24000, 5 => 32000, 6 => 38400, _ => 48000 } : asr switch { 1 => 12000, 3 => 24000, 5 => 48000, _ => 0 };
                        a.TextFlag = r.Read(1) == 1; a.EnhancementFlag = r.Read(1) == 1; a.Surround = r.Read(3); r.Read(2); r.Read(1);
                        if (a.Coding == 3) { a.Config = new byte[len - 2]; for (var i = 0; i < a.Config.Length; i++) a.Config[i] = (byte)r.Read(8); }
                        info.Audio[a.ShortId] = a; break;
                    }
                    case 12:
                    {
                        if (len != 5) break;
                        var id = r.Read(2); r.Read(2); var sb = new char[5]; for (var i = 0; i < 5; i++) sb[i] = (char)r.Read(8);
                        info.LanguageCountry[id] = new string(sb, 0, 3) + "/" + new string(sb, 3, 2); break;
                    }
                }
                r.Pos = end; consumed += 12 + entityBits;
            }
            return info;
        }
    }
}
