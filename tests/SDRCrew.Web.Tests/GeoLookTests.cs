using System;
using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class GeoLookTests
    {
        // The same direction worked out with vectors: satellite minus observer, projected on the local east, north and up
        [Theory]
        [InlineData(25, 45.46, 9.19)]
        [InlineData(-15.5, 45.46, 9.19)]
        [InlineData(25, -33.9, 18.4)]
        [InlineData(-15.5, -33.9, 18.4)]
        [InlineData(143.5, 35.7, 139.7)]
        [InlineData(40, 0, 10)]
        [InlineData(-75, 40.7, -74)]
        [InlineData(-175, 21.3, 160)]
        public void Azimuth_and_elevation_agree_with_the_vector_calculation(double satellite, double lat, double lon)
        {
            double r = Math.PI / 180, phi = lat * r, lam = lon * r;
            double[] s = { 42164 * Math.Cos(satellite * r), 42164 * Math.Sin(satellite * r), 0 };
            double[] o = { 6378.137 * Math.Cos(phi) * Math.Cos(lam), 6378.137 * Math.Cos(phi) * Math.Sin(lam), 6378.137 * Math.Sin(phi) };
            double x = s[0] - o[0], y = s[1] - o[1], z = s[2] - o[2];
            var east = -Math.Sin(lam) * x + Math.Cos(lam) * y;
            var north = -Math.Sin(phi) * Math.Cos(lam) * x - Math.Sin(phi) * Math.Sin(lam) * y + Math.Cos(phi) * z;
            var up = Math.Cos(phi) * Math.Cos(lam) * x + Math.Cos(phi) * Math.Sin(lam) * y + Math.Sin(phi) * z;
            var el = Math.Atan2(up, Math.Sqrt(east * east + north * north)) / r;
            var az = (Math.Atan2(east, north) / r + 360) % 360;

            var (gotEl, gotAz) = MilsatSatellites.Look(satellite, lat, lon);
            Assert.Equal(el, gotEl, 1);
            Assert.InRange(Math.Abs((gotAz - az + 540) % 360 - 180), 0, 0.1);
        }
    }
}
