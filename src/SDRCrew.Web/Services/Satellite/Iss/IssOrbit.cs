using System;
using System.Globalization;

namespace SDRCrew.Web.Services.Satellite.Iss
{
    /// <summary>
    /// Orbital facts of the ISS computed from its two-line elements (NORAD 25544) and, for the altitude and the point under the station, from the SGP4 position now:
    /// period and orbits per day from the mean motion, speed from the vis-viva equation at the current radius, inclination and element epoch from the lines.
    /// Nothing here is typed in: when the elements are missing the tab says so.
    /// </summary>
    public sealed record IssOrbit(DateTime EpochUtc, double InclinationDeg, double PeriodMin, double OrbitsPerDay, double AltitudeKm, double SpeedKmS, double LatDeg, double LonDeg);

    public static class IssOrbitCalc
    {
        private const double Mu = 398600.4418, EarthRadiusKm = 6378.137;

        public static IssOrbit? From(string l1, string l2, SatPosition? pos)
        {
            try
            {
                if (l1.Length < 32 || l2.Length < 63 || pos == null) return null;
                var yy = int.Parse(l1.Substring(18, 2), CultureInfo.InvariantCulture); var year = yy < 57 ? 2000 + yy : 1900 + yy;
                var day = double.Parse(l1.Substring(20, 12), CultureInfo.InvariantCulture);
                var epoch = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day - 1);
                var incl = double.Parse(l2.Substring(8, 8), CultureInfo.InvariantCulture); var n = double.Parse(l2.Substring(52, 11), CultureInfo.InvariantCulture);
                if (n <= 0) return null;
                var w = n * 2 * Math.PI / 86400; var a = Math.Cbrt(Mu / (w * w)); var r = EarthRadiusKm + pos.AltKm;
                var v = Math.Sqrt(Mu * (2 / r - 1 / a));
                return new IssOrbit(epoch, incl, 1440 / n, n, pos.AltKm, v, pos.LatDeg, pos.LonDeg);
            }
            catch (Exception) { return null; }
        }
    }
}
