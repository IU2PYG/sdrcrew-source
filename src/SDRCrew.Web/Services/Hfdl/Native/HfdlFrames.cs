using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SDRCrew.Web.Services.Hfdl.Native
{
    /// <summary>A ground station of the HFDL network (the system table: identifier, position, the frequencies it can use, highest first).</summary>
    public sealed record HfdlStation(int Id, string Name, double Lat, double Lon, double[] FrequenciesKHz);

    /// <summary>The HFDL system table in the libconfig form of the ARINC ground station list (data/hfdl_systable.conf).</summary>
    public static class HfdlSystable
    {
        private static readonly Dictionary<int, HfdlStation> Stations = new();
        public static int Version { get; private set; }
        public static bool Loaded => Stations.Count > 0;

        public static HfdlStation? Get(int id) => Stations.TryGetValue(id, out var s) ? s : null;
        public static string NameOf(int id) => Get(id)?.Name ?? $"GS {id}";

        public static void LoadDefault()
        {
            if (Loaded) return;
            foreach (var p in new[] { Path.Combine(AppContext.BaseDirectory, "data", "hfdl_systable.conf") })
                if (File.Exists(p)) { try { Parse(File.ReadAllText(p)); } catch { } }
        }

        public static void Parse(string text)
        {
            Stations.Clear();
            var v = Regex.Match(text, @"version\s*=\s*(\d+)"); if (v.Success) Version = int.Parse(v.Groups[1].Value);
            foreach (Match m in Regex.Matches(text, @"\{\s*id\s*=\s*(\d+);\s*lat\s*=\s*(-?[\d.]+);\s*lon\s*=\s*(-?[\d.]+);\s*frequencies\s*=\s*\(([^)]*)\);\s*name\s*=\s*""([^""]*)"";\s*\}", RegexOptions.Singleline))
            {
                var f = m.Groups[4].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                var id = int.Parse(m.Groups[1].Value);
                Stations[id] = new HfdlStation(id, m.Groups[5].Value, double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture), f);
            }
        }
    }

    /// <summary>One link layer data unit found in a burst.</summary>
    public sealed class HfdlLpdu
    {
        public int Type; public string TypeName = ""; public byte[] Bytes = Array.Empty<byte>(); public bool CrcOk;
        public int AircraftId = -1;
        /// <summary>From a logon / logoff LPDU, or from an earlier logon confirm of the same aircraft: the 24 bit ICAO address as hex.</summary>
        public string Icao = "";
        /// <summary>The network layer PDU inside a data LPDU (performance data, frequency data, enveloped ACARS...), when there is one.</summary>
        public string HfnpduType = "";
        public string FlightId = "";
        public double? Latitude, Longitude;
        public int? UtcSeconds;
        public SDRCrew.Web.Services.Acars.AcarsMessage? Acars;
        public string Detail = "";
    }

    /// <summary>What a burst contained, read from the octets that came out of the physical layer.</summary>
    public sealed class HfdlFrame
    {
        public string Kind = "";                       // "SPDU", "MPDU"
        public bool Uplink;
        public int GroundStationId = -1;
        public List<int> AircraftIds = new();
        public List<HfdlLpdu> Lpdus = new();
        public string Summary = "";
        public int? UtcSync;
        public int ChangeNote; public int TdmaFrame; public int SystemTableVersion;
        public List<(int GsId, string Name, double[] Active)> GroundStations = new();
    }

    public static class HfdlFrames
    {
        public static string LpduTypeName(int t) => t switch
        {
            0x0D => "Unnumbered data", 0x1D => "Unnumbered acknowledged data", 0x2F => "Logon denied", 0x3F => "Logoff request", 0x4F => "Logon resume", 0x5F => "Logon resume confirm",
            0x8F => "Logon request", 0x9F => "Logon confirm", 0xBF => "Logon request (DLS)",
            _ => (t & 0x0F) == 0x0F ? "Logon/logoff 0x" + t.ToString("X2") : "Data LPDU 0x" + t.ToString("X2"),
        };

        /// <summary>Reads the octets of a burst: a squitter (SPDU) or a message PDU (MPDU) whose check sequences are right; null when neither is found.</summary>
        public static HfdlFrame? Parse(byte[] o)
        {
            HfdlSystable.LoadDefault();
            if (o.Length >= HfdlPdu.SpduLength && (o[0] & 1) == 0 && HfdlCrc.Check(o.AsSpan(0, HfdlPdu.SpduLength))) return ParseSpdu(o);
            if (o.Length >= 8 && (o[0] & 1) == 1) return ParseMpdu(o);
            return null;
        }

        private static HfdlFrame ParseSpdu(byte[] o)
        {
            var f = new HfdlFrame { Kind = "SPDU", Uplink = true, GroundStationId = o[1] & 0x7F, UtcSync = (o[1] >> 7) & 1, ChangeNote = (o[0] >> 6) & 3 };
            f.TdmaFrame = o[2] | ((o[3] & 0x0F) << 8); f.SystemTableVersion = o[53] | ((o[54] & 0x0F) << 8);
            void Gs(int id, int bitmap)
            {
                var st = HfdlSystable.Get(id); var act = new List<double>();
                if (st != null) for (var i = 0; i < st.FrequenciesKHz.Length && i < 20; i++) if ((bitmap >> i & 1) != 0) act.Add(st.FrequenciesKHz[i]);
                f.GroundStations.Add((id, HfdlSystable.NameOf(id), act.ToArray()));
            }
            Gs(f.GroundStationId, (o[54] >> 4) | (o[55] << 4) | (o[56] << 12));
            var id2 = o[57] & 0x7F; if (id2 != 0) Gs(id2, o[58] | (o[59] << 8) | ((o[60] & 0xF) << 16));
            var id3 = (o[60] >> 4) | ((o[61] & 7) << 4); if (id3 != 0) Gs(id3, (o[61] >> 4) | (o[62] << 4) | (o[63] << 12));
            var note = f.ChangeNote switch { 1 => " · channel going down", 2 => " · frequency change announced", 3 => " · ground station going down", _ => "" };
            f.Summary = string.Join(" · ", f.GroundStations.Select(g => g.Active.Length > 0 ? $"{g.Name} ({string.Join("/", g.Active.Select(a => a.ToString("0", CultureInfo.InvariantCulture)))} kHz)" : g.Name)) + note;
            return f;
        }

        // aircraft id -> ICAO address, learnt from logon confirms (the id alone is only unique on one ground station)
        private static readonly Dictionary<int, string> IcaoById = new();

        // the three octets of an address go out with their bits in the reverse order of the rest of the frame (checked against dumphfdl on the Riverhead recording: AA E1 F1 on the wire is read as 55 87 8F here)
        private static int Rev(byte x) { var r = 0; for (var i = 0; i < 8; i++) if ((x >> i & 1) != 0) r |= 0x80 >> i; return r; }
        private static string IcaoHex(byte[] b, int at) => ((Rev(b[at]) << 16) | (Rev(b[at + 1]) << 8) | Rev(b[at + 2])).ToString("X6");

        private static double Coordinate(int c20) { var r = (c20 & 0x80000) != 0 ? c20 - 0x100000 : c20; return r * 180.0 / 0x7FFFF; }

        /// <summary>The content of one link layer data unit (type octet ... before the FCS): logon / logoff address, or the network layer PDU of a data unit.</summary>
        public static void ParseLpduContent(HfdlLpdu l, int gsId, int aircraftId, DateTime now)
        {
            var b = l.Bytes; var n = b.Length - 2; if (n < 1 || !l.CrcOk) return;
            var hs = 1;                                                       // where the network layer PDU begins: after the type, and after the address of a logon / logoff
            switch (l.Type)
            {
                case 0x8F: case 0xBF: case 0x4F: if (n < 4) return; l.Icao = IcaoHex(b, 1); hs = 4; break;   // a logon request also carries the frequency data PDU: flight, position
                case 0x2F: case 0x3F: if (n < 5) return; l.Icao = IcaoHex(b, 1); hs = 5; break;
                case 0x9F: case 0x5F:
                    if (n < 8) return; l.Icao = IcaoHex(b, 1); l.AircraftId = b[4]; lock (IcaoById) IcaoById[(gsId << 8) | b[4]] = l.Icao; hs = 8; break;
                case 0x0D: case 0x1D: break;
                default: return;
            }
            if (l.Icao.Length == 0 && aircraftId >= 0) lock (IcaoById) if (IcaoById.TryGetValue((gsId << 8) | aircraftId, out var known)) l.Icao = known;
            if (n <= hs) return;
            var h = b.AsSpan(hs, n - hs).ToArray(); if (h.Length < 2 || h[0] != 0xFF) return;
            switch (h[1])
            {
                case 0xD1 when h.Length >= 47:
                    l.HfnpduType = "Performance data"; l.FlightId = System.Text.Encoding.ASCII.GetString(h, 2, 6).Trim(' ', ' ');
                    l.Latitude = Coordinate(h[8] | h[9] << 8 | (h[10] & 0xF) << 16); l.Longitude = Coordinate((h[10] & 0xF0) >> 4 | h[11] << 4 | h[12] << 12);
                    l.UtcSeconds = 2 * (h[13] | h[14] << 8); break;
                case 0xD5 when h.Length >= 15:
                    l.HfnpduType = "Frequency data"; l.FlightId = System.Text.Encoding.ASCII.GetString(h, 2, 6).Trim(' ', ' ');
                    l.Latitude = Coordinate(h[8] | h[9] << 8 | (h[10] & 0xF) << 16); l.Longitude = Coordinate((h[10] & 0xF0) >> 4 | h[11] << 4 | h[12] << 12);
                    l.UtcSeconds = 2 * (h[13] | h[14] << 8); break;
                case 0xD0: l.HfnpduType = "System table (partial)"; break;
                case 0xD2: l.HfnpduType = "System table request"; break;
                case 0xDE: l.HfnpduType = "Delayed echo"; break;
                case 0xFF:
                {
                    l.HfnpduType = "Enveloped data"; var start = 2;
                    // the ACARS block may be introduced by a 01 as in VDL Mode 2
                    if (h.Length > 3 && h[2] == 0x01) start = 3;
                    var a = Vdl.Native.VdlAvlc.ParseAcars(h, start, now, 0);
                    if (a != null) { l.Acars = a; l.FlightId = a.FlightId ?? ""; }
                    break;
                }
            }
            if (l.UtcSeconds is { } sec) l.Detail = $"{sec / 3600:00}:{sec % 3600 / 60:00}:{sec % 60:00} UTC";
        }

        private static HfdlFrame? ParseMpdu(byte[] o)
        {
            var f = new HfdlFrame { Kind = "MPDU" };
            var down = (o[0] & 2) != 0; f.Uplink = !down;
            var lens = new List<int>(); int hdr;
            if (down)
            {
                var cnt = (o[0] >> 2) & 0xF; hdr = 6 + cnt;                   // six octets, then the length of each LPDU less one
                if (o.Length < hdr + 2) return null;
                f.GroundStationId = o[1] & 0x7F; f.AircraftIds.Add(o[2]);
                for (var i = 0; i < cnt; i++) lens.Add(o[6 + i] + 1);
            }
            else
            {
                var acn = ((o[0] & 0x70) >> 4) + 1; f.GroundStationId = o[1] & 0x7F; var p = 2;
                for (var a = 0; a < acn; a++)
                {
                    if (p + 2 > o.Length) return null;
                    f.AircraftIds.Add(o[p]); var cnt = o[p + 1] >> 4; p += 2;
                    if (p + cnt > o.Length) return null;
                    for (var i = 0; i < cnt; i++) lens.Add(o[p + i] + 1);
                    p += cnt;
                }
                hdr = p;
            }
            if (o.Length < hdr + 2 || !HfdlCrc.Check(o.AsSpan(0, hdr + 2))) return null;
            var at = hdr + 2;
            foreach (var l in lens)
            {
                if (at + l > o.Length || l < 3) break;
                var b = o.AsSpan(at, l).ToArray(); at += l;
                var lp = new HfdlLpdu { Type = b[0], TypeName = LpduTypeName(b[0]), Bytes = b, CrcOk = HfdlCrc.Check(b) };
                var acn = f.Uplink ? f.AircraftIds.FirstOrDefault(-1) : f.AircraftIds.FirstOrDefault(-1);
                ParseLpduContent(lp, f.GroundStationId, acn, DateTime.Now);
                // FANS-1/A ADS-C reports travel inside the ACARS text and carry the position of the aircraft (as in dumphfdl)
                if (lp.Acars != null && !lp.Latitude.HasValue && Vdl.Native.Arinc622.Parse(lp.Acars.Text, f.Uplink) is { Latitude: { } alat, Longitude: { } alon } ads) { lp.Latitude = alat; lp.Longitude = alon; lp.Detail = ads.Summary; }
                if (lp.Latitude is > 90 or < -90) { lp.Latitude = null; lp.Longitude = null; }        // an aircraft without a fix sends all ones (180, 180): that is no position
                f.Lpdus.Add(lp);
            }
            var types = f.Lpdus.Select(l => l.TypeName).Distinct().ToList();
            f.Summary = (f.Lpdus.Count == 0 ? "MPDU" : string.Join(", ", types)) + (f.Lpdus.Any(l => !l.CrcOk) ? " (a CRC error)" : "");
            return f;
        }
    }
}
