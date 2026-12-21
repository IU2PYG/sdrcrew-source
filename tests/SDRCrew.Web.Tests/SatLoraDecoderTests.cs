using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests
{
    public class SatLoraDecoderTests
    {
        private readonly ITestOutputHelper _out; public SatLoraDecoderTests(ITestOutputHelper o) => _out = o;

        private static string Recording(byte[] payload, int sf, int cr, int bw, double offsetHz, double snrDb, int seed)
        {
            const int os = 8; var rate = (double)bw * os; var rnd = new Random(seed);
            var iq = LoraNativeTests.ToBand(LoraNativeTests.BuildFrame(payload, sf, cr, bw, 0x12, os), os, bw, rate, 0, offsetHz, snrDb, 6000, 30000, rnd);
            var path = Path.Combine(Path.GetTempPath(), "sdrcrew_lora_" + Guid.NewGuid().ToString("N") + ".cu8");
            var b = new byte[iq.Length]; for (var i = 0; i < iq.Length; i++) b[i] = (byte)Math.Clamp(Math.Round(127.5 + iq[i] * 300), 0, 255);
            File.WriteAllBytes(path, b); return path;
        }

        [Theory]
        [InlineData(9, 1, 125_000, 4000.0)]      // a Doppler shift of a few kHz
        [InlineData(10, 2, 125_000, -3000.0)]
        [InlineData(8, 1, 250_000, 6000.0)]
        [InlineData(11, 4, 62_500, 1500.0)]
        public void FindsAFrameWhateverTheSettingsAreAndWithOffset(int sf, int cr, int bw, double offset)
        {
            var payload = new byte[18]; new Random(sf).NextBytes(payload);
            var f = Recording(payload, sf, cr, bw, offset, 12, sf);
            try
            {
                var frames = SatLoraDecoder.Decode(f, bw * 8);
                _out.WriteLine(string.Join("\n", frames.Select(SatLoraDecoder.Describe)));
                Assert.Contains(frames, x => x.Payload.SequenceEqual(payload) && x.SpreadingFactor == sf && x.BandwidthHz == bw && x.CodingRate == cr);
            }
            finally { File.Delete(f); }
        }

        [Fact]
        public void NoiseGivesNoFrames()
        {
            var path = Path.Combine(Path.GetTempPath(), "sdrcrew_lora_noise_" + Guid.NewGuid().ToString("N") + ".cu8");
            var rnd = new Random(5); var b = new byte[2_000_000]; for (var i = 0; i < b.Length; i++) b[i] = (byte)Math.Clamp(127.5 + 20 * LoraNativeTests.Gauss(rnd), 0, 255);
            File.WriteAllBytes(path, b);
            try { Assert.Empty(SatLoraDecoder.Decode(path, 1_000_000)); } finally { File.Delete(path); }
        }
    }
}
