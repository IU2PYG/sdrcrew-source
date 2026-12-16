using System;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Plain-text description of the link control words of P25 phase 1 other than the two call announcements (group and unit-to-unit voice channel user): channel updates, calls to a telephone,
    /// source id extension, queries, status and message updates, call alert, system and site broadcasts, call termination. The same word travels in the LDU1 and in the terminator with link control.
    /// Field positions follow DSD-neo (src/protocol/p25/p25_lcw.c, ISC, arancormonk) and TIA-102.AABF; manufacturer words are not described. A protected word is never described.
    /// </summary>
    public static class P25LinkControlText
    {
        static int Bits(byte[] b, int start, int len) { var v = 0; for (var i = 0; i < len; i++) v = (v << 1) | ((b[(start + i) >> 3] >> (7 - ((start + i) & 7))) & 1); return v; }

        /// <summary>A line for the link control word <paramref name="b"/> (9 bytes), or an empty string when it is one this does not describe.</summary>
        public static string Describe(byte[] b)
        {
            if (b.Length < 9 || (b[0] & 0x80) != 0) return "";
            var key = b[0]; int tgt24 = Bits(b, 24, 24), src24 = Bits(b, 48, 24);
            switch (key)
            {
                case 0x42:
                {
                    var c1 = Bits(b, 8, 16); var g1 = Bits(b, 24, 16); var c2 = Bits(b, 40, 16); var g2 = Bits(b, 56, 16);
                    var s = "Group voice channel update:"; if (c1 != 0 && g1 != 0) s += $" talkgroup {g1} on {P25ControlText.Channel(c1)}"; if (c2 != 0 && g2 != 0 && g1 != g2) s += $" talkgroup {g2} on {P25ControlText.Channel(c2)}";
                    return s;
                }
                case 0x44: return $"Group voice channel update (explicit): talkgroup {Bits(b, 24, 16)}, transmit {P25ControlText.Channel(Bits(b, 40, 16))}, receive {P25ControlText.Channel(Bits(b, 56, 16))}";
                case 0x45: return $"Unit to unit answer request: {src24} calls {tgt24}";
                case 0x46: return $"Telephone interconnect voice channel user: unit {src24}, timer {Bits(b, 32, 16) / 10.0:0.0} s";
                case 0x47: return $"Telephone interconnect answer request: unit {src24}";
                case 0x49: return $"Source id extension: WACN {Bits(b, 16, 20):X5}, system {Bits(b, 36, 12):X3}, unit {src24}";
                case 0x4A: return $"Unit to unit voice channel user (extended): {src24} calls {tgt24}";
                case 0x4F: return $"Call termination: unit {src24}";
                case 0x50: return $"Group affiliation query: {src24} asks unit {tgt24}";
                case 0x51: return $"Unit registration command: unit {tgt24} from {src24}";
                case 0x52: return "Unit authentication command (obsolete)";
                case 0x53: return $"Status query: {src24} asks unit {tgt24}";
                case 0x54: case 0x5A: return $"Status update: unit {src24} to {tgt24}, status {Bits(b, 8, 16):X4}";
                case 0x55: case 0x5B: return $"Message update: unit {src24} to {tgt24}, message {Bits(b, 8, 16):X4}";
                case 0x56: return $"Call alert: unit {src24} calls unit {tgt24}";
                case 0x57: case 0x5C: return $"Extended function command: function {Bits(b, 8, 16):X4}, unit {tgt24} from {src24}";
                case 0x58: case 0x59: return $"Identifier update: table entry {Bits(b, 8, 4):X}";
                case 0x60: return $"System service broadcast: available services {tgt24:X6}, supported {src24:X6}, request priority level {Bits(b, 20, 4):X}";
                case 0x61: return $"Secondary control channel broadcast: RFSS {b[1]} site {b[2]}, channel {P25ControlText.Channel(Bits(b, 24, 16))}" + (Bits(b, 48, 16) != 0 ? $" and {P25ControlText.Channel(Bits(b, 48, 16))}" : "");
                case 0x62: return $"Adjacent site: system {Bits(b, 20, 12):X3}, RFSS {b[4]} site {b[5]}, control channel {P25ControlText.Channel(Bits(b, 48, 16))}";
                case 0x63: return $"RFSS status: system {Bits(b, 20, 12):X3}, RFSS {b[4]} site {b[5]}, control channel {P25ControlText.Channel(Bits(b, 48, 16))}";
                case 0x64: return $"Network status: WACN {Bits(b, 16, 20):X5}, system {Bits(b, 36, 12):X3}, control channel {P25ControlText.Channel(Bits(b, 48, 16))}";
                case 0x65: return $"Protection parameters: algorithm {b[3]:X2}, key {Bits(b, 32, 16):X4}, unit {src24}";
                case 0x66: return $"Secondary control channel broadcast (explicit): RFSS {b[1]} site {b[2]}, transmit {P25ControlText.Channel(Bits(b, 24, 16))}, receive {P25ControlText.Channel(Bits(b, 40, 16))}";
                case 0x67: return $"Adjacent site (explicit): RFSS {b[4]} site {b[5]}, transmit {P25ControlText.Channel(Bits(b, 16, 16))}, receive {P25ControlText.Channel(Bits(b, 48, 16))}";
                case 0x68: return $"RFSS status (explicit): RFSS {b[4]} site {b[5]}, transmit {P25ControlText.Channel(Bits(b, 48, 16))}, receive {P25ControlText.Channel(Bits(b, 16, 16))}";
                case 0x69: return $"Network status (explicit): WACN {Bits(b, 8, 20):X5}, system {Bits(b, 28, 12):X3}, transmit {P25ControlText.Channel(Bits(b, 40, 16))}, receive {P25ControlText.Channel(Bits(b, 56, 16))}";
                case 0x6A: return "Conventional fallback";
            }
            return "";
        }
    }
}
