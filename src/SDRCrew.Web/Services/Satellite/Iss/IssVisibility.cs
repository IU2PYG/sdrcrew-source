using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite.Iss
{
    /// <summary>One instant of a pass: where the satellite is in the sky of the observer and above the ground.</summary>
    public sealed record PassSample(DateTime Utc, double AzDeg, double ElDeg, double SatLat, double SatLon, double AltKm, double RangeKm = 0);

    public enum IssVisKind
    {
        /// <summary>Above the minimum elevation, in sunlight, and the observer's sky is dark enough: it can be seen with the naked eye if the weather allows.</summary>
        Visible,
        /// <summary>The station is in the shadow of the Earth during the whole pass.</summary>
        SatInShadow,
        /// <summary>The station is lit but the observer's sky is too bright (day or twilight).</summary>
        SkyBright,
        /// <summary>It is lit at one time and the sky is dark at another, but never together.</summary>
        NotTogether,
    }

    public sealed record IssVisibility(IssVisKind Kind, DateTime? FromUtc, DateTime? ToUtc, double? MaxElDeg, double SunAltDeg);

    /// <summary>
    /// Whether an ISS pass can be seen with the naked eye. This is geometry and astronomy only: the Sun from a low-precision formula (Astronomical Almanac, about 0.01 degree), the Earth's
    /// shadow as a cylinder (good to a few seconds at the shadow edge), the observer's sky dark when the Sun is more than 6 degrees below the horizon, and the station above 10 degrees.
    /// The weather is NOT known here: "visible" always means "visible if the sky is clear". Brightness is not estimated.
    /// </summary>
    public static class IssVisibilityCalc
    {
        public const double MinElevationDeg = 10, DarkSunAltDeg = -6;
        private const double A = 6378.137, E2 = 0.00669437999014;

        /// <summary>Unit vector towards the Sun in the Earth-fixed frame (x through the Greenwich meridian on the equator).</summary>
        public static (double X, double Y, double Z) SunEcef(DateTime utc)
        {
            var jd = utc.ToUniversalTime().Subtract(new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays;       // days since J2000.0
            var L = Rad(280.460 + 0.9856474 * jd); var g = Rad(357.528 + 0.9856003 * jd);
            var lam = L + Rad(1.915) * Math.Sin(g) + Rad(0.020) * Math.Sin(2 * g); var eps = Rad(23.439 - 0.0000004 * jd);
            var ra = Math.Atan2(Math.Cos(eps) * Math.Sin(lam), Math.Cos(lam)); var dec = Math.Asin(Math.Sin(eps) * Math.Sin(lam));
            double x = Math.Cos(dec) * Math.Cos(ra), y = Math.Cos(dec) * Math.Sin(ra), z = Math.Sin(dec);
            var th = Rad(280.46061837 + 360.98564736629 * jd);                                                              // Greenwich sidereal angle
            return (x * Math.Cos(th) + y * Math.Sin(th), -x * Math.Sin(th) + y * Math.Cos(th), z);
        }

        /// <summary>Elevation of the Sun above the observer's horizon, degrees (no refraction).</summary>
        public static double SunAltitudeDeg(DateTime utc, double latDeg, double lonDeg)
        {
            var s = SunEcef(utc); var la = Rad(latDeg); var lo = Rad(lonDeg);
            var up = (X: Math.Cos(la) * Math.Cos(lo), Y: Math.Cos(la) * Math.Sin(lo), Z: Math.Sin(la));
            return Deg(Math.Asin(Math.Clamp(s.X * up.X + s.Y * up.Y + s.Z * up.Z, -1, 1)));
        }

        /// <summary>True if a body at geodetic latitude/longitude/height is in sunlight (cylindrical Earth shadow).</summary>
        public static bool IsSunlit(DateTime utc, double latDeg, double lonDeg, double altKm)
        {
            var la = Rad(latDeg); var lo = Rad(lonDeg); var sl = Math.Sin(la); var n = A / Math.Sqrt(1 - E2 * sl * sl);
            double x = (n + altKm) * Math.Cos(la) * Math.Cos(lo), y = (n + altKm) * Math.Cos(la) * Math.Sin(lo), z = (n * (1 - E2) + altKm) * sl;
            var s = SunEcef(utc); var along = x * s.X + y * s.Y + z * s.Z;
            if (along >= 0) return true;                                                                                    // on the sunny side of the Earth
            var r2 = x * x + y * y + z * z; return Math.Sqrt(Math.Max(0, r2 - along * along)) > A;                          // outside the shadow cylinder
        }

        public static IssVisibility Analyze(IReadOnlyList<PassSample> samples, double obsLat, double obsLon)
        {
            DateTime? from = null, to = null; double? maxEl = null; var lit = false; var dark = false; var sunAtMax = double.NaN; var best = -1.0;
            foreach (var p in samples)
            {
                if (p.ElDeg < MinElevationDeg) continue;
                var sunAlt = SunAltitudeDeg(p.Utc, obsLat, obsLon); var isLit = IsSunlit(p.Utc, p.SatLat, p.SatLon, p.AltKm); var isDark = sunAlt < DarkSunAltDeg;
                lit |= isLit; dark |= isDark; if (p.ElDeg > best) { best = p.ElDeg; sunAtMax = sunAlt; }
                if (isLit && isDark) { from ??= p.Utc; to = p.Utc; maxEl = Math.Max(maxEl ?? 0, p.ElDeg); }
            }
            if (from != null) return new IssVisibility(IssVisKind.Visible, from, to, maxEl, sunAtMax);
            var kind = !lit ? IssVisKind.SatInShadow : !dark ? IssVisKind.SkyBright : IssVisKind.NotTogether;
            return new IssVisibility(kind, null, null, null, sunAtMax);
        }

        private static double Rad(double d) => d * Math.PI / 180; private static double Deg(double r) => r * 180 / Math.PI;
    }
}
