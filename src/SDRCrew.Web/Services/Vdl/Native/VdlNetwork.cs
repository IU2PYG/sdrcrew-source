using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Vdl.Native
{
    /// <summary>
    /// The network layers that ride on AVLC information frames of the ATN part of VDL Mode 2: X.25 (ISO 8208, modulo 8) with the subnetwork convergence field,
    /// CLNP (ISO 8473, full and compressed header) with reassembly of segments, ES-IS hello PDUs, IDRP route exchange headers and the X.224 transport TPDUs.
    /// Everything is returned as nested dictionaries (the detail view shows them) plus a one-line description; what lies above the transport layer is handed on as octets.
    /// </summary>
    public sealed class VdlNetwork
    {
        /// <summary>The user data of a transport data unit that is complete (all fragments in): the session / presentation / application layers start here.</summary>
        public sealed class TransportData { public byte[] Data = Array.Empty<byte>(); public uint Src, Dst; public bool Uplink; public int DstRef; }

        public Dictionary<string, object?> Tree = new();
        public string Summary = "";
        public List<TransportData> Transport = new();

        private sealed class Frag { public DateTime Start; public int NextSeq; public List<byte> Data = new(); }
        private static readonly Dictionary<string, Frag> X25Frags = new();
        private sealed class Seg { public DateTime Start; public SortedDictionary<int, byte[]> Parts = new(); public int Total; public int Last = -1; }
        private static readonly Dictionary<string, Seg> ClnpSegs = new();
        private static readonly Dictionary<string, Frag> CotpFrags = new();

        private static readonly Dictionary<int, string> X25Types = new()
        {
            [0x0B] = "Call Request", [0x0F] = "Call Accepted", [0x13] = "Clear Request", [0x17] = "Clear Confirmation", [0x01] = "Receive Ready", [0x09] = "Reject",
            [0x1B] = "Reset Request", [0x1F] = "Reset Confirmation", [0xFB] = "Restart Request", [0xFF] = "Restart Confirmation", [0xF1] = "Diagnostic",
        };

        private static readonly Dictionary<int, string> ClearCauses = new()
        {
            [0x00] = "DTE originated", [0x01] = "Number busy", [0x03] = "Invalid facility request", [0x05] = "Network congestion", [0x09] = "Remote procedure error",
            [0x0D] = "Not obtainable", [0x13] = "Local procedure error", [0x15] = "ROA out of order", [0x19] = "Reverse charging acceptance not subscribed",
            [0x21] = "Incompatible destination", [0x29] = "Fast select acceptance not subscribed", [0x39] = "Ship absent",
        };

        public static VdlNetwork Parse(byte[] info, uint src, uint dst, bool uplink, DateTime now)
        {
            var n = new VdlNetwork();
            try { n.X25(info, src, dst, uplink, now); } catch (Exception ex) { n.Tree["error"] = ex.Message; n.Summary = "X.25 (unreadable)"; }
            return n;
        }

        private static string Hex(ReadOnlySpan<byte> b) => Convert.ToHexString(b);

        // ---------------------------------------------------------------- X.25

        private static string X25Addr(ReadOnlySpan<byte> b, int nibbles)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < nibbles; i++) { var v = (i & 1) == 0 ? b[i / 2] >> 4 : b[i / 2] & 0xF; sb.Append("0123456789ABCDEF"[v]); }
            return sb.ToString();
        }

        private void X25(byte[] o, uint src, uint dst, bool uplink, DateTime now)
        {
            if (o.Length < 3) { Tree["x25"] = new Dictionary<string, object?> { ["error"] = "too short" }; Summary = "X.25 (too short)"; return; }
            var gfi = o[0] >> 4;
            if (gfi != 1) { Tree["x25"] = new Dictionary<string, object?> { ["error"] = "unsupported format identifier " + gfi, ["hex"] = Hex(o.AsSpan(0, Math.Min(o.Length, 60))) }; Summary = "X.25 (not modulo 8)"; return; }
            var lcn = ((o[0] & 0xF) << 8) | o[1]; var t = o[2];
            var x = new Dictionary<string, object?> { ["lcn"] = lcn };
            Tree["x25"] = x;
            var p = 3; byte[]? userData = null;
            if ((t & 1) == 0)
            {
                var ps = (t >> 1) & 7; var more = (t >> 4) & 1; var pr = t >> 5;
                x["type"] = "Data"; x["sseq"] = ps; x["rseq"] = pr; x["more"] = more == 1;
                var key = $"{src:X6}>{dst:X6}"; byte[] full;
                lock (X25Frags)
                {
                    if (!X25Frags.TryGetValue(key, out var fr) || now - fr.Start > TimeSpan.FromSeconds(3) || fr.NextSeq != ps) fr = X25Frags[key] = new Frag { Start = now, NextSeq = ps };
                    fr.Data.AddRange(o.AsSpan(p).ToArray()); fr.NextSeq = (ps + 1) & 7;
                    if (more == 1) { x["reassembly"] = "in progress"; Summary = "X.25 Data (fragment)"; return; }
                    full = fr.Data.ToArray(); X25Frags.Remove(key);
                    if (full.Length != o.Length - p) x["reassembly"] = "complete";
                }
                Summary = "X.25 Data"; Upper(full, src, dst, uplink, x, now); return;
            }
            var pt = t & 0x1F; if (t == 0xFB || t == 0xFF || t == 0xF1) pt = t;
            x["type"] = X25Types.TryGetValue(pt, out var name) ? name : "0x" + t.ToString("X2");
            Summary = "X.25 " + x["type"];
            switch (pt)
            {
                case 0x01: case 0x09: x["rseq"] = t >> 5; break;
                case 0x0B: case 0x0F:
                    if (p >= o.Length) return;
                    var callingLen = o[p] >> 4; var calledLen = o[p] & 0xF; p++;
                    var totalNibbles = callingLen + calledLen; var bytes = (totalNibbles + 1) / 2;
                    if (p + bytes > o.Length) return;
                    var all = X25Addr(o.AsSpan(p, bytes), totalNibbles); p += bytes;
                    x["called"] = all[..calledLen]; x["calling"] = all[calledLen..];
                    if (p < o.Length)
                    {
                        var fl = o[p++]; var end = Math.Min(o.Length, p + fl); var fac = new Dictionary<string, object?>();
                        while (p < end)
                        {
                            var code = o[p++]; var len = (code >> 6) & 3;
                            if (len < 3) len++; else if (p < end) len = o[p++];
                            if (p + len > end) break;
                            var v = o.AsSpan(p, len).ToArray(); p += len;
                            switch (code)
                            {
                                case 0x00: break;
                                case 0x01: fac["fast_select"] = (v[0] & 0x80) != 0; break;
                                case 0x42 when v.Length >= 2: fac["max_packet_size_from_called"] = 1 << v[0]; fac["max_packet_size_from_calling"] = 1 << v[1]; break;
                                case 0x43 when v.Length >= 2: fac["window_size_from_called"] = v[0]; fac["window_size_from_calling"] = v[1]; break;
                                case 0xC9: fac["called_address_extension"] = Hex(v); break;
                                default: fac["facility_0x" + code.ToString("X2")] = Hex(v); break;
                            }
                        }
                        if (fac.Count > 0) x["facilities"] = fac;
                    }
                    if (pt == 0x0B && p + 2 <= o.Length && o[p] == 0xC1)
                    {
                        var sl = o[p + 1]; if (p + 2 + sl <= o.Length && sl >= 4) { var comp = o[p + 5]; x["compression"] = ((comp & 0x40) != 0 ? "ACA " : "") + ((comp & 0x20) != 0 ? "DEFLATE " : "") + ((comp & 2) != 0 ? "LREF " : "") + ((comp & 1) != 0 ? "LREF-CAN" : "").Trim(); p += 2 + sl; }
                    }
                    else if (pt == 0x0F && p < o.Length) { x["compression_accepted"] = o[p]; p++; }
                    if (p < o.Length) userData = o[p..];
                    break;
                case 0x13: case 0x1B: case 0xFB:
                    if (p < o.Length) { var c = o[p++]; x["cause"] = c; if (pt == 0x13 && ClearCauses.TryGetValue((c & 0x80) != 0 ? 0 : c, out var cn)) x["cause_text"] = cn; }
                    if (p < o.Length) x["diagnostic"] = o[p];
                    break;
                case 0xF1: if (p < o.Length) x["diagnostic"] = o[p]; break;
            }
            if (userData != null) Upper(userData, src, dst, uplink, x, now);
        }

        // ---------------------------------------------------------------- what the X.25 packet carries

        private void Upper(byte[] u, uint src, uint dst, bool uplink, Dictionary<string, object?> parent, DateTime now)
        {
            if (u.Length == 0) return;
            var proto = u[0];
            if (proto == 0x81) Clnp(u, src, dst, uplink, parent, now);
            else if (proto == 0x82) Esis(u, parent);
            else if (proto == 0xE0) { parent["sndcf_error_report"] = new Dictionary<string, object?> { ["code"] = u.Length > 1 ? u[1] : null, ["local_ref"] = u.Length > 2 ? u[2] : null }; Summary = "SNDCF error report"; }
            else
            {
                var type = proto >> 4;
                if (type < 4 || type == 6 || type == 7 || type == 9 || type == 10) CompressedClnp(u, src, dst, uplink, parent, now);
                else { parent["unknown"] = Hex(u.AsSpan(0, Math.Min(u.Length, 80))); Summary += " (unknown payload)"; }
            }
        }

        private void Clnp(byte[] u, uint src, uint dst, bool uplink, Dictionary<string, object?> parent, DateTime now)
        {
            var c = new Dictionary<string, object?> { ["compressed"] = false }; parent["clnp"] = c;
            if (u.Length < 9) { c["error"] = "too short"; return; }
            var li = u[1]; var life = u[3] * 0.5; var fl = u[4]; var sp = (fl & 0x80) != 0; var ms = (fl & 0x40) != 0; var type = fl & 0x1F;
            // the fixed part is 9 octets (protocol id, header length, version, lifetime, flags/type, segment length, checksum); then the destination and source NSAPs
            var p = 9; var dlen = u[p++]; if (p + dlen >= u.Length) { c["error"] = "truncated"; return; }
            var dnsap = u.AsSpan(p, dlen).ToArray(); p += dlen; var slen = u[p++]; if (p + slen > u.Length) { c["error"] = "truncated"; return; }
            var snsap = u.AsSpan(p, slen).ToArray(); p += slen;
            c["dst_nsap"] = Hex(dnsap); c["src_nsap"] = Hex(snsap); c["lifetime_s"] = life; c["flags"] = $"{(sp ? "SP " : "")}{(ms ? "MS " : "")}".Trim();
            c["pdu_type"] = type switch { 0x1C => "Data", 0x1D => "Multicast Data", 0x01 => "Error Report", 0x1E => "Echo Request", 0x1F => "Echo Reply", _ => "0x" + type.ToString("X2") };
            int id = 0, off = 0, total = 0;
            if (sp && p + 6 <= u.Length) { id = (u[p] << 8) | u[p + 1]; off = (u[p + 2] << 8) | u[p + 3]; total = (u[p + 4] << 8) | u[p + 5]; p += 6; c["segmentation"] = new Dictionary<string, object?> { ["pdu_id"] = id, ["offset"] = off, ["total_length"] = total }; }
            if (li > u.Length) { c["error"] = "header longer than the PDU"; return; }
            var payload = u.AsSpan(li).ToArray();
            Summary = "CLNP " + c["pdu_type"];
            if (type != 0x1C) return;
            if (sp) { payload = Segment(src, dst, id, off, total, ms, payload, now, c); if (payload.Length == 0) return; }
            Above(payload, src, dst, uplink, c, now);
        }

        private void CompressedClnp(byte[] u, uint src, uint dst, bool uplink, Dictionary<string, object?> parent, DateTime now)
        {
            var c = new Dictionary<string, object?> { ["compressed"] = true }; parent["clnp"] = c;
            if (u.Length < 4) { c["error"] = "too short"; return; }
            var type = u[0] >> 4; var prio = u[0] & 0xF; var life = u[1] * 0.5; var exp = (u[3] & 0x80) != 0; var lref = u[3] & 0x7F;
            var derived = type == 6 || type == 7 || type == 9 || type == 10; var segPermitted = type == 1 || type == 3 || derived; var more = type == 7 || type == 10;
            var p = 4; if (exp) { if (p >= u.Length) return; lref = (lref << 8) | u[p++]; }
            c["priority"] = prio; c["lifetime_s"] = life; c["local_ref"] = lref;
            int id = 0, off = 0, total = 0;
            if (segPermitted) { if (p + 2 > u.Length) return; id = (u[p] << 8) | u[p + 1]; p += 2; c["pdu_id"] = id; }
            if (derived) { if (p + 4 > u.Length) return; off = (u[p] << 8) | u[p + 1]; total = (u[p + 2] << 8) | u[p + 3]; p += 4; c["offset"] = off; c["total_length"] = total; c["more_segments"] = more; }
            var payload = u.AsSpan(p).ToArray();
            Summary = "CLNP compressed Data";
            if (derived) { payload = Segment(src, dst, id, off, total, more, payload, now, c); if (payload.Length == 0) return; }
            Above(payload, src, dst, uplink, c, now);
        }

        private static byte[] Segment(uint src, uint dst, int id, int off, int total, bool more, byte[] data, DateTime now, Dictionary<string, object?> c)
        {
            var key = $"{src:X6}>{dst:X6}:{id}";
            lock (ClnpSegs)
            {
                foreach (var k in ClnpSegs.Where(kv => now - kv.Value.Start > TimeSpan.FromSeconds(30)).Select(kv => kv.Key).ToList()) ClnpSegs.Remove(k);
                if (!ClnpSegs.TryGetValue(key, out var s)) s = ClnpSegs[key] = new Seg { Start = now };
                s.Parts[off] = data; if (total > 0) s.Total = total;
                var have = 0; var expect = 0; var ok = true;
                foreach (var kv in s.Parts) { if (kv.Key != expect) { ok = false; break; } expect += kv.Value.Length; have = expect; }
                if (ok && s.Total > 0 && have >= s.Total)
                {
                    var all = s.Parts.Values.SelectMany(b => b).ToArray(); ClnpSegs.Remove(key); c["reassembly"] = "complete"; return all;
                }
                c["reassembly"] = "in progress"; return Array.Empty<byte>();
            }
        }

        private void Above(byte[] p, uint src, uint dst, bool uplink, Dictionary<string, object?> parent, DateTime now)
        {
            if (p.Length == 0) return;
            if (p[0] == 0x82) { Esis(p, parent); return; }
            if (p[0] == 0x85) { Idrp(p, parent); return; }
            Cotp(p, src, dst, uplink, parent, now);
        }

        // ---------------------------------------------------------------- ES-IS, IDRP

        private void Esis(byte[] p, Dictionary<string, object?> parent)
        {
            var e = new Dictionary<string, object?>(); parent["esis"] = e;
            if (p.Length < 9) { e["error"] = "too short"; return; }
            var type = p[4] & 0x1F; e["pdu_type"] = type switch { 2 => "ES Hello", 4 => "IS Hello", 6 => "Redirect", _ => "0x" + type.ToString("X2") };
            e["holding_time_s"] = (p[5] << 8) | p[6]; Summary = "ES-IS " + e["pdu_type"];
            var q = 9;
            try
            {
                if (type == 4 && q < p.Length) { var nl = p[q++]; e["network_entity_title"] = Hex(p.AsSpan(q, Math.Min(nl, p.Length - q))); }
                else if (type == 2 && q < p.Length)
                {
                    var cnt = p[q++]; var list = new List<string>();
                    for (var i = 0; i < cnt && q < p.Length; i++) { var l = p[q++]; list.Add(Hex(p.AsSpan(q, Math.Min(l, p.Length - q)))); q += l; }
                    e["nsap_addresses"] = list;
                }
            }
            catch { }
        }

        private void Idrp(byte[] p, Dictionary<string, object?> parent)
        {
            var d = new Dictionary<string, object?>(); parent["idrp"] = d;
            if (p.Length < 4) { d["error"] = "too short"; return; }
            var type = p[3]; d["length"] = (p[1] << 8) | p[2];
            d["pdu_type"] = type switch { 1 => "OPEN", 2 => "UPDATE", 3 => "ERROR", 4 => "KEEPALIVE", 5 => "CEASE", 6 => "RIB refresh", _ => "0x" + type.ToString("X2") };
            Summary = "IDRP " + d["pdu_type"];
            if (p.Length >= 12) { d["sequence"] = (long)(p[4] << 24 | p[5] << 16 | p[6] << 8 | p[7]); d["ack"] = (long)(p[8] << 24 | p[9] << 16 | p[10] << 8 | p[11]); }
            if (p.Length >= 14) { d["credit_offered"] = p[12]; d["credit_available"] = p[13]; }
        }

        // ---------------------------------------------------------------- X.224 transport

        private static readonly Dictionary<int, string> TpduNames = new()
        {
            [0xE] = "Connection Request", [0xD] = "Connection Confirm", [0x8] = "Disconnect Request", [0xC] = "Disconnect Confirm", [0xF] = "Data", [0x1] = "Expedited Data",
            [0x6] = "Acknowledgement", [0x2] = "Expedited Acknowledgement", [0x5] = "Reject", [0x7] = "Error",
        };

        private void Cotp(byte[] p, uint src, uint dst, bool uplink, Dictionary<string, object?> parent, DateTime now)
        {
            var list = new List<object?>(); parent["transport"] = list; var q = 0;
            while (q < p.Length)
            {
                var li = p[q]; if (li == 0 || q + 1 + li > p.Length) { if (q == 0) { list.Add(new Dictionary<string, object?> { ["unreadable"] = Hex(p.AsSpan(0, Math.Min(p.Length, 40))) }); } break; }
                var tpdu = p.AsSpan(q + 1, li).ToArray(); q += 1 + li;
                var code = tpdu[0] >> 4; var t = new Dictionary<string, object?> { ["type"] = TpduNames.TryGetValue(code, out var nm) ? nm : "0x" + code.ToString("X") };
                list.Add(t);
                switch (code)
                {
                    case 0xE: case 0xD: case 0x8: case 0xC:
                        if (tpdu.Length >= 5) { t["dst_ref"] = (tpdu[1] << 8) | tpdu[2]; t["src_ref"] = (tpdu[3] << 8) | tpdu[4]; }
                        if (tpdu.Length >= 6 && code != 0xC) t[code == 0x8 ? "reason" : "class_option"] = tpdu[5];
                        break;
                    case 0xF:
                        var eot = tpdu.Length > 1 && (tpdu[1] & 0x80) != 0; t["eot"] = eot; t["tpdu_nr"] = tpdu.Length > 1 ? tpdu[1] & 0x7F : 0;
                        var data = q < p.Length ? p[q..] : Array.Empty<byte>(); q = p.Length;
                        var key = $"{src:X6}>{dst:X6}";
                        lock (CotpFrags)
                        {
                            if (!CotpFrags.TryGetValue(key, out var fr) || now - fr.Start > TimeSpan.FromSeconds(30)) fr = CotpFrags[key] = new Frag { Start = now };
                            fr.Data.AddRange(data);
                            if (!eot) { t["reassembly"] = "in progress"; Summary = "Transport Data (fragment)"; break; }
                            var full = fr.Data.ToArray(); CotpFrags.Remove(key);
                            t["user_data_length"] = full.Length; t["user_data_hex"] = Hex(full.AsSpan(0, Math.Min(full.Length, 200)));
                            Transport.Add(new TransportData { Data = full, Src = src, Dst = dst, Uplink = uplink });
                        }
                        Summary = "Transport Data";
                        break;
                    default: break;
                }
                if (code != 0xF) Summary = "Transport " + t["type"];
            }
        }
    }
}
