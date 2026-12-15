using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>Tables of MIL-STD-188-110 (A/B/C) serial single-tone mode, written from the published standard (section 5.3.2).</summary>
    public static class Mil110aTables
    {
        /// <summary>Sync scrambler, period 32 symbols (5.3.2.3.8.2), 7 first.</summary>
        public static readonly int[] SyncScr = { 7, 4, 3, 0, 5, 1, 5, 0, 2, 2, 1, 1, 5, 7, 4, 3, 5, 0, 2, 6, 2, 1, 6, 2, 0, 0, 5, 0, 5, 2, 6, 6 };

        // Table XIII: channel symbol -> 8 tribits, repeated 4 times
        private static readonly string[] Pat =
        {
            "00000000", "04040404", "00440044", "04400440", "00004444", "04044040", "00444400", "04404004"
        };

        /// <summary>The 32 tribit numbers of the sync pattern for a channel symbol 0..7 (before scrambling).</summary>
        public static int[] ChannelPattern(int c, int repeats = 4)
        {
            var r = new int[8 * repeats];
            for (var i = 0; i < r.Length; i++) r[i] = Pat[c][i % 8] - '0';
            return r;
        }

        /// <summary>Count symbol (Table XII): two-bit value -> 4 + value.</summary>
        public static int CountSymbol(int twoBits) => 4 + twoBits;

        /// <summary>Data rate and interleaver from the designation symbols D1, D2 (Table XI); false for reserved / unimplemented pairs.</summary>
        public static bool Designation(int d1, int d2, out int bps, out bool longIl)
        {
            bps = 0; longIl = d1 is 4 or 5;
            if (d1 == 6) bps = d2 switch { 4 => 2400, 5 => 1200, 6 => 600, 7 => 300, _ => 0 };
            else if (d1 == 4) bps = d2 switch { 4 => 2400, 5 => 1200, 6 => 600, 7 => 300, _ => 0 };
            else if (d1 == 7) bps = d2 switch { 4 => 150, 5 => 75, 6 => 4800, 7 => -2400, _ => 0 };   // -2400 = digital voice
            else if (d1 == 5) bps = d2 switch { 4 => 150, 5 => 75, _ => 0 };
            return bps != 0;
        }

        /// <summary>Modified Gray decoding of a tribit (Table VIII): channel bits (first bit = weight 4) -> tribit number (phase / 45 degrees).</summary>
        public static readonly int[] Mgd3 = { 0, 1, 3, 2, 7, 6, 4, 5 };
        /// <summary>Modified Gray decoding of a dibit (Table IX), result as tribit number 0, 2, 4, 6.</summary>
        public static readonly int[] Mgd2 = { 0, 2, 6, 4 };

        /// <summary>Data randomising generator (5.3.2.3.8.1): 12-bit register loaded with 0xBAD at the start of the data phase and after every 160 symbols,
        /// shifted 8 times for each new tribit. Returns the scrambler tribit for symbols 0..159.</summary>
        public static int[] DataScr => _dataScr ??= BuildDataScr();
        private static int[]? _dataScr;

        /// <summary>Taps (bit mask over the register, bit 0 = stage fed last) and the three output stages; chosen to match real signals.</summary>
        public static int FeedbackMask = 0x053;     // x^12 + x^6 + x^4 + x + 1: the bit leaving at the top is XORed into stages 6, 4, 1 and 0 (verified on real signals)
        public static int[] OutBits = { 2, 1, 0 };   // stages giving the MSB, middle and LSB of the tribit (verified on real signals)
        public static void Rebuild() => _dataScr = BuildDataScr();

        private static int[] BuildDataScr()
        {
            var r = new int[160];
            var sr = 0xBAD;
            for (var k = 0; k < 160; k++)
            {
                for (var i = 0; i < 8; i++)
                {
                    // shift left, the bit leaving at the top is fed back to the taps
                    var carry = (sr >> 11) & 1;
                    sr = (sr << 1) & 0xFFF;
                    if (carry != 0) sr ^= FeedbackMask;
                }
                r[k] = (((sr >> OutBits[0]) & 1) << 2) | (((sr >> OutBits[1]) & 1) << 1) | ((sr >> OutBits[2]) & 1);
            }
            return r;
        }
    }
}
