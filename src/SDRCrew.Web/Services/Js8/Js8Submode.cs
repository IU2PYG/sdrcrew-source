namespace SDRCrew.Web.Services.Js8
{
    /// <summary>One JS8 speed: symbol length in samples (at 12 kHz), period, the delay of the first symbol inside the period and the Costas arrays it uses.</summary>
    public sealed record Js8Submode(char Letter, string Name, int Nsps, int Seconds, double StartDelay, int[][] Costas)
    {
        public double ToneSpacing => 12000.0 / Nsps;
        public double SymbolSeconds => Nsps / 12000.0;
        /// <summary>Bandwidth of the eight tones.</summary>
        public double Bandwidth => 8 * ToneSpacing;

        public static readonly Js8Submode A = new('A', "normal", 1920, 15, 0.5, Js8Codec.CostasOriginal);
        public static readonly Js8Submode B = new('B', "fast", 1200, 10, 0.2, Js8Codec.CostasModified);
        public static readonly Js8Submode C = new('C', "turbo", 600, 6, 0.1, Js8Codec.CostasModified);
        public static readonly Js8Submode E = new('E', "slow", 3840, 30, 0.5, Js8Codec.CostasModified);
        public static readonly Js8Submode I = new('I', "ultra", 384, 4, 0.1, Js8Codec.CostasModified);

        public static Js8Submode FromLetter(char c) => char.ToUpperInvariant(c) switch { 'B' => B, 'C' => C, 'E' => E, 'I' => I, _ => A };
    }
}
