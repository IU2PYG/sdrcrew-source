using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class AmLevelTests
    {
        // AM audio used to be held at a peak of 0.3 by the AGC, well under FM voice (about 0.8 of full scale): users found it far too quiet.
        [Fact]
        public void AmVoicePeaksReachAComparableLevelToFm()
        {
            var demod = new Demodulator();
            demod.SetMode(DemodMode.Am);
            const int rate = Demodulator.InputSampleRateHz;
            var n = rate;                       // 1 s
            var x = new float[2 * n];
            for (var i = 0; i < n; i++)
                x[2 * i] = (float)(0.2 * (1 + 0.8 * Math.Sin(2 * Math.PI * 1000.0 * i / rate)));
            var pcm = new List<short>();
            demod.ProcessFloat(x, n, pcm);
            var tail = pcm.Skip(pcm.Count / 2).Select(v => Math.Abs((int)v)).ToList();
            Assert.True(tail.Count > 1000);
            Assert.InRange(tail.Max(), 0.5 * short.MaxValue, short.MaxValue);
        }
    }
}
