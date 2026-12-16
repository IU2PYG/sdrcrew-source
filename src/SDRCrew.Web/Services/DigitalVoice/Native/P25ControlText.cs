using System.Text;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Plain-text description of the standard P25 phase 1 trunking signalling blocks (TSBK, outbound, TIA-102.AABC): channel grants and updates, unit-to-unit and telephone
    /// calls, status and message updates, acknowledge / queued / deny responses, affiliation and registration answers, system service broadcast. Field positions follow
    /// DSD-neo (src/protocol/p25/phase2/p25p2_vpdu.c, where the standard TSBKs are bridged, ISC / GPL-3.0, arancormonk); only what is received is described.
    /// </summary>
    public static class P25ControlText
    {
        static int U8(byte[] b, int i) => i < b.Length ? b[i] : 0;
        static int U16(byte[] b, int i) => (U8(b, i) << 8) | U8(b, i + 1);
        static int U24(byte[] b, int i) => (U8(b, i) << 16) | (U8(b, i + 1) << 8) | U8(b, i + 2);

        /// <summary>A 16 bit channel number: 4 bit identifier table entry and 12 bit channel, shown as <c>iden-channel</c>.</summary>
        public static string Channel(int c) => c == 0xFFFF ? "none" : $"{c >> 12}-{c & 0xFFF:D4}";

        /// <summary>Service options byte (TIA-102.AABC 5.2.2): emergency, protected (encrypted), duplex, packet mode, priority.</summary>
        public static string ServiceOptions(int o)
        {
            var s = new StringBuilder();
            if ((o & 0x80) != 0) s.Append("emergency, ");
            if ((o & 0x40) != 0) s.Append("encrypted, ");
            if ((o & 0x20) != 0) s.Append("duplex, ");
            if ((o & 0x10) != 0) s.Append("packet mode, ");
            s.Append($"priority {o & 7}");
            return s.ToString();
        }

        static string Deny(int r) => r switch
        {
            0x10 => "requesting unit not valid", 0x11 => "requesting unit not authorized", 0x20 => "target unit not valid", 0x21 => "target unit not authorized", 0x2F => "target unit refused the call",
            0x30 => "target group not valid", 0x31 => "target group not authorized", 0x40 => "invalid dialling", 0x41 => "telephone number not authorized", 0x42 => "PSTN not valid",
            0x50 => "call timeout", 0x51 => "landline terminated the call", 0x52 => "subscriber unit terminated the call", 0x5F => "call pre-empted", 0x60 => "site access denied",
            0x67 => "PTT collision", 0x77 => "PTT bonk", 0xF0 => "call options not valid for the service", 0xF1 => "protection option not valid", 0xF2 => "duplex option not valid",
            0xF3 => "circuit / packet option not valid", 0xFF => "the system does not support the service", _ => $"reason {r:X2}",
        };

        static string Queued(int r) => r switch
        {
            0x10 => "requesting unit busy with another service", 0x20 => "target unit busy with another service", 0x2F => "target unit queued this call", 0x30 => "target group already active",
            0x40 => "no channel available", 0x41 => "no telephone resource available", 0x42 => "no data resource available", 0x50 => "a superseding service is active", _ => $"reason {r:X2}",
        };

        /// <summary>A line describing the outbound TSBK <paramref name="b"/> (12 bytes: flags and opcode, manufacturer id, 8 bytes of content, CRC), or an empty string when it is not one this describes.</summary>
        public static string Describe(byte[] b)
        {
            var op = b[0] & 0x3F; var mfid = b[1];
            if (mfid > 1 || (b[0] & 0x40) != 0) return "";                                 // manufacturer messages and the protected (inbound) ones are not described here
            switch (op)
            {
                case 0x00: return $"Group voice channel grant: talkgroup {U16(b, 5)}, channel {Channel(U16(b, 3))}, from {U24(b, 7)} ({ServiceOptions(b[2])})";
                case 0x02: return $"Group voice channel grant update: talkgroup {U16(b, 4)} on {Channel(U16(b, 2))}" + (U16(b, 6) != 0 ? $", talkgroup {U16(b, 8)} on {Channel(U16(b, 6))}" : "");
                case 0x03: return $"Group voice channel grant update (explicit): talkgroup {U16(b, 8)}, transmit {Channel(U16(b, 4))}, receive {Channel(U16(b, 6))} ({ServiceOptions(b[2])})";
                case 0x04: return $"Unit to unit voice channel grant: {U24(b, 7)} calls {U24(b, 4)}, channel {Channel(U16(b, 2))}";
                case 0x05: return $"Unit to unit answer request: {U24(b, 7)} calls {U24(b, 4)} ({ServiceOptions(b[2])})";
                case 0x06: return $"Unit to unit voice channel grant update: {U24(b, 7)} calls {U24(b, 4)}, channel {Channel(U16(b, 2))}";
                case 0x08: return "Telephone interconnect channel grant";
                case 0x09: return "Telephone interconnect channel grant update";
                case 0x0A: return $"Telephone interconnect answer request: unit {U24(b, 7)}";
                case 0x0C: return $"Radio unit monitor command: unit {U24(b, 4)} from {U24(b, 7)}";
                case 0x14: return "SNDCP data channel grant";
                case 0x15: return "SNDCP data page request";
                case 0x16: return "SNDCP data channel announcement";
                case 0x18: return $"Status update: unit {U24(b, 7)} to {U24(b, 4)}, user status {b[2]:X2}, unit status {b[3]:X2}";
                case 0x1A: return $"Status query: {U24(b, 7)} asks unit {U24(b, 4)}";
                case 0x1C: return $"Message update: unit {U24(b, 7)} to {U24(b, 4)}, message {U16(b, 2):X4}";
                case 0x1F: return $"Call alert: unit {U24(b, 7)} calls unit {U24(b, 4)}";
                case 0x20:
                {
                    var s = $"Acknowledge response: service {b[2] & 0x3F:X2}, unit {U24(b, 7)}";
                    if ((b[2] & 0x80) != 0 && (b[2] & 0x40) == 0) s += $", from {U24(b, 4)}";
                    return s;
                }
                case 0x21: return $"Call queued: service {b[2] & 0x3F:X2}, {Queued(b[3])}, unit {U24(b, 7)}";
                case 0x24: return $"Extended function command: function {U16(b, 2):X4}, argument {U24(b, 4):X6}, unit {U24(b, 7)}";
                case 0x27: return $"Call denied: service {b[2] & 0x3F:X2}, {Deny(b[3])}, unit {U24(b, 7)}";
                case 0x28: return $"Group affiliation response: unit {U24(b, 7)}, talkgroup {U16(b, 5)}, announcement group {U16(b, 3)}, {((b[2] & 3) switch { 0 => "affiliation accepted", 1 => "affiliation failed", 2 => "affiliation denied", _ => "affiliation refused" })}";
                case 0x29: return "Secondary control channel broadcast";
                case 0x2A: return $"Group affiliation query: unit {U24(b, 7)} asked by {U24(b, 4)}";
                case 0x2B: return $"Location registration response: unit {U24(b, 7)}, talkgroup {U16(b, 3)}, RFSS {b[5]} site {b[6]}, {((b[2] & 3) switch { 0 => "accepted", 1 => "failed", 2 => "denied", _ => "refused" })}";
                case 0x2C: return "Unit registration response";
                case 0x2D: return $"Unit registration command: unit {U24(b, 4)} from {U24(b, 7)}";
                case 0x2F: return $"Unit de-registration acknowledge: unit {U24(b, 7)}";
                case 0x30: return "Synchronization broadcast";
                case 0x33: case 0x34: case 0x3D: return $"Identifier update: table entry {b[2] >> 4}";
                case 0x35: return "Time and date announcement";
                case 0x36: return $"Roaming address command: unit {U24(b, 7)}";
                case 0x37: return "Roaming address update";
                case 0x38: return $"System service broadcast: available services {U24(b, 3):X6}, supported {U24(b, 6):X6}, request priority level {b[9]:X2}";
                case 0x39: return "Secondary control channel broadcast";
                case 0x3A: return $"RFSS status: system {((b[3] & 0xF) << 8) | b[4]:X3}, RFSS {b[5]} site {b[6]}, control channel {Channel(U16(b, 7))}";
                case 0x3B: return $"Network status: WACN {(b[3] << 12) | (b[4] << 4) | (b[5] >> 4):X5}, system {((b[5] & 0xF) << 8) | b[6]:X3}, control channel {Channel(U16(b, 7))}";
                case 0x3C: return $"Adjacent site: system {((b[3] & 0xF) << 8) | b[4]:X3}, RFSS {b[5]} site {b[6]}, control channel {Channel(U16(b, 7))}";
            }
            return "";
        }
    }
}
