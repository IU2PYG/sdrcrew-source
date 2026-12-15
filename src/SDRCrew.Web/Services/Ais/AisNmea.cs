using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Ais
{
    /// <summary>
    /// The AIS message as the standard NMEA 0183 sentences (!AIVDM) that every AIS program and aggregator understands: the bits in message
    /// order, six at a time as characters, in sentences of at most 60 characters with a checksum.
    /// </summary>
    public static class AisNmea
    {
        private const int CharsPerSentence = 60;

        public static List<string> Encode(bool[] bits, char channel, int sequenceId)
        {
            var fill = (6 - bits.Length % 6) % 6;
            var sb = new StringBuilder((bits.Length + 5) / 6);
            for (var i = 0; i < bits.Length; i += 6)
            {
                var v = 0;
                for (var k = 0; k < 6; k++) v = (v << 1) | (i + k < bits.Length && bits[i + k] ? 1 : 0);
                sb.Append((char)(v < 40 ? v + 48 : v + 56));
            }
            var payload = sb.ToString();
            var count = Math.Max(1, (payload.Length + CharsPerSentence - 1) / CharsPerSentence);
            var result = new List<string>(count);
            for (var n = 0; n < count; n++)
            {
                var part = payload.Substring(n * CharsPerSentence, Math.Min(CharsPerSentence, payload.Length - n * CharsPerSentence));
                var body = $"AIVDM,{count},{n + 1},{(count > 1 ? (sequenceId % 10).ToString() : "")},{channel},{part},{(n + 1 == count ? fill : 0)}";
                result.Add($"!{body}*{Checksum(body):X2}");
            }
            return result;
        }

        private static int Checksum(string body)
        {
            var c = 0;
            foreach (var ch in body) c ^= ch;
            return c;
        }

        /// <summary>Back from the armoured characters to bits (for the tests and for reading other programs' sentences).</summary>
        public static bool[] Decode(string chars, int fillBits)
        {
            var bits = new bool[chars.Length * 6];
            for (var i = 0; i < chars.Length; i++)
            {
                var v = chars[i] - 48;
                if (v > 40) v -= 8;
                for (var k = 0; k < 6; k++) bits[i * 6 + k] = ((v >> (5 - k)) & 1) != 0;
            }
            return fillBits > 0 && fillBits < 6 ? bits[..(bits.Length - fillBits)] : bits;
        }
    }
}
