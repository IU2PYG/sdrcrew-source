using System;

namespace SDRCrew.Web.Models
{
    // Receive-only weak-signal digital modes decoded via jt9.exe (see DigitalModeEngine).
    // jt9.exe here is from WSJT-Z (github.com/sq9fve/wsjt-z, itself a fork of official WSJT-X) -
    // switched 2026-09-30 from the earlier Decodium 3 FT2 build (IU8LMC) because WSJT-Z's jt9 has a
    // native "-2"/"--ft2" flag, unlike Decodium's undocumented trick of reusing "-5"/"--ft4" and
    // telling FT4/FT2 apart purely by "-p" period. Both forks emit byte-identical decode-line formats
    // for every mode (verified by reading the format strings embedded in each jt9.exe - same
    // Fortran format specs down to the character), so DigitalModeEngine.ParseLine needed no changes.
    // JT65/MSK144 use jt9's own dedicated flags and the older "classic" decode-line format (same field
    // layout/offsets as FT8/FT4's classic format). JT9 mode (-9) is NOT included here: the previously
    // bundled Decodium build reliably segfaulted on that flag - not re-verified against WSJT-Z since
    // JT9 isn't otherwise needed.
    public enum DigitalMode { Ft8, Ft4, Ft2, Jt65, Msk144, Wspr, Q65A15, Q65A30, Q65A60, Q65A120, Js8A, Js8B, Js8C, Js8E, Js8I, Q65B60, Q65C60, Q65D60, Q65E60, Q65B120, Q65C120, Q65D120, Q65E120, Lq8, Lq4, Lq2, Lq16 }

    // One "tune here" suggestion for the frequency picker under the mode selector.
    public record FrequencyPreset(string Band, long Hz);

    public static class DigitalModeInfo
    {
        // Tx/Rx period in seconds - also the exact length of each WAV snippet handed to jt9.
        public static double PeriodSeconds(DigitalMode mode) => mode switch
        {
            DigitalMode.Ft8 => 15.0,
            DigitalMode.Ft4 => 7.5,
            DigitalMode.Ft2 => 3.75,
            DigitalMode.Lq8 => 15.0,
            DigitalMode.Lq4 => 7.5,
            DigitalMode.Lq2 => 3.75,
            DigitalMode.Lq16 => 30.0,
            DigitalMode.Jt65 => 60.0,
            DigitalMode.Msk144 => 15.0,
            DigitalMode.Wspr => 120.0,
            DigitalMode.Q65A15 => 15.0,
            DigitalMode.Q65A30 => 30.0,
            DigitalMode.Q65A60 => 60.0,
            DigitalMode.Q65A120 => 120.0,
            DigitalMode.Q65B60 or DigitalMode.Q65C60 or DigitalMode.Q65D60 or DigitalMode.Q65E60 => 60.0,
            DigitalMode.Q65B120 or DigitalMode.Q65C120 or DigitalMode.Q65D120 or DigitalMode.Q65E120 => 120.0,
            DigitalMode.Js8A => 15.0,
            DigitalMode.Js8B => 10.0,
            DigitalMode.Js8C => 6.0,
            DigitalMode.Js8E => 30.0,
            DigitalMode.Js8I => 4.0,
            _ => 15.0,
        };

        // jt9 command-line flag selecting the mode - each mode has its own dedicated flag in WSJT-Z's
        // jt9 (FT2's "-2" is native here, unlike the old Decodium-era "-5"+period trick).
        public static string Jt9Flag(DigitalMode mode) => mode switch
        {
            DigitalMode.Ft8 => "-8",
            DigitalMode.Ft4 => "-5",
            DigitalMode.Ft2 => "-2",
            DigitalMode.Jt65 => "-6",
            DigitalMode.Msk144 => "-k",
            _ when IsQ65(mode) => "-3 -b " + (char)('A' + Q65Sub(mode)),   // Q65 (decoded natively; the flag is only for the old jt9 path)
            _ => "-8",
        };

