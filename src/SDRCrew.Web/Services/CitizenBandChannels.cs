using System;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// CB channel plan, following the six-band table (A-F) of Claudio Del Pesco's "Frequenze CB complete":
    /// band D is the official one (26.965-27.405 MHz); E and F are the "positive" channels (+450 / +900 kHz),
    /// C, B and A the "negative" ones (-450 / -900 / -1350 kHz). Every band is 45 slots 10 kHz apart: the 40 numbered
    /// channels plus five "alpha" slots (3A, 7A, 11A, 15A, 19A) that sit 10 kHz above channels 3, 7, 11, 15 and 19.
    /// Alpha channels are not offered as buttons, only recognised when the user tunes onto them.
    /// </summary>
    public static class CitizenBandChannels
    {
        public const int Count = 40;
        public const int EmergencyChannel = 9;
        public const int RoadChannel = 19;
        public const string Bands = "ABCDEF";
        public const char OfficialBand = 'D';

        private const int FirstKhz = 26965, SlotCount = 45;
        private static readonly int[] AlphaAfter = { 3, 7, 11, 15, 19 };

        // Slot i (0..44) of band D -> (channel number, isAlpha)
        private static readonly (int Number, bool Alpha)[] Slots = BuildSlots();

        private static (int Number, bool Alpha)[] BuildSlots()
        {
            var list = new (int Number, bool Alpha)[SlotCount];
            var n = 0;
            for (var i = 0; i < SlotCount; i++)
            {
                if (i > 0 && !list[i - 1].Alpha && Array.IndexOf(AlphaAfter, list[i - 1].Number) >= 0) list[i] = (list[i - 1].Number, true);
                else list[i] = (++n, false);
            }
            return list;
        }

        public static int BandOffsetKhz(char band) => (Bands.IndexOf(band) - 3) * 450;
        public static bool IsPositive(char band) => band is 'E' or 'F';
        public static bool IsNegative(char band) => band is 'A' or 'B' or 'C';

        private static int SlotOf(int channel, bool alpha)
        {
            for (var i = 0; i < SlotCount; i++) if (Slots[i].Number == channel && Slots[i].Alpha == alpha) return i;
            return -1;
        }

        public static long FrequencyHz(int channel, char band = OfficialBand, bool alpha = false)
        {
            var slot = SlotOf(channel, alpha);
            if (slot < 0) slot = SlotOf(channel, false); // channel has no alpha slot: fall back to the plain channel
            return (FirstKhz + slot * 10 + BandOffsetKhz(band)) * 1000L;
        }

        public readonly record struct Position(int Number, bool Alpha, char Band)
        {
            public string Label => Number + (Alpha ? "A" : "");
        }

        /// <summary>Which band/channel/alpha slot a frequency is (within 2.5 kHz), or null if it is between slots.</summary>
        public static Position? Identify(long hz)
        {
            foreach (var band in Bands)
                for (var i = 0; i < SlotCount; i++)
                {
                    var f = (FirstKhz + i * 10 + BandOffsetKhz(band)) * 1000L;
                    if (Math.Abs(f - hz) <= 2500) return new Position(Slots[i].Number, Slots[i].Alpha, band);
                }
            return null;
        }
    }
}
