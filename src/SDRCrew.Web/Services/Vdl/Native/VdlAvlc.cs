using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using SDRCrew.Web.Services.Acars;

namespace SDRCrew.Web.Services.Vdl.Native
{
    /// <summary>
    /// Reads one AVLC frame (the octets between the flags, FCS already checked and removed): the two 4-octet addresses, the control field and, for an information
    /// frame that carries one, the ACARS block. CPDLC, ADS-C and the X.25 network layer are not decoded: such frames are reported as data link frames with their octets.
    /// </summary>
    public static class VdlAvlc
    {
        private static readonly string[] TypeNames = { "reserved", "Aircraft", "reserved", "reserved", "Ground station", "Ground station", "reserved", "All stations" };
        private static readonly string[] SNames = { "Receive Ready", "Receive not Ready", "Reject", "Selective Reject" };

        /// <summary>One address: the 28 bits are the upper seven bits of four octets, first sent first, which read backwards give the 24 bit address, a 3 bit type and a status bit.</summary>
        public static (uint Addr, int Type, int Status) ParseAddress(ReadOnlySpan<byte> b)
        {
            uint v = (uint)((b[0] >> 1) | (b[1] << 6) | (b[2] << 13) | ((b[3] & 0xFE) << 20));
            uint r = 0; for (var i = 0; i < 28; i++) if ((v >> i & 1) != 0) r |= 1u << (27 - i);
            return (r & 0xFFFFFF, (int)(r >> 24) & 7, (int)(r >> 27) & 1);
        }

        public static string UName(int m) => m switch { 0x00 => "UI", 0x03 => "DM", 0x10 => "DISC", 0x18 => "UA", 0x21 => "FRMR", 0x2B => "XID", 0x38 => "TEST", _ => "(0x" + m.ToString("x2") + ")" };

        /// <summary>The ACARS block that follows FF FF 01 (mode, address, ack, label, block id, optional STX text ETX/ETB); null when it is too short.</summary>
        public static AcarsMessage? ParseAcars(byte[] p, int at, DateTime time, double mhz)
        {
            var n = p.Length - at; if (n < 12) return null;
            string Ch(int from, int count) { var sb = new StringBuilder(); for (var i = from; i < from + count; i++) sb.Append((char)(p[at + i] & 0x7F)); return sb.ToString(); }
            var label = Ch(9, 2); if (label.Length == 2 && label[1] == 0x7F) label = label[..1] + "d";
            var blockId = (char)(p[at + 11] & 0x7F); var ack = (char)(p[at + 8] & 0x7F);
            var text = ""; string? msgNo = null, flight = null; var end = true;
            if (n > 12 && (p[at + 12] & 0x7F) == 0x02)
            {
                // the end marker is one of the last few octets (ETX 03 or ETB 17, then perhaps the block check and a 7F)
                var stop = p.Length; var found = -1;
                for (var i = p.Length - 1; i >= Math.Max(at + 13, p.Length - 5); i--) { var c = p[i] & 0x7F; if (c == 0x03 || c == 0x17) { found = i; end = c == 0x03; break; } }
                if (found >= 0) stop = found;
                text = Ch(13, stop - at - 13);
                if (blockId >= '0' && blockId <= '9' && text.Length >= 10) { msgNo = text[..4]; flight = text.Substring(4, 6).Trim(); text = text[10..]; }
            }
            return new AcarsMessage
            {
                Time = time, FrequencyMHz = mhz, Mode = (char)(p[at] & 0x7F), Registration = Ch(1, 7).TrimStart('.'), Ack = ack == 0x15 ? '!' : ack, Label = label, BlockId = blockId,
                Text = text, MessageNumber = msgNo, FlightId = flight, EndOfMessage = end,
            };
        }

