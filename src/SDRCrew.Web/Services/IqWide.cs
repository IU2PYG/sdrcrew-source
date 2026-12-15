using System;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// The 16-bit sample format of the hub. The rtl_tcp protocol carries 8-bit samples, which is all an RTL-SDR has, but an RSP (14 bit), a Perseus (24 bit
    /// DDC output) or an Airspy (12 bit) throw most of what they measured away when it is squeezed into 8: the quantisation noise then sits only about 58 dB
    /// under the whole band's power and weak signals disappear under it on HF. A client that can use more sends <see cref="Command"/> (0xF0, parameter 1) and
    /// the servers that support it (<see cref="RtlTcpHub.SupportsWide"/>: our own servers for those receivers) answer with signed 16-bit little-endian I/Q
    /// pairs instead. The level is normalised exactly like the 8-bit stream, only to <see cref="TargetRms"/> of full scale, and the client multiplies by
    /// <see cref="ClientGain"/> to get back to the level (and the headroom) the rest of the program was tuned for.
    /// </summary>
    internal static class IqWide
    {
        public const byte Command = 0xF0;
        /// <summary>rms of the 16-bit stream, as a fraction of full scale (about -16.5 dBFS: 13 dB of headroom for the peaks).</summary>
        public const float TargetRms = 0.15f;
        /// <summary>The 8-bit stream was normalised to an rms of 0.07 of full scale; this brings a 16-bit sample (as +-1) back to that.</summary>
        public const float ClientGain = 0.07f / TargetRms;

        public static void ToInt16(float[] x, int count, byte[] dst, ref float scale)
        {
            double sum = 0;
            for (var i = 0; i < 2 * count; i++) sum += x[i] * x[i];
            var rms = (float)Math.Sqrt(sum / (2 * count)) + 1e-9f;
            var wanted = Math.Min(TargetRms / rms, 4000f);
            if (scale == 0) scale = wanted;
            else if (wanted < scale) scale = Math.Max(wanted, scale * 0.5f);      // louder than expected: come down quickly
            else scale += (wanted - scale) * 0.02f;                              // quieter: go up slowly
            var k = 32767f * scale;
            for (var i = 0; i < 2 * count; i++)
            {
                var v = k * x[i];
                var s = v <= -32768f ? (short)-32768 : v >= 32767f ? (short)32767 : (short)Math.Round(v);
                dst[2 * i] = (byte)s; dst[2 * i + 1] = (byte)(s >> 8);
            }
        }
    }
}
