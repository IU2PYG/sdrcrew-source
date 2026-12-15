using System;

namespace SDRCrew.Web.Services.Sonde
{
    /// <summary>Where and when a falling sonde is expected to land: <paramref name="Seconds"/> from now, at <paramref name="Lat"/>/<paramref name="Lon"/>.</summary>
    public sealed record SondeLandingEstimate(double Lat, double Lon, double Seconds);

    /// <summary>
    /// A rough estimate of the landing of a descending radiosonde from what it reports now (altitude, vertical and horizontal speed,
    /// direction): the parachute falls slower in the thicker air, so its speed at each height is the measured one scaled by the
    /// square root of the air density ratio (standard atmosphere); the drift is the current horizontal velocity kept constant. The wind
    /// changes with height, so over a long descent the real landing can be several km away: it is a pointer, not a prediction.
    /// </summary>
    public static class SondeLanding
    {
        public static bool IsFalling(double? verticalSpeed, double? altitudeM) => verticalSpeed is double v && v < -2 && altitudeM is double a && a > 150;

        private static double Density(double h)
        {
            h = Math.Max(h, 0);
            if (h < 11_000) return 1.225 * Math.Pow(1 - 2.25577e-5 * h, 4.25588);
            return 0.3639 * Math.Exp(-(h - 11_000) / 6_340);
        }

        public static SondeLandingEstimate? Estimate(double lat, double lon, double? altitudeM, double? vertical, double? horizontal, double? headingDeg, double groundM = 0)
        {
            if (!IsFalling(vertical, altitudeM)) return null;
            var h0 = altitudeM!.Value; var v0 = Math.Abs(vertical!.Value);
            if (h0 <= groundM + 50) return null;
            var rho0 = Density(h0);
            double t = 0;
            const double step = 100;
            for (var h = h0; h > groundM; h -= step)
            {
                var mid = Math.Max(groundM, h - step / 2);
                var v = Math.Clamp(v0 * Math.Sqrt(rho0 / Density(mid)), 1.5, 300);
                t += Math.Min(step, h - groundM) / v;
            }
            var drift = (horizontal ?? 0) * t;                       // metres
            var br = (headingDeg ?? 0) * Math.PI / 180;
            const double R = 6371000;
            var dLat = drift * Math.Cos(br) / R;
            var dLon = drift * Math.Sin(br) / (R * Math.Cos(lat * Math.PI / 180));
            return new SondeLandingEstimate(lat + dLat * 180 / Math.PI, lon + dLon * 180 / Math.PI, t);
        }
    }
}
