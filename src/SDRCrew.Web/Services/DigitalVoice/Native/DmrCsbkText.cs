using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Plain-text description of the DMR control signalling blocks (CSBK): ETSI TS 102 361-2 (Tier II) and TS 102 361-4 (Tier III trunking), plus the Motorola
    /// Capacity Plus and Connect Plus and the Hytera XPT opcodes. Field positions follow DSD-neo (src/protocol/dmr/dmr_csbk.c, dmr_t3_grant.c, dmr_tiii_site.h,
    /// ISC / GPL-3.0, arancormonk); only what is received is described, nothing is followed.
    /// </summary>
    public static class DmrCsbkText
    {
        /// <summary>Bits <paramref name="start"/>..<paramref name="start"/>+<paramref name="len"/> of the 12 byte block (bit 0 is the most significant bit of byte 0).</summary>
        public static int Bits(byte[] b, int start, int len)
        {
            var v = 0;
            for (var i = 0; i < len; i++) v = (v << 1) | ((b[(start + i) >> 3] >> (7 - ((start + i) & 7))) & 1);
            return v;
        }

        /// <summary>The names of the Tier III channel grants, opcodes 48 to 56.</summary>
        public static string GrantName(int opcode) => opcode switch
        {
            48 => "Private Voice Channel Grant (PV_GRANT)",
            49 => "Talkgroup Voice Channel Grant (TV_GRANT)",
            50 => "Broadcast Voice Channel Grant (BTV_GRANT)",
            51 => "Private Data Channel Grant: Single Item (PD_GRANT)",
            52 => "Talkgroup Data Channel Grant: Single Item (TD_GRANT)",
            53 => "Duplex Private Voice Channel Grant (PV_GRANT_DX)",
            54 => "Duplex Private Data Channel Grant (PD_GRANT_DX)",
            55 => "Private Data Channel Grant: Multi Item (PD_GRANT)",
            56 => "Talkgroup Data Channel Grant: Multi Item (TD_GRANT)",
            _ => "Unknown CSBK",
        };

        /// <summary>A Tier III system identity code: MODEL in the top two bits, then NET and SITE whose widths the model sets (TS 102 361-4 table 6.5). Shown as the radio programming shows it (raw + 1).</summary>
        public static string SystemCode(int syscode)
        {
            var model = (syscode >> 12) & 3; var siteBits = model switch { 0 => 3, 1 => 5, 2 => 8, _ => 10 };
            var site = syscode & ((1 << siteBits) - 1); var net = (syscode & 0xFFF) >> siteBits;
            return $"{new[] { "Tiny", "Small", "Large", "Huge" }[model]} network {net + 1} site {site + 1} (code {syscode:X4})";
        }

        static string Time(byte[] b, int s) => $"{Bits(b, s, 5):00}:{Bits(b, s + 5, 6):00}:{Bits(b, s + 11, 6):00}";

        /// <summary>One line describing the CSBK <paramref name="b"/> (12 bytes: flags and opcode, feature set, 8 bytes of content, CRC) and the target / source it carries, when it has any.</summary>
        public static (string Text, int? Target, int? Source) Describe(byte[] b)
        {
            var opcode = b[0] & 0x3F; var fid = b[1]; var lastBlock = (b[0] & 0x80) != 0;
            int Addr(int bit) => Bits(b, bit, 24);
            var s = new StringBuilder();
            int? tgt = null, src = null;
            if (fid == 0x06) return ConnectPlus(b, opcode);
            if (fid == 0x10) return CapacityPlus(b, opcode);
            if (fid == 0x68 && opcode is 0x0A or 0x0B) return Xpt(b, opcode);
            if (fid != 0) return ($"manufacturer CSBK (feature set {fid:X2}, opcode {opcode:X2})", null, null);

            switch (opcode)
            {
                case 4: tgt = Addr(32); src = Addr(56); return ("Unit to unit voice service request", tgt, src);
                case 5: tgt = Addr(32); src = Addr(56); return ("Unit to unit voice service answer response", tgt, src);
                case 7: return ("Channel timing", null, null);
                // NACK_Rsp: the source comes first (TS 102 361-2 table 7.6)
                case 38: src = Addr(32); tgt = Addr(56); return ($"Negative acknowledgement response, {(Bits(b, 17, 1) != 0 ? "from a radio" : "from the base station")}, service {Bits(b, 18, 6):X2}, reason {Bits(b, 24, 8):X2}", tgt, src);
                case 25: return CAloha(b, lastBlock);
                case 28:
                {
                    var svc = Bits(b, 28, 4); var group = Bits(b, 25, 1) != 0; var flag = Bits(b, 23, 1) != 0; tgt = Addr(32); src = Addr(56);
                    var kind = svc switch
                    {
                        0 or 1 => "voice call", 2 or 3 => "packet data call", 4 or 5 => "short data call (UDT)", 6 => "short data polling", 7 => "status transport", 8 => "call diversion", 9 => "call answer",
                        10 => "full duplex voice call", 11 => "full duplex packet data call", 13 => Supplementary(src.Value, flag), 14 => Registration(src.Value, flag), 15 => "cancel call", _ => "reserved service",
                    };
                    var challenge = svc == 14 && !flag && src.Value <= 0xFFFCDF && src.Value != 0xFFFECA;
                    return ($"Service request C_AHOY, {(group ? "group" : "private")}, {kind}" + (challenge ? $", authentication challenge {src:X6}" : ""), tgt, challenge ? null : src);
                }
                case 30: return ("C_ACKVIT (acknowledgement / authorisation)", null, null);
                case 31: return ("C_RAND (random access)", null, null);
                case 32 or 33 or 34 or 35:
                {
                    var name = opcode switch { 32 => "C_ACKD (from the control channel)", 33 => "C_ACKU (to the control channel)", 34 => "P_ACKD (from the traffic channel)", _ => "P_ACKU (to the traffic channel)" };
                    tgt = Addr(32); src = Addr(56); var reason = Bits(b, 23, 8);
                    return ($"{name}, response {Bits(b, 16, 7):X2}, reason {reason:X2}", tgt, src);
                }
                case 40: return CBcast(b);
                case 42:
                    tgt = Addr(32); src = Addr(56); var mk = Bits(b, 28, 3);
                    return ($"P_MAINT {(mk == 0 ? "disconnect" : "kind " + mk.ToString("X2"))}", tgt, src);
                case 46:
                    tgt = Addr(32); src = Addr(56);
                    return ($"P_CLEAR (clear the traffic channel), {(Bits(b, 31, 1) != 0 ? "talkgroup" : "private")}", tgt, src);
                case 47:
                {
                    tgt = Addr(32); src = Addr(56);
                    var kind = Bits(b, 28, 3) switch { 0 => "disable the target's PTT", 1 => "enable the target's PTT", 2 => "call hang time", 3 => "enable the PTT of one radio", _ => "reserved" };
                    return ($"P_PROTECT, {(Bits(b, 31, 1) != 0 ? "group" : "private")}, {kind}", tgt, src);
                }
                case 57:
                    return ($"C_MOVE (the control channel asks a radio to move), channel {Bits(b, 44, 12)}", Addr(56), null);
                case 61:
                {
                    var data = Bits(b, 16, 1) != 0; var group = Bits(b, 17, 1) != 0; tgt = Addr(32); src = Addr(56);
                    return ($"Preamble, {(group ? "group" : "individual")} {(data ? "data" : "CSBK")}, {Bits(b, 24, 8)} blocks follow", tgt, src);
                }
                case >= 48 and <= 56:
                {
                    var group = opcode is 49 or 50 or 52 or 56; var duplex = opcode is 53 or 54; var swap = duplex && Bits(b, 31, 1) != 0;
                    var t = Addr(32); var sr = Addr(56); var lpcn = Bits(b, 16, 12);
                    var ch = lpcn == 0xFFF ? "absolute channel" : lpcn == 0 ? "no channel" : $"channel {lpcn}";
                    s.Append($"{GrantName(opcode)}, {ch}, slot {Bits(b, 28, 1) + 1}");
                    if (Bits(b, 30, 1) != 0) s.Append(", emergency");
                    return (s.ToString(), swap ? sr : t, swap ? t : sr);
                }
            }
            return ($"CSBK opcode 0x{opcode:X2}", null, null);
        }

        static string Supplementary(int source, bool flag)
            => source == 0xFFFECC ? (flag ? "revive a radio" : "stun a radio") : source == 0xFFFECF && !flag ? "kill a radio" : "supplementary service";

        static string Registration(int source, bool flag)
            => flag ? (source == 0xFFFED7 ? "talkgroup subscription list request" : "registration") : source == 0xFFFECA ? "radio check" : "authentication / radio check";

        static (string, int?, int?) CAloha(byte[] b, bool lastBlock)
        {
            if (!lastBlock) return ("C_ALOHA without the last block flag, ignored", null, null);
            var par = Bits(b, 54, 2); var target = Bits(b, 56, 24);
            var s = new StringBuilder($"Control channel announcement C_ALOHA, {SystemCode(Bits(b, 40, 14))}, partition {(par switch { 1 => "A", 2 => "B", 3 => "AB", _ => "reserved" })}");
            s.Append($", protocol version {Bits(b, 19, 3)}");
            if (Bits(b, 35, 1) != 0) s.Append(", registration required");
            if (Bits(b, 24, 5) != 0) s.Append($", mask {Bits(b, 24, 5):X2}");
            return (s.ToString(), target != 0 ? target : null, null);
        }

        static (string, int?, int?) CBcast(byte[] b)
        {
            var t = Bits(b, 16, 5);
            switch (t)
            {
                case 0:
                {
                    var c1 = Bits(b, 56, 12); var c2 = Bits(b, 68, 12);
                    string One(int n, int cc, int flag) => $"channel {n} (colour code {cc}) {(flag != 0 ? "withdrawn" : "announced")}";
                    return ($"Announce / withdraw control channels: {One(c1, Bits(b, 25, 4), Bits(b, 33, 1))}; {One(c2, Bits(b, 29, 4), Bits(b, 34, 1))}", null, null);
                }
                case 1:
                    return ($"Call timers: emergency {Bits(b, 21, 9)}, packet {Bits(b, 30, 5)}, MS to MS {Bits(b, 56, 12)}, line {Bits(b, 68, 12)}", null, null);
                case 2 or 6:
                {
                    var name = t == 2 ? "Vote now advice" : "Adjacent site";
                    var chan = Bits(b, 68, 12);
                    return ($"{name}: {SystemCode(Bits(b, 21, 14))}, {(Bits(b, 56, 1) == 0 ? "no connection information" : Bits(b, 57, 1) != 0 ? "online" : "offline")}, channel {(chan == 0 ? "none" : chan == 0xFFF ? "absolute" : chan.ToString())}", null, null);
                }
                case 3:
                {
                    var day = Bits(b, 21, 5); var mon = Bits(b, 26, 4); var off = Bits(b, 30, 4); var neg = Bits(b, 34, 1) != 0;
                    var s = new StringBuilder("Local time: ");
                    if (day != 0 && mon != 0) s.Append($"{day}.{mon} ");
                    s.Append($"{Time(b, 56)} UTC");
                    if (off != 15) s.Append($", offset {(neg ? "-" : "+")}{off} h");
                    return (s.ToString(), null, null);
                }
                case 4:
                    return ($"Mass registration, window {Bits(b, 26, 4):X}, mask {Bits(b, 30, 5):X2}", Bits(b, 56, 24), null);
                case 5:
                    return ($"Channel to frequency relation, channel {Bits(b, 68, 12)}", null, null);
                case 7:
                    return ($"General site parameters: {(Bits(b, 57, 1) != 0 ? "hibernating, " : "")}registration {(Bits(b, 72, 1) != 0 ? "without" : "with")} talkgroup list", null, null);
                default:
                    return ($"Announcement type {t:X2}", null, null);
            }
        }

        // Motorola Connect Plus
        static (string, int?, int?) ConnectPlus(byte[] b, int opcode)
        {
            int A(int i) => (b[i] << 16) | (b[i + 1] << 8) | b[i + 2];
            switch (opcode)
            {
                case 0x01:
                {
                    var n = Enumerable.Range(2, 5).Select(i => b[i] & 0x3F).Where(x => x != 0).ToList();
                    return ("Connect Plus adjacent sites: " + (n.Count == 0 ? "none listed" : string.Join(", ", n)), null, null);
                }
                case 0x03:
                {
                    var opt = b[9]; var kind = opt == 2 ? "group voice" : opt == 3 ? "private voice" : $"voice ({opt:X2})";
                    return ($"Connect Plus {kind} grant, channel {b[8] >> 4}, slot {((b[8] >> 3) & 1) + 1}", A(5), A(2));
                }
                case 0x06: return ($"Connect Plus data channel grant, channel {b[5] >> 4}, slot {((b[5] >> 3) & 1) + 1}", A(2), null);
                case 0x0C: return ("Connect Plus slot termination", A(2), null);
            }
            return ($"Connect Plus CSBK 0x{opcode:X2}", null, null);
        }

        // Motorola Capacity Plus
        static (string, int?, int?) CapacityPlus(byte[] b, int opcode)
        {
            switch (opcode)
            {
                case 0x3B:
                {
                    var s = new StringBuilder($"Capacity Plus site {Bits(b, 25, 4)}, adjacent sites:");
                    for (var i = 0; i < 6; i++) { var site = Bits(b, 32 + 8 * i, 4); if (site != 0) s.Append($" site {site} rest channel {Bits(b, 36 + 8 * i, 4)};"); }
                    return (s.ToString(), null, null);
                }
                case 0x3A: return ("Capacity Plus CSBK 0x3A", null, null);
                case 0x3E:
                {
                    var fl = Bits(b, 16, 2); var rest = Bits(b, 19, 5);
                    var part = fl switch { 0 => "appended block", 1 => "final block", 2 => "initial block", _ => "single block" };
                    return ($"Capacity Plus channel status ({part}), timeslot {Bits(b, 18, 1) + 1}, rest channel {(rest == 0 ? "none" : "LSN " + rest)}", null, null);
                }
            }
            return ($"Capacity Plus CSBK 0x{opcode:X2}", null, null);
        }

        // Hytera XPT
        static (string, int?, int?) Xpt(byte[] b, int opcode)
        {
            if (opcode == 0x0A) return ($"Hytera XPT site status, {Bits(b, 16, 4)} free channels, sequence {Bits(b, 0, 2)}", null, null);
            var s = new StringBuilder($"Hytera XPT adjacent sites, sequence {Bits(b, 0, 2)}:");
            for (var i = 0; i < 4; i++) { var id = Bits(b, 16 + 16 * i, 5); if (id != 0) s.Append($" site {id} free {Bits(b, 24 + 16 * i, 4)};"); }
            return (s.ToString(), null, null);
        }
    }
}
