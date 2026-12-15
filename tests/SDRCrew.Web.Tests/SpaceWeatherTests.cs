using System;
using System.Linq;
using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class SpaceWeatherTests
    {
        [Theory]
        [InlineData(1.3e-8, "A1.3")] [InlineData(5.56e-7, "B5.6")] [InlineData(1.4e-6, "C1.4")] [InlineData(2.5e-5, "M2.5")] [InlineData(1.2e-4, "X1.2")] [InlineData(0, "")]
        public void Xray_class_follows_the_goes_scale(double flux, string expected) => Assert.Equal(expected, SpaceWeather.XrayClassOf(flux));

        [Theory]
        [InlineData(0.33, 0)] [InlineData(4.33, 0)] [InlineData(5.0, 1)] [InlineData(6.0, 2)] [InlineData(7.0, 3)] [InlineData(8.0, 4)] [InlineData(9.0, 5)]
        public void G_scale_from_kp(double kp, int g) => Assert.Equal(g, SpaceWeather.GScaleOfKp(kp));

        [Fact]
        public void Feeds_of_noaa_swpc_are_parsed()
        {
            var kp = SpaceWeather.ParseKp("[{\"time_tag\":\"2026-11-29T00:00:00\",\"Kp\":3.00,\"a_running\":15,\"station_count\":8},{\"time_tag\":\"2026-11-29T03:00:00\",\"Kp\":3.67,\"a_running\":22,\"station_count\":8}]")!.Value;
            Assert.Equal(3.67, kp.Kp); Assert.Equal(new DateTime(2026, 11, 29, 3, 0, 0), kp.Time);
            Assert.Equal(413, SpaceWeather.ParseSummary("[{\"proton_speed\": 413, \"time_tag\": \"2026-12-06T22:18:00Z\"}]", "proton_speed"));
            Assert.Equal(-7, SpaceWeather.ParseSummary("[{\"bt\": 12, \"bz_gsm\": -7, \"time_tag\": \"x\"}]", "bz_gsm"));
            var x = SpaceWeather.ParseXray("[{\"flux\": 1.4e-08, \"energy\": \"0.05-0.4nm\"}, {\"flux\": 5.5e-07, \"energy\": \"0.1-0.8nm\"}]");
            Assert.Equal(5.5e-7, x);
            var sc = SpaceWeather.ParseScales("{\"0\": {\"R\": {\"Scale\": \"1\"}, \"S\": {\"Scale\": \"0\"}, \"G\": {\"Scale\": \"2\"}}, \"1\": {}}");
            Assert.Equal((1, 0, 2), sc);
            Assert.Null(SpaceWeather.ParseSummary("[]", "x"));
        }

        [Fact]
        public void Meaning_mentions_storms_and_stays_calm_otherwise()
        {
            var storm = new SpaceWeatherData(6, null, 600, 15, -12, 90, 3e-6, 0, 0, 2, DateTime.UtcNow);
            var t = SpaceWeather.Meaning(storm, true);
            Assert.Contains(t, s => s.Contains("G2")); Assert.Contains(t, s => s.Contains("Bz")); Assert.Contains(t, s => s.Contains("basso"));
            var calm = new SpaceWeatherData(1, null, 400, 5, 1, 160, 1e-7, 0, 0, 0, DateTime.UtcNow);
            var c = SpaceWeather.Meaning(calm, false);
            Assert.Contains(c, s => s.Contains("No major")); Assert.Contains(c, s => s.Contains("High solar flux"));
        }
    }
}
