using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class GoesFalseColorTests
    {
        [Fact]
        public void False_colour_has_the_size_of_the_infrared_channel_and_is_black_without_data()
        {
            var visible = new ushort[16]; visible[0] = ushort.MaxValue;
            for (var i = 2; i < 16; i++) visible[i] = 20000;
            var infrared = new ushort[] { 30000, 30000, 30000, 30000 };
            var rgb = GoesGrb.FalseColor(visible, 4, 4, infrared, 2, 2);
            Assert.Equal(12, rgb.Length);
            Assert.True(rgb[0] == 0 && rgb[1] == 0 && rgb[2] == 0);
            Assert.True(rgb[3] + rgb[4] + rgb[5] > 0);
        }
    }
}
