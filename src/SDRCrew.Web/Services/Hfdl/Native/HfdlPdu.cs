using System;

namespace SDRCrew.Web.Services.Hfdl.Native
{
    /// <summary>First look at the octets of a burst: is there a squitter (SPDU) or a message PDU (MPDU) whose frame check sequence is right.</summary>
    public static class HfdlPdu
    {
        public const int SpduLength = 66;

        public static string Quick(byte[] o, out bool ok)
        {
            ok = false;
            if (o.Length >= SpduLength && (o[0] & 1) == 0 && HfdlCrc.Check(o.AsSpan(0, SpduLength))) { ok = true; return "SPDU"; }
            if (o.Length >= 8 && (o[0] & 1) == 1)
                for (var len = 4; len <= 30 && len + 2 <= o.Length; len++)
                    if (HfdlCrc.Check(o.AsSpan(0, len + 2))) { ok = true; return "MPDU header " + len; }
            return "?";
        }
    }
}
