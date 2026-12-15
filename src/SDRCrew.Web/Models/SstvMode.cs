using System;

namespace SDRCrew.Web.Models
{
    // The three SSTV modes SstvEngine recognises - the most common ones in real ham traffic.
    // Timing constants live in SstvEngine (next to the decoder that uses them), checked against
    // pySSTV's own encoder source (github.com/dnet/pySSTV, pysstv/sstv.py + color.py) rather than
    // secondary documentation, since a transcription error there would just produce a skewed image.
    // NOTE: the PD modes must stay LAST (IsPd compares with >= Pd50).
    public enum SstvMode
    {
        MartinM1, ScottieS1, Robot36, MartinM2, ScottieS2, ScottieDX,
        MartinM3, MartinM4, Wraase120, Wraase180, PasokonP3, PasokonP5, PasokonP7, Robot8Bw, Robot12Bw, Robot24Bw,
        Robot24, Robot72, Fax480,
        Pd50, Pd90, Pd120, Pd160, Pd180, Pd240, Pd290,
    }

    /// <summary>
    /// A mode whose line is: sync pulse, porch, then three equal colour scans (in <see cref="Order"/>) separated by
    /// <see cref="SeptrMs"/>. Numbers from slowrx's mode table (modespec.c, N7CXI / KB4YZ), checked against pySSTV where it has the mode.
    /// </summary>
    public sealed record SeqSpec(double SyncMs, double PorchMs, double SeptrMs, double ScanMs, double LineMs, int Width, int Height, bool DoubleLines, int[] Order);

    /// <summary>
    /// Robot 4:2:2 colour modes (Robot 24 and 72): sync + porch, Y, then R-Y and B-Y, each chroma scan preceded by a 6 ms separator + porch.
    /// Timings from the SSTV Handbook (OK2MNM, table 4.3) and xdsopl/robot36's Robot_72_Color.
    /// </summary>
    public sealed record YuvSpec(double LineMs, double YMs, double ChromaMs, int Width, int Height, bool DoubleLines);

    /// <summary>A single-channel (grey) mode: sync pulse, then one luminance scan.</summary>
    public sealed record BwSpec(double SyncMs, double ScanMs, double LineMs, int Width, int Height, bool DoubleLines);

    public static class SstvModeInfo
    {
        // 7-bit VIS code (as transmitted, before the parity bit) identifying each mode.
        public static SstvMode? FromVisCode(int code) => code switch
        {
            0x2c => SstvMode.MartinM1,
            0x3c => SstvMode.ScottieS1,
            0x08 => SstvMode.Robot36,
            0x28 => SstvMode.MartinM2,
            0x38 => SstvMode.ScottieS2,
            0x4c => SstvMode.ScottieDX,
            0x5d => SstvMode.Pd50,
            0x63 => SstvMode.Pd90,
            0x5f => SstvMode.Pd120,
            0x62 => SstvMode.Pd160,
            0x60 => SstvMode.Pd180,
            0x61 => SstvMode.Pd240,
            0x5e => SstvMode.Pd290,
            0x24 => SstvMode.MartinM3,
            0x20 => SstvMode.MartinM4,
            0x3f => SstvMode.Wraase120,
            0x37 => SstvMode.Wraase180,
            0x71 => SstvMode.PasokonP3,
            0x72 => SstvMode.PasokonP5,
            0x73 => SstvMode.PasokonP7,
            0x02 => SstvMode.Robot8Bw,
            0x06 => SstvMode.Robot12Bw,
            0x0a => SstvMode.Robot24Bw,
            0x04 => SstvMode.Robot24,
            0x0c => SstvMode.Robot72,
            0x55 => SstvMode.Fax480,
            _ => null,
        };

        private static readonly int[] Gbr = { 1, 2, 0 };   // Martin: green, blue, red
        private static readonly int[] Rgb = { 0, 1, 2 };

        /// <summary>Line layout of the colour-sequential modes (Martin, Wraase, Pasokon); null for the other families.</summary>
        public static SeqSpec? Seq(SstvMode m) => m switch
        {
            SstvMode.MartinM1 => new(4.862, 0.572, 0.572, 146.432, 446.446, 320, 256, false, Gbr),
            SstvMode.MartinM2 => new(4.862, 0.572, 0.572, 73.216, 226.7986, 320, 256, false, Gbr),
            // M3/M4 have the line times of M1/M2 and half the lines, each shown twice (slowrx's table lists the pixel time of M3/M4
            // wrongly: 128 lines x 446 ms = 57 s and 128 x 227 ms = 29 s are the published durations)
            SstvMode.MartinM3 => new(4.862, 0.572, 0.572, 146.432, 446.446, 320, 256, true, Gbr),
            SstvMode.MartinM4 => new(4.862, 0.572, 0.572, 73.216, 226.7986, 320, 256, true, Gbr),
            SstvMode.Wraase120 => new(5.5225, 0.5, 0, 156.4925, 475.530018, 320, 256, false, Rgb),
            SstvMode.Wraase180 => new(5.5225, 0.5, 0, 235.0502, 711.0225, 320, 256, false, Rgb),
            SstvMode.PasokonP3 => new(5.2083, 1.0417, 1.0417, 133.3333, 409.375, 640, 496, false, Rgb),
            SstvMode.PasokonP5 => new(7.8125, 1.5625, 1.5625, 200.0, 614.0625, 640, 496, false, Rgb),
            SstvMode.PasokonP7 => new(10.4167, 2.0833, 2.0833, 266.6667, 818.75, 640, 496, false, Rgb),
            _ => null,
        };

