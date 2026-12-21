using SDRCrew.Web.Services.Perseus;
using SDRCrew.Web.Services.Sources;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class PerseusLevelTests
    {
        // The slider top of the RTL scale is 496 tenths of a dB.
        [Theory]
        [InlineData(true, 0, 0)]       // auto: no attenuation
        [InlineData(false, 496, 0)]
        [InlineData(false, 300, 10)]   // 0.60
        [InlineData(false, 200, 20)]   // 0.40
        [InlineData(false, 50, 30)]
        [InlineData(false, 0, 30)]
        public void AttenuationFollowsTheSlider(bool auto, int tenths, int expectedDb)
            => Assert.Equal(expectedDb, PerseusLevel.AttenuationDb(auto, tenths, 496));

        [Fact]
        public void PerseusIsRecognisedAndFullScaleIsItsOwn()
        {
            Assert.True(ExtraSources.IsPerseus(ExtraSources.PerseusIndex));
            Assert.InRange(PerseusLevel.FullScaleDbm, -10, 0);
        }
    }
}
