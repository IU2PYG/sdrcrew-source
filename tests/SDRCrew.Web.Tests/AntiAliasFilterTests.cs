using SDRCrew.Web.Services.Dsp;
using Xunit;

namespace SDRCrew.Web.Tests;

public class AntiAliasFilterTests
{
    private static double Gain(double hz, int rate)
    {
        var f = new AntiAliasFilter(rate, 5200); double inSq = 0, outSq = 0;
        for (var n = 0; n < rate; n++)
        {
            var x = 10000 * Math.Sin(2 * Math.PI * hz * n / rate); var y = f.Process(x);
            if (n > 1000) { inSq += x * x; outSq += y * y; }
        }
        return 10 * Math.Log10(outSq / inSq);
    }

    [Fact] public void Passes_the_ft8_band_and_removes_what_would_fold_into_it()
    {
        Assert.True(Gain(1500, 48000) > -0.5);       // FT8 audio untouched
        Assert.True(Gain(3000, 48000) > -0.5);
        Assert.True(Gain(9000, 48000) < -60);        // folds to 3 kHz at 12 kHz sampling
        Assert.True(Gain(15000, 48000) < -60);
        Assert.True(Gain(9000, 44100) < -60);
    }
}