        /// <summary>Layout of Robot 24 / Robot 72 (Y, R-Y, B-Y on every line); null for the other families.</summary>
        public static YuvSpec? Yuv(SstvMode m) => m switch
        {
            SstvMode.Robot72 => new(300, 138, 69, 320, 240, false),
            SstvMode.Robot24 => new(200, 88, 44, 320, 240, true),   // 320x120 transmitted, every line shown twice
            _ => null,
        };

        /// <summary>Layout of the grey-scale modes (Robot BW, FAX480); null for the other families.</summary>
        public static BwSpec? Bw(SstvMode m) => m switch
        {
            SstvMode.Robot24Bw => new(7, 93.12, 100, 320, 240, false),
            SstvMode.Robot12Bw => new(7, 93.12, 100, 320, 240, true),
            SstvMode.Robot8Bw => new(7, 59.9, 66.9, 320, 240, true),
            SstvMode.Fax480 => new(5.12, 262.144, 267.264, 512, 480, false),   // 1200 Hz sync 5.12 ms + 512 px x 0.512 ms; VIS 85 (added late to the original mode)
            _ => null,
        };

        public static bool IsPd(SstvMode m) => m >= SstvMode.Pd50;
        public static bool IsMartin(SstvMode m) => Seq(m) != null;   // every colour-sequential mode shares the Martin-style decoder
        public static bool IsScottie(SstvMode m) => m is SstvMode.ScottieS1 or SstvMode.ScottieS2 or SstvMode.ScottieDX;

        /// <summary>Duration in ms of one colour scan: Martin (green/blue/red), Scottie, or one PD component (Y, R-Y, B-Y, Y).</summary>
        public static double ScanMs(SstvMode m) => m switch
        {
            SstvMode.MartinM1 => 146.432,
            SstvMode.MartinM2 => 73.216,
            SstvMode.ScottieS1 => 138.24,
            SstvMode.ScottieS2 => 88.064,
            SstvMode.ScottieDX => 345.6,
            SstvMode.Pd50 => 91.52,
            SstvMode.Pd90 => 170.24,
            SstvMode.Pd120 => 121.6,
            SstvMode.Pd160 => 195.584,
            SstvMode.Pd180 => 183.04,
            SstvMode.Pd240 => 244.48,
            SstvMode.Pd290 => 228.8,
            _ => 0,
        };

        public static (int Width, int Height) Size(SstvMode mode) => Seq(mode) is { } s ? (s.Width, s.Height) : Bw(mode) is { } b ? (b.Width, b.Height) : Yuv(mode) is { } y ? (y.Width, y.Height) : mode switch
        {
            SstvMode.MartinM1 => (320, 256),
            SstvMode.ScottieS1 => (320, 256),
            SstvMode.Robot36 => (320, 240),
            SstvMode.Pd120 or SstvMode.Pd180 or SstvMode.Pd240 => (640, 496),
            SstvMode.Pd160 => (512, 400),
            SstvMode.Pd290 => (800, 616),
            _ => (320, 256),
        };

        public static string Label(SstvMode mode) => mode switch
        {
            SstvMode.MartinM1 => "Martin M1",
            SstvMode.ScottieS1 => "Scottie S1",
            SstvMode.Robot36 => "Robot 36",
            SstvMode.MartinM2 => "Martin M2",
            SstvMode.ScottieS2 => "Scottie S2",
            SstvMode.ScottieDX => "Scottie DX",
            SstvMode.MartinM3 => "Martin M3", SstvMode.MartinM4 => "Martin M4",
            SstvMode.Wraase120 => "Wraase SC2-120", SstvMode.Wraase180 => "Wraase SC2-180",
            SstvMode.PasokonP3 => "Pasokon P3", SstvMode.PasokonP5 => "Pasokon P5", SstvMode.PasokonP7 => "Pasokon P7",
            SstvMode.Robot8Bw => "Robot 8 BW", SstvMode.Robot12Bw => "Robot 12 BW", SstvMode.Robot24Bw => "Robot 24 BW",
            SstvMode.Robot24 => "Robot 24", SstvMode.Robot72 => "Robot 72", SstvMode.Fax480 => "FAX480",
            SstvMode.Pd50 => "PD50", SstvMode.Pd90 => "PD90", SstvMode.Pd120 => "PD120", SstvMode.Pd160 => "PD160",
            SstvMode.Pd180 => "PD180", SstvMode.Pd240 => "PD240", SstvMode.Pd290 => "PD290",
            _ => mode.ToString(),
        };

        // Conventional HF SSTV calling frequencies (IARU Region 1/Europe): SSTV is by long-standing
        // convention transmitted on USB on every HF band - even 80m/40m, where voice SSB would be
        // LSB (this app forces USB for the SSTV panel regardless of band, matching that convention -
        // see SpectrumViewModel.DisplayMode). No VHF/FM entry: FM SSTV needs FM demodulation, a
        // different signal path this decoder (audio-tone SSTV over an SSB passband) doesn't cover.
        public static readonly FrequencyPreset[] SuggestedFrequencies =
        {
            new("80m", 3_730_000L),
            new("40m", 7_171_000L),
            new("20m", 14_230_000L),
            new("17m", 18_117_000L),
            new("15m", 21_340_000L),
            new("10m", 28_680_000L),
            new("70cm ISS (FM)", 437_550_000L), // the ISS sends SSTV (Robot 36) on 437.550 MHz NFM during its ARISS series since April 2026 (it used PD120 on 145.800 MHz until 2025)
        };
    }

    // A saved reception: one PNG file in the gallery folder plus what we know about it.
    public record SstvImageInfo(string FilePath, DateTime ReceivedUtc, SstvMode Mode, int Width, int Height, bool Partial);
}