        public static bool IsQ65(DigitalMode mode) => mode is DigitalMode.Q65A15 or DigitalMode.Q65A30 or DigitalMode.Q65A60 or DigitalMode.Q65A120
            or DigitalMode.Q65B60 or DigitalMode.Q65C60 or DigitalMode.Q65D60 or DigitalMode.Q65E60 or DigitalMode.Q65B120 or DigitalMode.Q65C120 or DigitalMode.Q65D120 or DigitalMode.Q65E120;

        /// <summary>Tone spacing sub-mode of a Q65 mode: 0 = A (1 x), 1 = B (2 x), 2 = C (4 x), 3 = D (8 x), 4 = E (16 x).</summary>
        public static int Q65Sub(DigitalMode mode) => mode switch
        {
            DigitalMode.Q65B60 or DigitalMode.Q65B120 => 1, DigitalMode.Q65C60 or DigitalMode.Q65C120 => 2,
            DigitalMode.Q65D60 or DigitalMode.Q65D120 => 3, DigitalMode.Q65E60 or DigitalMode.Q65E120 => 4, _ => 0,
        };

        /// <summary>The LQ modes of HB9IPH (LQ8, LQ4, LQ2, LQ16), decoded by the same code as FT8 and FT4.</summary>
        public static bool IsLq(DigitalMode mode) => mode is DigitalMode.Lq8 or DigitalMode.Lq4 or DigitalMode.Lq2 or DigitalMode.Lq16;

        public static bool IsJs8(DigitalMode mode) => mode is DigitalMode.Js8A or DigitalMode.Js8B or DigitalMode.Js8C or DigitalMode.Js8E or DigitalMode.Js8I;

        /// <summary>Submode letter js8cli takes (A normal, B fast, C turbo, E slow, I ultra).</summary>
        public static char Js8Letter(DigitalMode mode) => mode switch { DigitalMode.Js8B => 'B', DigitalMode.Js8C => 'C', DigitalMode.Js8E => 'E', DigitalMode.Js8I => 'I', _ => 'A' };

        // Name as shown in the mode list.
        public static string DisplayName(DigitalMode mode) => mode switch
        {
            DigitalMode.Ft8 => "FT8", DigitalMode.Ft4 => "FT4", DigitalMode.Ft2 => "FT2", DigitalMode.Lq8 => "LQ8", DigitalMode.Lq4 => "LQ4", DigitalMode.Lq2 => "LQ2", DigitalMode.Lq16 => "LQ16", DigitalMode.Jt65 => "JT65", DigitalMode.Msk144 => "MSK144", DigitalMode.Wspr => "WSPR",
            DigitalMode.Q65A15 => "Q65-15A", DigitalMode.Q65A30 => "Q65-30A", DigitalMode.Q65A60 => "Q65-60A", DigitalMode.Q65A120 => "Q65-120A",
            DigitalMode.Q65B60 => "Q65-60B", DigitalMode.Q65C60 => "Q65-60C", DigitalMode.Q65D60 => "Q65-60D", DigitalMode.Q65E60 => "Q65-60E",
            DigitalMode.Q65B120 => "Q65-120B", DigitalMode.Q65C120 => "Q65-120C", DigitalMode.Q65D120 => "Q65-120D", DigitalMode.Q65E120 => "Q65-120E",
            DigitalMode.Js8A => "JS8 normal (15 s)", DigitalMode.Js8B => "JS8 fast (10 s)", DigitalMode.Js8C => "JS8 turbo (6 s)", DigitalMode.Js8E => "JS8 slow (30 s)", DigitalMode.Js8I => "JS8 ultra (4 s)",
            _ => mode.ToString(),
        };

