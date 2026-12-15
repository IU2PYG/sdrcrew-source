namespace SDRCrew.Web.Services
{
    // A new module starts with the dongle calibration the SDR tab already has (frequency correction and gain): the crystal
    // error of a dongle is the same whatever it listens to, and at VHF a few tens of ppm already move the signal by kHz.
    public static class DongleDefaults
    {
        public static (int PpmError, bool GainAuto, int GainTenthsDb) FromSpectrum()
        {
            try
            {
                var s = new SpectrumSettingsStore().Load();
                return (s.FrequencyCorrectionPpm, s.TunerAgc, s.ManualGainTenthsDb);
            }
            catch { return (0, true, 400); }
        }
    }
}
