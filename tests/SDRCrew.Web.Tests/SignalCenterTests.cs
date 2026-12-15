using System;
using SDRCrew.Web.Services.Modes;
using Xunit;

namespace SDRCrew.Web.Tests;

public class SignalCenterTests
{
    private static short[] Make(double[] tones, double amp, double noiseSigma, int seconds = 6)
    {
        var rnd = new Random(5); var n = 8000 * seconds; var x = new short[n];
        for (var i = 0; i < n; i++)
        {
            double v = 0; foreach (var f in tones) v += amp * Math.Sin(2 * Math.PI * f * i / 8000);
            double u1 = 1 - rnd.NextDouble(), u2 = rnd.NextDouble(); v += noiseSigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            x[i] = (short)Math.Clamp(v, -32000, 32000);
        }
        return x;
    }

    [Fact]
    public void Finds_a_single_tone()
    {
        var r = SignalCenter.Find(Make(new[] { 1130.0 }, 3000, 1500));
        Assert.NotNull(r); Assert.InRange(r!.CenterHz, 1120, 1140);
    }

    [Fact]
    public void Finds_the_middle_of_an_fsk_pair()
    {
        var r = SignalCenter.Find(Make(new[] { 1850.0, 2020.0 }, 2500, 1500));          // 170 Hz shift
        Assert.NotNull(r); Assert.InRange(r!.CenterHz, 1925, 1945);
    }

    [Fact]
    public void Noise_alone_gives_nothing()
    {
        Assert.Null(SignalCenter.Find(Make(Array.Empty<double>(), 0, 1500)));
    }
}
