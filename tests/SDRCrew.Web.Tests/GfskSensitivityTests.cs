using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests
{
    /// <summary>Frames recovered from a simulated 9600 baud GFSK/GMSK AX.25 downlink at different Eb/N0, with a frequency offset and a Doppler ramp.</summary>
    public class GfskSensitivityTests
    {
        private readonly ITestOutputHelper _out;
        public GfskSensitivityTests(ITestOutputHelper o) => _out = o;

        private static int Decode(double ebN0, double bt, double dev, bool g3, int seed, double offset, double drift, out int total)
        {
            const int rate = 288_000; const int frames = 12;
            var list = Enumerable.Range(0, frames).Select(i => GfskLink.Ax25(seed * 100 + i)).ToList();
            total = frames;
            var iq = GfskLink.Iq(GfskLink.Bits(list, g3), rate, 9600, bt, dev, offset, drift, ebN0, seed);
            var f = Path.Combine(Path.GetTempPath(), "sdrcrew_gfsk_" + Guid.NewGuid().ToString("N") + ".cu8");
            var outDir = f + "_out"; File.WriteAllBytes(f, iq);
            try
            {
                var got = new HashSet<string>();
                SatIqPostDecoder.Decode(f, outDir, rate, null, fr => got.Add(Convert.ToHexString(fr)));
                return list.Count(x => got.Contains(Convert.ToHexString(x.Take(x.Length - 2).ToArray())));
            }
            finally { try { File.Delete(f); Directory.Delete(outDir, true); } catch { } }
        }

        /// <summary>
        /// The recording is 288 kS/s wide, the signal 15 kHz of it. Before the front end that follows the signal and cuts the band to it was added, this simulation gave
        /// 0 frames out of 36 at every level up to Eb/N0 20 dB (the discriminator was fed the whole band); now all are recovered from 14 dB (GMSK) and 12 dB (GFSK).
        /// </summary>
        [Theory]
        [InlineData(0.5, 2400.0, false, 17.0, 36)]      // GMSK 9600, BT 0.5, modulation index 0.5
        [InlineData(0.5, 3000.0, true, 14.0, 35)]       // G3RUH-style GFSK, scrambled
        public void NarrowFrontEndRecoversWeakSignals(double bt, double dev, bool g3, double ebN0, int atLeast)
        {
            int ok = 0, all = 0;
            for (var seed = 1; seed <= 3; seed++) { ok += Decode(ebN0, bt, dev, g3, seed, 6000, -1500, out var t); all += t; }
            _out.WriteLine($"{ok}/{all} at {ebN0} dB");
            Assert.True(ok >= atLeast, $"{ok}/{all} frames at Eb/N0 {ebN0} dB");
        }

        [Theory]
        [InlineData(0.5, 2400.0, false)]
        [InlineData(0.5, 3000.0, true)]
        public void SensitivityCurve(double bt, double dev, bool g3)
        {
            var line = new List<string>();
            foreach (var eb in new[] { 8.0, 10.0, 12.0, 14.0, 17.0, 20.0 })
            {
                int ok = 0, all = 0;
                for (var seed = 1; seed <= 3; seed++) { ok += Decode(eb, bt, dev, g3, seed, 6000, -1500, out var t); all += t; }
                line.Add($"{eb:0} dB: {ok}/{all}");
            }
            _out.WriteLine($"BT {bt} dev {dev} g3ruh {g3}:  " + string.Join("   ", line));
        }
    }
}