        public static VdlMessage? Parse(byte[] o, DateTime time, double mhz, double? sigDbfs = null, double? noiseDbfs = null)
        {
            if (o.Length < 9) return null;
            var dst = ParseAddress(o.AsSpan(0, 4)); var src = ParseAddress(o.AsSpan(4, 4)); var lcf = o[8];
            string AddrText((uint Addr, int Type, int Status) a) => a.Addr.ToString("X6");
            var srcAircraft = src.Type == 1;
            var srcStatus = srcAircraft ? (dst.Status == 1 ? "On ground" : "Airborne") : "";
            string frameType, cmd; var info = 9;
            if ((lcf & 1) == 0) { frameType = "I"; cmd = "Data"; }
            else if ((lcf & 3) == 1) { frameType = "S"; cmd = SNames[(lcf >> 2) & 3]; }
            else { frameType = "U"; cmd = UName((lcf >> 2) & 0x3B); }

            var kind = VdlKind.Other; AcarsMessage? acars = null; var d0 = new Dictionary<string, object?>(); var netSummary = "";
            if (frameType == "I")
            {
                if (o.Length > 12 && o[9] == 0xFF && o[10] == 0xFF && o[11] == 0x01) { acars = ParseAcars(o, 12, time, mhz); kind = acars != null ? VdlKind.Acars : VdlKind.DataLink; if (acars != null && Arinc622.Parse(acars.Text, src.Type != 1) is { } ar) { kind = ar.Kind; d0["arinc622"] = ar.Tree; netSummary = ar.Summary; } }
                else
                {
                    kind = VdlKind.DataLink;
                    var net = VdlNetwork.Parse(o[info..], src.Addr, dst.Addr, src.Type == 4 || src.Type == 5, time);
                    foreach (var kv in net.Tree) d0[kv.Key] = kv.Value;
                    netSummary = net.Summary;
                    foreach (var td in net.Transport)
                    {
                        var atn = AtnUlcs.Parse(td.Data, src.Type == 4 || src.Type == 5);
                        if (atn == null) continue;
                        d0["atn"] = atn.Tree; netSummary = atn.Summary; if (atn.Kind == VdlKind.Cpdlc) kind = VdlKind.Cpdlc;
                    }
                }
            }
            else if (frameType == "S") kind = VdlKind.Acknowledge; else kind = VdlKind.Link;

            var d = new Dictionary<string, object?>
            {
                ["src"] = new Dictionary<string, object?> { ["addr"] = AddrText(src), ["type"] = TypeNames[src.Type], ["status"] = srcStatus.Length > 0 ? srcStatus : null },
                ["dst"] = new Dictionary<string, object?> { ["addr"] = AddrText(dst), ["type"] = TypeNames[dst.Type] },
                ["cr"] = src.Status == 1 ? "Response" : "Command",
                ["frame_type"] = frameType, ["cmd"] = cmd,
            };
            foreach (var kv in d0) d[kv.Key] = kv.Value;
            if (netSummary.Length > 0) { d["cmd"] = netSummary; cmd = netSummary; }
            if (frameType == "I") { d["sseq"] = (lcf >> 1) & 7; d["rseq"] = (lcf >> 5) & 7; d["poll"] = (lcf >> 4) & 1; }
            else { d["poll"] = (lcf >> 4) & 1; if (frameType == "S") d["rseq"] = (lcf >> 5) & 7; }
            if (acars != null)
                d["acars"] = new Dictionary<string, object?> { ["mode"] = acars.Mode.ToString(), ["reg"] = acars.Registration, ["ack"] = acars.Ack.ToString(), ["label"] = acars.Label, ["blk_id"] = acars.BlockId.ToString(), ["msg_text"] = acars.Text, ["flight"] = acars.FlightId, ["msg_num"] = acars.MessageNumber, ["more"] = !acars.EndOfMessage };
            else if (o.Length > info && d0.Count == 0) d["info_hex"] = Convert.ToHexString(o.AsSpan(info, Math.Min(o.Length - info, 200)));
            JsonElement frame;
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(d))) frame = doc.RootElement.Clone();

            return new VdlMessage
            {
                Time = time, FrequencyMHz = mhz, SignalDbfs = sigDbfs, NoiseDbfs = noiseDbfs,
                SourceAddress = AddrText(src), SourceType = TypeNames[src.Type], SourceStatus = srcStatus,
                DestinationAddress = AddrText(dst), DestinationType = TypeNames[dst.Type],
                FrameType = frameType, Command = cmd, Kind = kind, Acars = acars, Frame = frame,
            };
        }
    }
}