        // Dial (RF) frequencies conventionally used for each mode - taken straight from WSJT-X's own
        // default frequencies table (models/FrequencyList.cpp, IARU Region 1/ALL entries only, since
        // this app is used from Italy). FT2 has no official assignment (it's this fork's own addition),
        // so it's left without suggestions.
        public static FrequencyPreset[] SuggestedFrequencies(DigitalMode mode) => mode switch
        {
            DigitalMode.Ft8 => new[]
            {
                new FrequencyPreset("160m", 1_840_000L),
                new FrequencyPreset("80m", 3_573_000L),
                new FrequencyPreset("60m", 5_357_000L),
                new FrequencyPreset("40m", 7_074_000L),
                new FrequencyPreset("30m", 10_136_000L),
                new FrequencyPreset("20m", 14_074_000L),
                new FrequencyPreset("17m", 18_100_000L),
                new FrequencyPreset("15m", 21_074_000L),
                new FrequencyPreset("12m", 24_915_000L),
                new FrequencyPreset("10m", 28_074_000L),
                new FrequencyPreset("6m", 50_313_000L),
                new FrequencyPreset("4m", 70_154_000L),
                new FrequencyPreset("2m", 144_174_000L),
                new FrequencyPreset("70cm", 432_174_000L),
                new FrequencyPreset("23cm", 1_296_174_000L),
            },
            // proposed by the author of the mode (lq8.org), still experimental
            DigitalMode.Lq8 => new[]
            {
                new FrequencyPreset("40m", 7_084_000L),
                new FrequencyPreset("30m", 10_146_000L),
                new FrequencyPreset("20m", 14_084_000L),
                new FrequencyPreset("17m", 18_106_000L),
                new FrequencyPreset("15m", 21_084_000L),
                new FrequencyPreset("12m", 24_925_000L),
                new FrequencyPreset("10m", 28_084_000L),
            },
            DigitalMode.Ft4 => new[]
            {
                new FrequencyPreset("80m", 3_575_000L),
                new FrequencyPreset("40m", 7_047_500L),
                new FrequencyPreset("30m", 10_140_000L),
                new FrequencyPreset("20m", 14_080_000L),
                new FrequencyPreset("17m", 18_104_000L),
                new FrequencyPreset("15m", 21_140_000L),
                new FrequencyPreset("12m", 24_919_000L),
                new FrequencyPreset("10m", 28_180_000L),
                new FrequencyPreset("6m", 50_318_000L),
                new FrequencyPreset("2m", 144_170_000L),
            },
            DigitalMode.Jt65 => new[]
            {
                new FrequencyPreset("160m", 1_838_000L),
                new FrequencyPreset("80m", 3_570_000L),
                new FrequencyPreset("60m", 5_357_000L),
                new FrequencyPreset("40m", 7_076_000L),
                new FrequencyPreset("30m", 10_138_000L),
                new FrequencyPreset("20m", 14_076_000L),
                new FrequencyPreset("17m", 18_102_000L),
                new FrequencyPreset("15m", 21_076_000L),
                new FrequencyPreset("12m", 24_917_000L),
                new FrequencyPreset("10m", 28_076_000L),
                new FrequencyPreset("6m", 50_310_000L),
                new FrequencyPreset("4m", 70_102_000L),
                new FrequencyPreset("2m", 144_120_000L),
                new FrequencyPreset("70cm", 432_065_000L),
            },
            // WSPR (decoded by wsprd, not jt9): the usual dial frequencies (USB), from WSJT-X's own table
            DigitalMode.Wspr => new[]
            {
                new FrequencyPreset("160m", 1_836_600L),
                new FrequencyPreset("80m", 3_568_600L),
                new FrequencyPreset("60m", 5_287_200L),
                new FrequencyPreset("40m", 7_038_600L),
                new FrequencyPreset("30m", 10_138_700L),
                new FrequencyPreset("20m", 14_095_600L),
                new FrequencyPreset("17m", 18_104_600L),
                new FrequencyPreset("15m", 21_094_600L),
                new FrequencyPreset("12m", 24_924_600L),
                new FrequencyPreset("10m", 28_124_600L),
                new FrequencyPreset("6m", 50_293_000L),
                new FrequencyPreset("2m", 144_489_000L),
            },
            DigitalMode.Msk144 => new[]
            {
                new FrequencyPreset("6m", 50_380_000L),
                new FrequencyPreset("2m", 144_360_000L),
                new FrequencyPreset("70cm", 432_360_000L),
            },
            // Q65 (weak-signal VHF/UHF, tropo and ionoscatter; WSJT-X Q65 chapter / common calling frequencies)
            _ when IsQ65(mode) => new[]
            {
                new FrequencyPreset("6m", 50_275_000L),
                new FrequencyPreset("6m", 50_305_000L),
                new FrequencyPreset("2m", 144_170_000L),
            },
            // JS8Call's default dial frequencies (USB)
            DigitalMode.Js8A or DigitalMode.Js8B or DigitalMode.Js8C or DigitalMode.Js8E or DigitalMode.Js8I => new[]
            {
                new FrequencyPreset("160m", 1_842_000L),
                new FrequencyPreset("80m", 3_578_000L),
                new FrequencyPreset("40m", 7_078_000L),
                new FrequencyPreset("30m", 10_130_000L),
                new FrequencyPreset("20m", 14_078_000L),
                new FrequencyPreset("17m", 18_104_000L),
                new FrequencyPreset("15m", 21_078_000L),
                new FrequencyPreset("12m", 24_922_000L),
                new FrequencyPreset("10m", 28_078_000L),
                new FrequencyPreset("6m", 50_318_000L),
            },
            _ => Array.Empty<FrequencyPreset>(),
        };
    }

