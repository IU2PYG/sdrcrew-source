using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class SatSpectrogramTests
    {
        private static string Tone(double hz, int rate, int seconds)
        {
            var path = Path.Combine(Path.GetTempPath(), "sdrcrew_spec_" + Guid.NewGuid().ToString("N") + ".cu8");
            var rnd = new Random(1); var n = rate * seconds; var b = new byte[n * 2];
            for (var i = 0; i < n; i++)
            {
                var ph = 2 * Math.PI * hz * i / rate;
                b[2 * i] = (byte)Math.Clamp(127.5 + 60 * Math.Cos(ph) + rnd.NextDouble() * 8 - 4, 0, 255);
                b[2 * i + 1] = (byte)Math.Clamp(127.5 + 60 * Math.Sin(ph) + rnd.NextDouble() * 8 - 4, 0, 255);
            }
            File.WriteAllBytes(path, b); return path;
        }

        [Theory]
        [InlineData(72000.0, 384)]      // a quarter of the rate above the centre: three quarters across
        [InlineData(-72000.0, 128)]
        [InlineData(0.0, 256)]
        public void CarrierShowsInTheRightColumn(double hz, int column)
        {
            var f = Tone(hz, 288_000, 2);
            try
            {
                var db = SatSpectrogram.Compute(f, 40);
                Assert.Equal(40, db.Length);
                var avg = new double[SatSpectrogram.Columns];
                foreach (var row in db) for (var c = 0; c < avg.Length; c++) avg[c] += row[c] / db.Length;
                var peak = Array.IndexOf(avg, avg.Max());
                Assert.InRange(peak, column - 1, column + 1);
                Assert.True(avg.Max() - avg.OrderBy(x => x).ElementAt(avg.Length / 2) > 30);      // far above the floor
            }
            finally { File.Delete(f); }
        }

        [Fact]
        public void RenderWritesAPngAndRefusesTinyFiles()
        {
            var f = Tone(10000, 288_000, 1); var png = f + ".png";
            try
            {
                Assert.True(SatSpectrogram.Render(f, png));
                var head = File.ReadAllBytes(png).Take(8).ToArray();
                Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, head);
                var tiny = f + ".tiny"; File.WriteAllBytes(tiny, new byte[100]);
                Assert.False(SatSpectrogram.Render(tiny, tiny + ".png")); File.Delete(tiny);
            }
            finally { File.Delete(f); File.Delete(png); }
        }
    }
}
