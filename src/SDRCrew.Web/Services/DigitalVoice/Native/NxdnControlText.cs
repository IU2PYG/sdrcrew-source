using System;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Plain-text description of the NXDN Type-C control messages: SITE_INFO, SRV_INFO, CCH_INFO, ADJ_SITE_INFO (NXDN TS 1-A clause 6.4.3, channel notation) with
    /// the Location ID (6.5.35), Service Information (6.5.33) and Restriction Information (6.5.34) elements. Field positions follow DSD-neo
    /// (src/protocol/nxdn/nxdn_element.c, ISC / GPL-3.0, arancormonk); only what is received is described.
    /// </summary>
    public static class NxdnControlText
    {
        static int Bits(byte[] b, int start, int len)
        {
            var v = 0;
            for (var i = 0; i < len; i++) { var p = start + i; v = (v << 1) | (p >> 3 < b.Length ? (b[p >> 3] >> (7 - (p & 7))) & 1 : 0); }
            return v;
        }

        /// <summary>A 24 bit Location ID: category (2 bits) then the system and site codes, whose widths the category sets.</summary>
        public static string Location(int id) => (id >> 22) switch
        {
            0 => $"global, system {(id & 0x3FFFFF) >> 12}, site {id & 0xFFF}",
            2 => $"regional, system {(id & 0x3FFFFF) >> 8}, site {id & 0xFF}",
            1 => $"local, system {(id & 0x3FFFFF) >> 5}, site {id & 0x1F}",
            _ => $"reserved location {id:X6}",
        };

        public static string Services(int svc)
        {
            var names = new (int mask, string name)[] { (0x8000, "multi-site"), (0x4000, "multi-system"), (0x2000, "location registration"), (0x1000, "group registration"), (0x800, "authentication"),
                (0x400, "composite control channel"), (0x200, "voice calls"), (0x100, "data calls"), (0x80, "short data calls"), (0x40, "status calls and remote control"), (0x20, "PSTN connection"), (0x10, "IP connection") };
            var on = names.Where(n => (svc & n.mask) != 0).Select(n => n.name).ToList();
            return on.Count == 0 ? "no services listed" : string.Join(", ", on);
        }

        public static string Restrictions(int rst)
        {
            var s = new StringBuilder();
            if ((rst & 0x800000) != 0) s.Append("access restricted; "); else if ((rst & 0x400000) != 0) s.Append("maintenance restriction; ");
            var frames = (rst >> 16) & 0xF; if (frames != 0) s.Append($"access cycle {frames * 20} frames; ");
            if ((rst & 0x800) != 0) s.Append("location restriction; "); else if ((rst & 0x400) != 0) s.Append("call restriction; "); else if ((rst & 0x200) != 0) s.Append("short data restriction; ");
            if ((rst & 1) != 0) s.Append("site isolated; ");
            return s.Length == 0 ? "no restrictions" : s.ToString().TrimEnd(' ', ';');
        }

        /// <summary>The details of a control message, or an empty string for the other types. <paramref name="b"/> holds the message from its type byte on.</summary>
        public static string Describe(int type, byte[] b)
        {
            var bits = b.Length * 8;
            switch (type)
            {
                case 0x17 when bits >= 16:                                                  // DST_ID_INFO: the station identification, a few characters per message
                {
                    var start = (b[1] & 0x80) != 0; var end = (b[1] & 0x40) != 0; var count = start ? (b[1] & 0x3F) + 1 : 25;
                    count = Math.Min(Math.Min(count, 25), (b.Length - 2));
                    var text = new StringBuilder(); for (var i = 0; i < count; i++) { var c = b[2 + i]; if (c is >= 0x20 and <= 0x7E) text.Append((char)c); }
                    return $"station identification ({(start && end ? "complete" : start ? "first part" : end ? "last part" : "middle part")}): \"{text}\"";
                }
                case 0x18 when bits >= 144:
                {
                    var s = new StringBuilder($"{Location(Bits(b, 8, 24))}; services: {Services(Bits(b, 48, 16))}; {Restrictions(Bits(b, 64, 24))}");
                    var adj = Bits(b, 120, 4); if (adj != 0) s.Append($"; {adj} adjacent sites");
                    var c1 = Bits(b, 124, 10); var c2 = Bits(b, 134, 10);
                    if (c1 != 0) s.Append($"; control channel {c1}"); if (c2 != 0) s.Append($"; second control channel {c2}");
                    return s.ToString();
                }
                case 0x19 when bits >= 72:
                    return $"{Location(Bits(b, 8, 24))}; services: {Services(Bits(b, 32, 16))}; {Restrictions(Bits(b, 48, 24))}";
                case 0x1A when bits >= 64:
                {
                    var s = new StringBuilder(Location(Bits(b, 8, 24)));
                    var c1 = Bits(b, 38, 10); var c2 = Bits(b, 54, 10);
                    if (c1 != 0) s.Append($"; control channel {c1}"); if (c2 != 0) s.Append($"; second control channel {c2}");
                    return s.ToString();
                }
                case 0x1B when bits >= 48:
                {
                    var s = new StringBuilder("adjacent sites:");
                    for (var i = 0; i < 3 && 8 + 40 * i + 40 <= bits; i++)
                    {
                        var at = 8 + 40 * i; var loc = Bits(b, at, 24); if (loc == 0) continue;
                        s.Append($" [{Location(loc)}, channel {Bits(b, at + 30, 10)}]");
                    }
                    return s.ToString();
                }
            }
            return "";
        }
    }
}
