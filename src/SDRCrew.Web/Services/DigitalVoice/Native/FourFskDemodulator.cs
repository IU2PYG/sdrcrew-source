namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>Symbol levels of the 4-level FSK protocols (nominally -3, -1, +1, +3), as <see cref="DsdNeoChannel"/> puts them out.</summary>
    public static class FourFskDemodulator
    {
        /// <summary>Nearest nominal level (-3, -1, 1, 3).</summary>
        public static int Slice(double level) => level >= 2 ? 3 : level >= 0 ? 1 : level >= -2 ? -1 : -3;

        /// <summary>DMR / P25 / NXDN / YSF dibit of a level: +3 -> 01, +1 -> 00, -1 -> 10, -3 -> 11.</summary>
        public static int Dibit(double level) => Slice(level) switch { 3 => 1, 1 => 0, -1 => 2, _ => 3 };
    }
}
