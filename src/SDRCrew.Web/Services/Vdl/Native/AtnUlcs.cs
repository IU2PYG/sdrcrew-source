using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Vdl.Native
{
    /// <summary>
    /// The ATN upper layers of VDL Mode 2 (ICAO Doc 9705): the user data of an X.224 data unit is either a short session PDU (connect / accept / refuse) or
    /// "fully encoded data" (presentation), carrying an ACSE APDU (association) or an application PDU (context management CM, CPDLC in protected mode).
    /// All of it is ASN.1 unaligned PER, decoded with the type table built from the ICAO reference definitions (data/atn_cpdlc.json).
    /// </summary>
    public static class AtnUlcs
    {
        public sealed class Result
        {
            public Dictionary<string, object?> Tree = new(); public string Summary = ""; public VdlKind Kind = VdlKind.DataLink;
        }

        private static readonly Dictionary<int, string> Spdu = new() { [0xE8] = "Short Connect", [0xF0] = "Short Accept", [0xD8] = "Short Accept Continue", [0xE0] = "Short Refuse", [0xA0] = "Short Refuse Continue" };

        public static Result? Parse(byte[] u, bool uplink)
        {
            var atn = FansCpdlc.Atn; if (atn == null || u.Length == 0) return null;
            var res = new Result();
            try
            {
                if ((u[0] & 0x80) != 0)
                {
                    var id = u[0] & 0xF8; if (!Spdu.ContainsKey(id) || (u[0] & 4) != 0) return null;
                    res.Tree["session"] = Spdu[id]; res.Summary = Spdu[id];
                    if (u.Length < 3 || (u[1] & 3) != 2) return res;
                    Acse(atn, u[2..], uplink, res); return res;
                }
                var fed = atn.DecodeAs(u, "Fully-encoded-data", out _);
                var pdv = fed.Items.FirstOrDefault(); if (pdv == null) return null;
                var ctx = pdv.Items.FirstOrDefault(i => i.Name == "presentation-context-identifier")?.Number ?? 0;
                var data = pdv.Items.FirstOrDefault(i => i.Name == "presentation-data-values")?.Items.FirstOrDefault(i => i.Bytes != null)?.Bytes;
                if (data == null) return null;
                res.Tree["presentation_context"] = ctx == 1 ? "ACSE" : ctx == 3 ? "user ASE" : ctx.ToString();
                if (ctx == 1) Acse(atn, data, uplink, res);
                else { res.Summary = "ATN data"; Application(atn, data, uplink, -1, res); }
                return res;
            }
            catch (FormatException) { return null; }
        }

        private static void Acse(FansCpdlc atn, byte[] data, bool uplink, Result res)
        {
            var apdu = atn.DecodeAs(data, "ACSE-apdu", out _);
            var kind = apdu.ChoiceName ?? "?";
            res.Tree["acse"] = kind switch { "aarq" => "Association request", "aare" => "Association response", "rlrq" => "Release request", "rlre" => "Release response", "abrt" => "Abort", _ => kind };
            res.Summary = (string)res.Tree["acse"]!;
            var body = apdu.Items.FirstOrDefault(); if (body == null) return;
            var ae = -1;
            var q = body.Items.FirstOrDefault(i => i.Name == "calling-AE-qualifier")?.Items.FirstOrDefault(); if (q != null && q.Number is { } n) ae = (int)n;
            var ui = body.Items.FirstOrDefault(i => i.Name == "user-information");
            var payload = ui?.Items.FirstOrDefault(i => i.Name == "encoding")?.Items.FirstOrDefault(i => i.Bytes != null)?.Bytes;
            if (payload != null) Application(atn, payload, uplink, ae, res);
        }

        // the application PDU: try the types this direction can carry and keep the first that decodes without leaving more than padding
        private static void Application(FansCpdlc atn, byte[] data, bool uplink, int ae, Result res)
        {
            var candidates = uplink ? new[] { ("ProtectedGroundPDUs", 22), ("CMGroundMessage", 1) } : new[] { ("ProtectedAircraftPDUs", 22), ("CMAircraftMessage", 1) };
            foreach (var (type, app) in candidates)
            {
                if (ae >= 0 && ae != app) continue;
                if (!atn.HasType(type)) continue;
                PerValue v; int left;
                try { v = atn.DecodeAs(data, type, out left); } catch (FormatException) { continue; }
                if (left >= 8) continue;
                if (app == 22)
                {
                    res.Kind = VdlKind.Cpdlc; res.Tree["application"] = "CPDLC (protected mode)";
                    var elements = new List<string>(); var lines = new List<string>();
                    var send = v.Items.FirstOrDefault();                                            // the chosen PDU
                    var msg = send == null ? null : Find(send, "protectedMessage");
                    if (send != null && send.Kind == "SEQUENCE" || send?.Kind == "CHOICE") lines.AddRange(atn.Dump(v));
                    if (msg?.Bytes != null)
                    {
                        try
                        {
                            var inner = atn.DecodeAs(msg.Bytes, uplink ? "ATCUplinkMessage" : "ATCDownlinkMessage", out _);
                            lines = atn.Dump(inner);
                            foreach (var el in All(inner, uplink ? "ATCUplinkMsgElementId" : "ATCDownlinkMsgElementId")) elements.Add(atn.ElementLine(el, uplink));
                        }
                        catch (FormatException ex) { res.Tree["cpdlc_error"] = "message not decodable (" + ex.Message + ")"; }
                    }
                    res.Tree["cpdlc"] = lines;
                    res.Summary = "CPDLC " + (uplink ? "uplink" : "downlink") + (elements.Count > 0 ? ": " + string.Join("; ", elements) : " (" + (v.ChoiceName ?? "") + ")");
                }
                else
                {
                    res.Tree["application"] = "Context management"; res.Tree["cm"] = atn.Dump(v);
                    res.Summary = "CM " + (v.ChoiceName ?? "");
                }
                return;
            }
        }

        private static PerValue? Find(PerValue v, string name)
        {
            if (v.Name == name) return v;
            foreach (var c in v.Items) if (Find(c, name) is { } f) return f;
            return null;
        }

        private static IEnumerable<PerValue> All(PerValue v, string type)
        {
            if (v.Type == type) { yield return v; yield break; }
            foreach (var c in v.Items) foreach (var x in All(c, type)) yield return x;
        }
    }
}
