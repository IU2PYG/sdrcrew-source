using System;
using System.Linq;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>Which SDRCrew tab can decode a signal of the database (by words in its name and modulation). Only tabs that really decode the mode are listed.</summary>
    public static class SigIdDecoders
    {
        public sealed record Target(string TabKey, string TitleIt, string TitleEn);

        private static readonly (string[] Words, Target Tab)[] Map =
        {
            (new[] { "FT8", "FT4", "WSPR", "JT65", "JT9", "PSK31", "RTTY", "SSTV", "Olivia", "MFSK", "THOR", "Hellschreiber", "Contestia", "DominoEX", "SELCAL", "NAVTEX", "SITOR", "WEFAX", "Weather Fax", "DTMF", "ZVEI" }, new("spectrum", "SDR (finestra Digitale)", "SDR (Digital window)")),
            (new[] { "APRS" }, new("aprs", "APRS", "APRS")),
            (new[] { "AIS" }, new("ais", "AIS", "AIS")),
            (new[] { "ACARS" }, new("acars", "ACARS", "ACARS")),
            (new[] { "VDL" }, new("vdl2", "VDL Mode 2", "VDL Mode 2")),
            (new[] { "HFDL" }, new("hfdl", "HFDL", "HFDL")),
            (new[] { "ADS-B", "Mode S", "Mode-S", "1090" }, new("adsb", "ADS-B", "ADS-B")),
            (new[] { "POCSAG", "FLEX", "ERMES" }, new("pager", "Pager", "Pager")),
            (new[] { "DAB" }, new("dab", "DAB", "DAB")),
            (new[] { "DRM" }, new("drm", "DRM", "DRM")),
            (new[] { "TETRA" }, new("tetra", "TETRA", "TETRA")),
            (new[] { "DMR", "P25", "NXDN", "D-STAR", "dPMR", "YSF", "System Fusion" }, new("dv", "Voce digitale", "Digital voice")),
            (new[] { "Radiosonde", "RS41", "DFM", "M10", "iMet" }, new("sonde", "Radiosonde", "Radiosondes")),
            (new[] { "NOAA APT", "APT", "LRPT", "Meteor-M", "HRPT", "Inmarsat", "Elektro", "GOES" }, new("satellite", "Satelliti", "Satellites")),
            (new[] { "VOR", "ILS", "Localizer" }, new("vor", "VOR/ILS", "VOR/ILS")),
            (new[] { "LoRa" }, new("lora", "LoRa", "LoRa")),
            (new[] { "TPMS", "rtl_433" }, new("rtl433", "Sensori 433/868", "433/868 sensors")),
            (new[] { "Broadcast FM", "FM broadcast", "WFM", "RDS" }, new("radio", "Radio FM", "FM radio")),
        };

        /// <summary>The tab that decodes this signal, or null. Whole-word match so "CW" does not fire on "CWD" and "DAB" not on "DABS".</summary>
        public static Target? For(SigIdSignal s)
        {
            var text = s.Name + " | " + string.Join(" | ", s.Modes) + " | " + string.Join(" | ", s.Modulations);
            foreach (var (words, tab) in Map)
                foreach (var w in words)
                    if (System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<![A-Za-z0-9])" + System.Text.RegularExpressions.Regex.Escape(w) + @"(?![A-Za-z0-9])", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        return tab;
            return null;
        }
    }
}
