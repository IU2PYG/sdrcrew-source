using System;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class AntennaPointingTests
    {
        private static byte[] Signal(double amplitude, double hz)
        {
            var rnd = new Random(1);
            var b = new byte[144_000];
            for (var i = 0; i < b.Length / 2; i++)
            {
                var a = 2 * Math.PI * hz * i / 288_000;
                b[2 * i] = (byte)Math.Round(127.5 + amplitude * Math.Cos(a) + (rnd.NextDouble() - 0.5) * 20);
                b[2 * i + 1] = (byte)Math.Round(127.5 + amplitude * Math.Sin(a) + (rnd.NextDouble() - 0.5) * 20);
            }
            return b;
        }

        [Fact]
        public void A_stronger_carrier_reads_higher_and_at_its_offset()
        {
            var noise = AntennaPointing.Measure(Signal(0, 0), 288_000);
            var weak = AntennaPointing.Measure(Signal(2, 30_000), 288_000);
            var strong = AntennaPointing.Measure(Signal(20, 30_000), 288_000);
            Assert.True(noise.Db < 5, noise.Db.ToString());
            Assert.True(weak.Db > noise.Db + 5);
            Assert.True(strong.Db > weak.Db + 15);
            Assert.InRange(strong.OffsetHz, 29_900, 30_100);
        }
    }
}
