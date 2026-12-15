using System;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// The dongle opens but its tuner does not initialise (USB I2C writes fail, "r82xx_init: failed=-9"), or it stops answering
    /// during a long operation. Anything measured through it would be garbage, so the callers refuse instead of producing
    /// wrong results. The usual cure is a physical unplug/replug, ideally into another, directly attached USB port.
    /// </summary>
    public sealed class DongleUnstableException : InvalidOperationException
    {
        public DongleUnstableException(string message) : base(message) { }
    }
}
