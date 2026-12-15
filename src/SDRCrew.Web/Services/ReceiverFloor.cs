using System;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// The noise the RTL dongle's own converter puts in the stream whatever the gain, so an S-meter does not mistake it for a signal.
    /// Measured on an RTL2838/R820T at 430 MHz with the hub's level meter (the one behind the S-meters): -45 dBFS over the whole 2.048 MHz passband
    /// (-65 dBFS in a 25 kHz channel), flat from 0 to about 28 dB of tuner gain; only above that the aerial's own noise rises out of it. The S-meter takes the
    /// gain off the level, so that floor read S7 at 0 dB and S3 at 50 dB for the same empty channel.
    /// </summary>
    public static class ReceiverFloor
    {
        public const double AdcFloorTotalDbfs = -45.5;

        /// <summary>Only an RTL dongle (indexes 0-59; not a recording, a network source, an RSP, an Airspy or a HackRF) has this floor.</summary>
        public static bool HasAdcFloor(int deviceIndex) => deviceIndex >= 0 && deviceIndex < Sources.ExtraSources.FileBase;

        /// <summary>The floor in a bandwidth, in dBFS.</summary>
        public static double FloorDbfs(double bandwidthHz, double sampleRateHz) => AdcFloorTotalDbfs + 10 * Math.Log10(Math.Min(bandwidthHz, sampleRateHz) / sampleRateHz);

        /// <summary>
        /// The level of the signal alone (dBFS): the measured level with the converter's noise in the same bandwidth taken off. Within 1.8 dB of the floor nothing can be told apart
        /// from it: the result is then the level 3 dB under the floor (so it joins up with the values just above) and <paramref name="atLimit"/> is true - the signal is at most
        /// about that strong.
        /// </summary>
        public static double NetDbfs(int deviceIndex, double dbfs, double bandwidthHz, double sampleRateHz, out bool atLimit)
        {
            atLimit = false;
            if (!HasAdcFloor(deviceIndex) || bandwidthHz <= 0 || sampleRateHz <= 0) return dbfs;
            var floor = Math.Pow(10, FloorDbfs(bandwidthHz, sampleRateHz) / 10);
            var measured = Math.Pow(10, dbfs / 10);
            if (measured < 1.5 * floor) { atLimit = true; return 10 * Math.Log10(0.5 * floor); }
            return 10 * Math.Log10(measured - floor);
        }
    }
}
