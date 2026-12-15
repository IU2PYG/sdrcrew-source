using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SDRCrew.Web.Services.Vdl.Native
{
    /// <summary>
    /// ARINC 622 wrapper of the FANS-1/A applications carried in ACARS text ("GGGGGGG.IMI.RRRRRRR" + hex + CRC) and the ADS-C reports inside it.
    /// The wrapper and the ADS-C field layouts follow the open description in libacars (MIT licence, Tomasz Lemiech), which is also the source of the test examples.
    /// </summary>
    public static class Arinc622
    {
        public sealed class Result
        {
            public string Imi = "", GroundAddress = "", AircraftAddress = ""; public bool CrcOk; public byte[] Binary = Array.Empty<byte>();
            public Dictionary<string, object?> Tree = new(); public string Summary = ""; public VdlKind Kind = VdlKind.Other;
            public double? Latitude, Longitude; public int? AltitudeFt;
        }

        private static readonly string[] Imis = { "AT1", "CR1", "CC1", "DR1", "ADS", "DIS" };

        /// <summary>Looks for a FANS-1/A message in ACARS text; null when the text is not one.</summary>
        public static Result? Parse(string text, bool uplink)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var t = text; if (t.StartsWith('#')) { var sp = t.IndexOf(' '); if (sp < 0) return null; t = t[(sp + 1)..]; }   // the sublabel and MFI of an H1 message
            if (t.StartsWith('/')) t = t[1..];
            var at = -1; string imi = "";
            foreach (var i in Imis) { var k = t.IndexOf("." + i, StringComparison.Ordinal); if (k >= 0 && (at < 0 || k < at)) { at = k; imi = i; } }
            if (at != 7 && at != 4) return null;
            var gs = t[..at]; if (!gs.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c))) return null;
            var payload = t[(at + 1)..];                                   // IMI, aircraft address (7 characters), hex data, CRC
            if (payload.Length < 3 + 7 + 4) return null;
            var r = new Result { Imi = imi, GroundAddress = gs, AircraftAddress = payload.Substring(3, 7).TrimStart('.') };
            var hex = payload[10..].Trim(); if (hex.Length % 2 == 1) hex = hex[..^1];
            byte[] bin;
            try { bin = Convert.FromHexString(hex); } catch { return null; }
            if (bin.Length < 2) return null;
            var all = System.Text.Encoding.ASCII.GetBytes(payload[..10]).Concat(bin).ToArray();
            r.CrcOk = Crc(all) == 0x1D0F; r.Binary = bin[..^2];
            r.Tree["msg_type"] = imi switch { "AT1" => "FANS-1/A CPDLC message", "CR1" => "FANS-1/A CPDLC connect request", "CC1" => "FANS-1/A CPDLC connect confirm", "DR1" => "FANS-1/A CPDLC disconnect request", "ADS" => "ADS-C message", _ => "ADS-C disconnect request" };
            r.Tree["crc_ok"] = r.CrcOk; r.Tree["ground_address"] = gs; r.Tree["aircraft_address"] = r.AircraftAddress;
            r.Summary = (string)r.Tree["msg_type"]!;
            if (imi == "ADS" || imi == "DIS") { r.Kind = VdlKind.AdsC; AdsC(r, uplink); }
            else
            {
                r.Kind = VdlKind.Cpdlc; r.Tree["data_hex"] = Convert.ToHexString(r.Binary);
                var fans = FansCpdlc.Default;
                if (fans != null && r.Binary.Length > 0)
                {
                    try
                    {
                        var v = fans.Decode(r.Binary, uplink);
                        r.Tree["cpdlc"] = fans.Describe(v, uplink); var el = fans.ElementTexts(v, uplink);
                        r.Summary = "CPDLC " + (uplink ? "uplink" : "downlink") + ": " + string.Join("; ", el);
                    }
                    catch (Exception ex) { r.Tree["cpdlc_error"] = "not decodable (" + ex.Message + ")"; }
                }
            }
            return r;
        }

        /// <summary>CRC-16 CCITT (polynomial 0x1021, most significant bit first, initial value 0xFFFF); a block followed by its own CRC leaves 0x1D0F.</summary>
        public static ushort Crc(byte[] data)
        {
            uint crc = 0xFFFF;
            foreach (var b in data) { crc ^= (uint)b << 8; for (var i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x1021) & 0xFFFF : (crc << 1) & 0xFFFF; }
            return (ushort)crc;
        }

        // ---- ADS-C field formats ----

        private static int Signed(uint v, int bits) { var s = 32 - bits; return (int)(v << s) >> s; }
        private static double Coord(uint c) => (180.0 - 90.0 / Math.Pow(2, 19)) * Signed(c, 21) / 0xFFFFF;
        private static int Altitude(uint a) => Signed(a, 16) * 4;
        private static double Heading(uint h) { var r = (180.0 - 90.0 / Math.Pow(2, 10)) * Signed(h, 12) / 0x7FF; return r < 0 ? r + 360 : r; }
        private static double WindDir(uint w) { var r = (180.0 - 90.0 / Math.Pow(2, 7)) * Signed(w, 9) / 0xFF; return r < 0 ? r + 360 : r; }
        private static double Temperature(uint t) => (512.0 - 256.0 / Math.Pow(2, 10)) * Signed(t, 12) / 0x7FF;

        private sealed class Bits
        {
            private readonly byte[] _b; private int _pos;
            public Bits(byte[] b, int at, int len) { _b = b.AsSpan(at, len).ToArray(); }
            public uint Read(int n) { uint v = 0; for (var i = 0; i < n; i++) { v = (v << 1) | (uint)((_b[_pos >> 3] >> (7 - (_pos & 7))) & 1); _pos++; } return v; }
        }

        private static string Pos(double lat, double lon) => $"{lat.ToString("0.0000000", CultureInfo.InvariantCulture)}, {lon.ToString("0.0000000", CultureInfo.InvariantCulture)}";

        private static void AdsC(Result res, bool uplink)
        {
            var d = res.Tree; var groups = new List<object?>(); d["groups"] = groups;
            var b = res.Binary; var p = 0;
            if (res.Imi == "DIS") { if (b.Length >= 1) groups.Add(new Dictionary<string, object?> { ["tag"] = "Reason", ["code"] = b[0] }); res.Summary = "ADS-C disconnect request"; return; }
            var names = new List<string>();
            while (p < b.Length)
            {
                var tag = b[p++]; var g = new Dictionary<string, object?> { ["tag_id"] = tag }; groups.Add(g);
                if (uplink) { g["note"] = "uplink contract groups are not decoded"; g["data_hex"] = Convert.ToHexString(b.AsSpan(p - 1)); break; }
                int need; string name;
                switch (tag)
                {
                    case 3: name = "Acknowledgement"; need = 1; if (p + need > b.Length) goto bad; g["contract_request_number"] = b[p]; break;
                    case 4: name = "Negative acknowledgement"; need = 2; if (p + need > b.Length) goto bad; g["contract_request_number"] = b[p]; g["reason"] = b[p + 1]; if (b[p + 1] is 1 or 2 or 7 && p + 2 < b.Length) need = 3; break;
                    case 6: name = "Cancel emergency mode"; need = 0; break;
                    case 7: case 9: case 10: case 18: case 19: case 20:
                        name = tag switch { 7 => "Basic report", 9 => "Emergency basic report", 10 => "Lateral deviation change event", 18 => "Vertical rate change event", 19 => "Altitude range event", _ => "Waypoint change event" };
                        need = 10; if (p + need > b.Length) goto bad;
                        var bs = new Bits(b, p, need);
                        var lat = Coord(bs.Read(21)); var lon = Coord(bs.Read(21)); var alt = Altitude(bs.Read(16)); var ts = bs.Read(15) * 0.125; var fl = bs.Read(7);
                        g["lat"] = lat; g["lon"] = lon; g["altitude_ft"] = alt; g["time_s_past_hour"] = ts; g["position_accuracy_code"] = (int)((fl >> 1) & 7); g["nav_unit_redundancy_ok"] = (fl & 1) == 0; g["tcas_ok"] = ((fl >> 4) & 1) == 0;
                        g["position"] = Pos(lat, lon); g["time"] = $"{(int)ts / 3600:00}:{(int)ts % 3600 / 60:00}:{ts % 60:00.000}".Replace(',', '.');
                        res.Latitude ??= lat; res.Longitude ??= lon; res.AltitudeFt ??= alt; break;
                    case 12:
                        name = "Flight ID data"; need = 6; if (p + need > b.Length) goto bad;
                        var fb = new Bits(b, p, need); var id = new char[8];
                        for (var i = 0; i < 8; i++) { var v = (int)fb.Read(6); if ((v & 0x20) == 0) v += 0x40; id[i] = (char)v; }
                        g["flight_id"] = new string(id).Trim(); break;
                    case 13:
                        name = "Predicted route"; need = 17; if (p + need > b.Length) goto bad;
                        var rb = new Bits(b, p, need);
                        g["next_waypoint"] = Pos(Coord(rb.Read(21)), Coord(rb.Read(21))); g["next_altitude_ft"] = Altitude(rb.Read(16)); g["next_eta_s"] = (int)rb.Read(14);
                        g["next_plus_one_waypoint"] = Pos(Coord(rb.Read(21)), Coord(rb.Read(21))); g["next_plus_one_altitude_ft"] = Altitude(rb.Read(16)); break;
                    case 14: case 15:
                        name = tag == 14 ? "Earth reference data" : "Air reference data"; need = 5; if (p + need > b.Length) goto bad;
                        var eb = new Bits(b, p, need); var inv = eb.Read(1); var hd = Heading(eb.Read(12)); var spd = eb.Read(13);
                        var vs = Signed(eb.Read(12), 12) * 16;
                        if (tag == 14) { g["true_track_deg"] = inv == 1 ? null : hd; g["ground_speed_kt"] = spd / 2.0; }
                        else { g["true_heading_deg"] = inv == 1 ? null : hd; g["mach"] = spd * 0.0005; }
                        g["vertical_speed_ft_min"] = vs; break;
                    case 16:
                        name = "Meteo data"; need = 4; if (p + need > b.Length) goto bad;
                        var mb = new Bits(b, p, need); var ws = mb.Read(9) / 2.0; var wi = mb.Read(1); var wd = WindDir(mb.Read(9));
                        g["wind_speed_kt"] = ws; g["wind_direction_deg"] = wi == 1 ? null : wd; g["temperature_c"] = Temperature(mb.Read(12)); break;
                    case 17:
                        name = "Airframe ID"; need = 3; if (p + need > b.Length) goto bad; g["icao_address"] = Convert.ToHexString(b.AsSpan(p, 3)); break;
                    case 22:
                        name = "Intermediate projection"; need = 8; if (p + need > b.Length) goto bad;
                        var ib = new Bits(b, p, need); g["distance_nm"] = ib.Read(16) / 8.0; var ti = ib.Read(1); var tr = Heading(ib.Read(12)); g["track_deg"] = ti == 1 ? null : tr; g["altitude_ft"] = Altitude(ib.Read(16)); g["eta_s"] = (int)ib.Read(14); break;
                    case 23:
                        name = "Fixed projection"; need = 9; if (p + need > b.Length) goto bad;
                        var fp = new Bits(b, p, need); g["position"] = Pos(Coord(fp.Read(21)), Coord(fp.Read(21))); g["altitude_ft"] = Altitude(fp.Read(16)); g["eta_s"] = (int)fp.Read(14); break;
                    default: g["note"] = "unknown group"; g["data_hex"] = Convert.ToHexString(b.AsSpan(p)); names.Add("tag " + tag); p = b.Length; continue;
                }
                g["name"] = name; names.Add(name); p += need; continue;
            bad: g["error"] = "truncated"; break;
            }
            if (res.Latitude is { } la && res.Longitude is { } lo) res.Summary = "ADS-C " + (names.Count > 0 ? names[0] : "") + " · " + Pos(la, lo) + (res.AltitudeFt is { } a ? " · " + a + " ft" : "");
            else res.Summary = "ADS-C " + string.Join(", ", names);
        }
    }
}
