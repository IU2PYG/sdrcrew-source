using System;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    /// <summary>Real frames from the SatNOGS network (CC BY-SA 4.0).</summary>
    public class SatBotanSledgeTests
    {
        private static string Text(string hex) => string.Join("\n", SatBinaryBeacons.Describe(Convert.FromHexString(hex)));

        [Fact]
        public void Botan_housekeeping()
        {
            var t = Text("94A662B29AB26094A662B2A0A86103F04211FF00000433172011008005F805AD05CD05DF05A705BB2905FE0C5D0D7F0D560BCB0DAE0102010101A694079D930253CE010000900B01050000F7E0007F4A180000000005");
            Assert.Contains("BOTAN", t); Assert.Contains("128 ", t); Assert.Contains("17:32:23", t); Assert.Contains("1528 / 1453 / 1485", t);
        }

        [Fact]
        public void Sledge_batteries_and_power()
        {
            var t = Text("828486888A8CE08AA68EA66062E103F0BC6280106CBF4085EB6D410101000100809443000023434F00780D1B2F8540F8536B40D7A33840736885406ABC6E410101000100009B4300001F436D00EBFF010101000FFF0000004100000088") + "\n" + Text("828486888A8CE08AA68EA66062E103F0BC62801008F1C04200816AEE6396000000000000000080E598BBDA4101000100000000000000C2000000C200080004001A001E00E6002300D1227B4033337B409AD98242370000000000000088");
            Assert.Contains("14.87 V", t); Assert.Contains("14.92 V", t); Assert.Contains("2026-11-06 23:32:38 UTC", t); Assert.Contains("1 0 1 0 0 0 0 0 0", t);
        }
    }
}
