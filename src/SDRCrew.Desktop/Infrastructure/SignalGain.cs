using System;
using SDRCrew.Web.Services.Sdrplay;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>
    /// The gain the S-meters take away from the measured level to estimate the signal at the antenna. For an RTL-SDR it is the tuner gain
    /// (or an assumed value under its AGC). An SDRplay RSP ignores that gain setting and runs its own stages (LNA state and IF gain
    /// reduction, with the AGC moving the latter), so for an RSP the gain the receiver really reports is used: otherwise the same carrier
    /// read S2 in one tab and S9 in another, depending only on what the tab assumed.
    /// </summary>
    public static class SignalGain
    {
        public const double AssumedAgcGainDb = 30;

        /// <summary>
        /// What a full-scale signal at the receiver's output corresponds to at the antenna with 0 dB of gain, in dBm - the constant that turns a level in dBFS and
        /// the gain in use into the dBm shown by the S-meters. -45 was worked out for the RTL dongles; the RSP is a different front end: the noise of a 25 kHz
        /// channel (about -125 dBm) measured on a tester's RSPduo at 144.8 MHz, LNA state 4, 53.5 dB total gain, came out at -70 dBFS, which gives about 0 dBm.
        /// With -45 every S-meter on an RSP sat at zero.
        /// </summary>
        public static double FullScaleDbm(int deviceIndex) =>
            SdrplayStages.IsSdrplayIndex(deviceIndex) ? 0 : SDRCrew.Web.Services.Sources.ExtraSources.IsPerseus(deviceIndex) ? SDRCrew.Web.Services.Perseus.PerseusLevel.FullScaleDbm : -45;

        public static double Effective(int deviceIndex, int directSampling, bool tunerAgc, double manualGainDb)
        {
            if (directSampling != 0) return 0;
            // Perseus: no tuner gain, only the attenuator the server sets from the same slider (a loss, so a negative gain)
            if (SDRCrew.Web.Services.Sources.ExtraSources.IsPerseus(deviceIndex))
                return -SDRCrew.Web.Services.Perseus.PerseusLevel.AttenuationDb(tunerAgc, (int)Math.Round(manualGainDb * 10), SDRCrew.Web.Services.SpectrumEngine.TunerGainStepsTenthsDb[^1]);
            if (SdrplayStages.IsSdrplayIndex(deviceIndex) && SdrplayStages.Live is { Running: true } live) return live.GainDb;
            return tunerAgc ? AssumedAgcGainDb : manualGainDb;
        }

        /// <summary>Estimated signal at the aerial in dBm: the level of the signal alone, minus the gain, plus the level that fills the ADC at 0 dB gain. The converter's own noise is taken off first (<see cref="SDRCrew.Web.Services.ReceiverFloor"/>); at its floor the reading is a limit.</summary>
        public static double Dbm(int deviceIndex, double dbfs, double bandwidthHz, double sampleRateHz, double gainDb, out bool atLimit)
            => SDRCrew.Web.Services.ReceiverFloor.NetDbfs(deviceIndex, dbfs, bandwidthHz, sampleRateHz, out atLimit) - gainDb + FullScaleDbm(deviceIndex);
    }
}
