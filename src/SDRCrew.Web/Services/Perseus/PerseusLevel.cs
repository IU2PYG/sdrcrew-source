using System;

namespace SDRCrew.Web.Services.Perseus
{
    /// <summary>
    /// What the S-meters need to know about the Perseus front end. The receiver has no tuner gain: the only analogue stage the app sets is the switched
    /// attenuator (0, 10, 20, 30 dB), chosen from the RTL-style gain slider; the 24-bit stream is otherwise the ADC itself.
    /// </summary>
    public static class PerseusLevel
    {
        /// <summary>Level at the antenna socket that fills the ADC with the attenuator at 0 dB and the preamplifier off, in dBm. Published test reports give the clipping
        /// point of the original Perseus between -3 and -6 dBm; -6 is used (the Perseus22 data sheet gives -7 dBm). Good to a few dB, which the per-tab calibration offset absorbs.</summary>
        public const double FullScaleDbm = -6;

        /// <summary>The attenuator setting for the given gain command (the same mapping the server applies to the receiver).</summary>
        public static int AttenuationDb(bool gainAuto, int gainTenthsDb, int topTenthsDb)
        {
            var frac = gainAuto ? 1.0 : Math.Clamp(gainTenthsDb / (double)Math.Max(1, topTenthsDb), 0, 1);
            return frac > 0.75 ? 0 : frac > 0.5 ? 10 : frac > 0.25 ? 20 : 30;
        }
    }
}
