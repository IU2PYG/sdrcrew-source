using System;

namespace SDRCrew.Web.Services.Sonde
{
    /// <summary>Where a sonde is seen from the receiver: ground distance, bearing, elevation above the horizon and the straight-line distance.</summary>
    public sealed record SondeFinderResult(double DistanceKm, double BearingDeg, double ElevationDeg, double SlantKm);

    public static class SondeFinder
    {
        private const double EarthRadiusM = 6371000;

        /// <summary>Spherical earth: the elevation takes the curvature into account, so a sonde 100 km away at 20 km height is a few degrees up, not 11.</summary>
        public static SondeFinderResult Compute(double homeLat, double homeLon, double homeAltM, double lat, double lon, double altM)
        {
            const double rad = Math.PI / 180;
            var p1 = homeLat * rad; var p2 = lat * rad; var dl = (lon - homeLon) * rad;
            var cosG = Math.Sin(p1) * Math.Sin(p2) + Math.Cos(p1) * Math.Cos(p2) * Math.Cos(dl);
            cosG = Math.Clamp(cosG, -1, 1);
            var gamma = Math.Acos(cosG);                                         // central angle
            var y = Math.Sin(dl) * Math.Cos(p2);
            var x = Math.Cos(p1) * Math.Sin(p2) - Math.Sin(p1) * Math.Cos(p2) * Math.Cos(dl);
            var bearing = (Math.Atan2(y, x) / rad + 360) % 360;
            var r0 = EarthRadiusM + homeAltM; var r1 = EarthRadiusM + altM;
            var slant = Math.Sqrt(Math.Max(0, r0 * r0 + r1 * r1 - 2 * r0 * r1 * cosG));
            var elevation = gamma < 1e-9 ? 90 : Math.Atan2(cosG - r0 / r1, Math.Sin(gamma)) / rad;
            return new SondeFinderResult(gamma * EarthRadiusM / 1000, bearing, elevation, slant / 1000);
        }
    }
}
