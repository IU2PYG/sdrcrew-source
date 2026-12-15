using System;

namespace SDRCrew.Web.Services.Soapy
{
    /// <summary>What a receiver can tune and how much bandwidth it can sample (the manufacturers' figures; the RTL-SDR is the default).</summary>
    public sealed record SourceInfo(string Name, double MaxRateHz, double MinFreqMHz, double MaxFreqMHz, bool Wide);

    public static class SourceLimits
    {
        public static readonly SourceInfo Rtl = new("RTL-SDR", 3_200_000, 24, 1766, false);

        /// <summary>The limits of the receiver with this index (RTL-SDR dongles 0.., Soapy receivers 100..).</summary>
        public static SourceInfo For(int deviceIndex)
        {
            if (Sources.ExtraSources.IsPerseus(deviceIndex)) return new SourceInfo("Perseus", 2_000_000, 0.01, 40, false);
            if (Sources.ExtraSources.IsFile(deviceIndex) && Sources.ExtraSources.Get(deviceIndex) is { } f) return new SourceInfo("File", f.SampleRate, 0.001, 6000, false);
            if (!SoapyDevices.IsSoapyIndex(deviceIndex)) return Rtl;
            return SoapyDevices.DriverFor(deviceIndex) switch
            {
                // Airspy R2 samples 2.5 / 10 MS/s, the Mini 3 / 6: 6 is what both can do
                "airspy" => new SourceInfo("Airspy", 6_000_000, 24, 1800, true),
                "airspyhf" => new SourceInfo("Airspy HF+", 768_000, 0.009, 260, false),
                "hackrf" => new SourceInfo("HackRF", 20_000_000, 1, 6000, true),
                "sdrplay" => new SourceInfo("SDRplay", 10_000_000, 0.001, 2000, true),
                "plutosdr" => new SourceInfo("ADALM-Pluto", 20_000_000, 70, 6000, true),
                "bladerf" => new SourceInfo("bladeRF", 20_000_000, 47, 6000, true),
                "lime" => new SourceInfo("LimeSDR", 20_000_000, 0.1, 3800, true),
                "uhd" => new SourceInfo("USRP", 20_000_000, 0.001, 6000, true),
                "remote" => new SourceInfo("SoapyRemote", 10_000_000, 0.001, 6000, true),
                _ => Rtl,
            };
        }
    }
}