    // One decoded line from jt9's stdout. Country is a best-effort DXCC lookup (see
    // CallsignCountry.cs) on whichever callsign DigitalModeEngine.ExtractCallsign picked out of
    // Message - null when no plausible callsign was found or it matched no known prefix. Grid is a
    // Maidenhead locator found in the message itself (see DigitalModeEngine.ExtractGrid) - only
    // present on messages that actually carry one (typically a CQ call), null otherwise. DistanceKm
    // is NOT set by the decoder: it's null here and filled in afterwards on the desktop side (via
    // `with`), which is the only place that knows the user's own locator - see
    // SpectrumViewModel.OnDigitalDecoded.
    public record DigitalDecode(
        DateTime PeriodStartUtc,
        DigitalMode Mode,
        int SnrDb,
        double DtSeconds,
        int AudioFreqHz,
        string Message,
        string? Country,
        string? Grid = null,
        double? DistanceKm = null)
    {
        /// <summary>The callsign the message came from / is about (CQ DX I2ABC JN45 -> I2ABC), for the log and the map.</summary>
        public string? Callsign => SDRCrew.Web.Services.DigitalModeEngine.ExtractCallsign(Message);

        public string DistanceText => DistanceKm is double km
            ? $"{km:0} km / {km * 0.621371:0} mi"
            : "";
    }

    // Classifies an absolute RF frequency (Hz, the tuned dial frequency - not the audio offset inside
    // the passband) into the conventional ham-band label used elsewhere in this file's
    // SuggestedFrequencies (IARU Region 1 edges) - used to group the Digitale stats tab band by band.
    public static class HamBand
    {
        private static readonly (long LowHz, long HighHz, string Label)[] Bands =
        {
            (1_810_000, 2_000_000, "160m"),
            (3_500_000, 3_800_000, "80m"),
            (5_351_500, 5_366_500, "60m"),
            (7_000_000, 7_200_000, "40m"),
            (10_100_000, 10_150_000, "30m"),
            (14_000_000, 14_350_000, "20m"),
            (18_068_000, 18_168_000, "17m"),
            (21_000_000, 21_450_000, "15m"),
            (24_890_000, 24_990_000, "12m"),
            (28_000_000, 29_700_000, "10m"),
            (50_000_000, 52_000_000, "6m"),
            (70_000_000, 70_500_000, "4m"),
            (144_000_000, 146_000_000, "2m"),
            (430_000_000, 440_000_000, "70cm"),
            (1_240_000_000, 1_300_000_000, "23cm"),
        };

        public static string? Classify(long dialFrequencyHz)
        {
            foreach (var (low, high, label) in Bands)
                if (dialFrequencyHz >= low && dialFrequencyHz <= high) return label;
            return null;
        }

        // Band labels low-to-high, for sorting a stats view in the usual ham order rather than
        // whatever order a Dictionary happens to enumerate in.
        public static readonly string[] OrderedLabels = Array.ConvertAll(Bands, b => b.Label);
    }
}
