using SDRCrew.Web.Services.Wspr;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class WsprBalloonTests
    {
        // 1A2MQP HB22 43: real balloon spot from wspr.live (2026-12-07, 14 MHz); the values are the ones its owner published
        [Fact]
        public void RealBalloonSpotGivesThePublishedValues()
        {
            var t = WsprBalloon.Decode("1A2MQP", "HB22", 43);
            Assert.NotNull(t);
            Assert.Equal("HB22HE", t!.Locator6);
            Assert.Equal(12140, t.AltitudeM);
            Assert.Equal(-15, t.TempC);
            Assert.Equal(4.90, t.BatteryV, 2);
            Assert.Equal(72, t.SpeedKnots);
            Assert.True(t.GpsLock);
            Assert.True(t.Sats8);
        }

        [Fact]
        public void OrdinaryCallsignsAreNotBalloons()
        {
            Assert.Null(WsprBalloon.Decode("IU2PYG", "JN45", 37));
            Assert.Null(WsprBalloon.Decode("K1ABC", "FN42", 30));
        }
    }
}
