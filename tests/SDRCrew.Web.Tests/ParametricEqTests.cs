using System;
using SDRCrew.Desktop.Infrastructure;
using Xunit;

namespace SDRCrew.Web.Tests;

/// <summary>The audio equalizer of the Desktop app (compiled into this project from its own source): what it does to real sine waves at every sample rate the tabs use.</summary>
public class ParametricEqTests
{
    private static byte[] Tone(double hz, int rate, int channels, double seconds, double amp = 0.2)
    {
        var n = (int)(rate * seconds); var b = new byte[n * channels * 2];
        for (var i = 0; i < n; i++)
            for (var c = 0; c < channels; c++) { var v = (short)Math.Round(amp * 32767 * Math.Sin(2 * Math.PI * hz * i / rate)); b[(i * channels + c) * 2] = (byte)v; b[(i * channels + c) * 2 + 1] = (byte)(v >> 8); }
        return b;
    }

    private static double RmsDb(byte[] pcm, int channels, int channel, int fromFrame)
    {
        double s = 0; var n = 0;
        for (var i = fromFrame; i < pcm.Length / (2 * channels); i++) { double v = (short)(pcm[(i * channels + channel) * 2] | (pcm[(i * channels + channel) * 2 + 1] << 8)); s += v * v; n++; }
        return 10 * Math.Log10(s / n + 1e-9);
    }

    /// <summary>Runs the processor over the tone in blocks of 'block' frames, as the players do (many small Write calls).</summary>
    private static byte[] Run(ParametricEq eq, byte[] pcm, int rate, int channels, int block)
    {
        var p = new EqProcessor(rate, channels); var o = (byte[])pcm.Clone(); var step = block * channels * 2;
        for (var off = 0; off < o.Length; off += step)
        {
            var len = Math.Min(step, o.Length - off); var chunk = new byte[len]; Buffer.BlockCopy(o, off, chunk, 0, len);
            p.Process(chunk, len, eq); Buffer.BlockCopy(chunk, 0, o, off, len);
        }
        return o;
    }

    [Theory]
    [InlineData(8000, 1)] [InlineData(11025, 1)] [InlineData(12000, 1)] [InlineData(16000, 1)] [InlineData(22050, 1)] [InlineData(24000, 1)]
    [InlineData(32000, 1)] [InlineData(44100, 1)] [InlineData(48000, 1)] [InlineData(48000, 2)] [InlineData(16000, 2)] [InlineData(8000, 2)]
    public void Mid_band_boost_is_applied_at_the_centre_frequency_at_every_rate(int rate, int channels)
    {
        var eq = new ParametricEq(false); eq.Enabled = true; eq.Mid.Enabled = true; eq.Mid.FreqHz = 1000; eq.Mid.GainDb = 10; eq.Mid.Width = 5;
        Assert.True(eq.Active);
        var tone = Tone(1000, rate, channels, 1.0); var outp = Run(eq, tone, rate, channels, 480);
        for (var c = 0; c < channels; c++)
        {
            var gain = RmsDb(outp, channels, c, rate / 2) - RmsDb(tone, channels, c, rate / 2);
            Assert.InRange(gain, 9.0, 10.8);
        }
        // far from the band the tone is left alone
        var far = Tone(150, rate, channels, 1.0); var farOut = Run(eq, far, rate, channels, 480);
        Assert.InRange(RmsDb(farOut, channels, 0, rate / 2) - RmsDb(far, channels, 0, rate / 2), -1.5, 1.0);
    }

    [Theory]
    [InlineData(8000)] [InlineData(12000)] [InlineData(48000)]
    public void Cut_and_all_three_bands_work(int rate)
    {
        var eq = new ParametricEq(false); eq.Enabled = true;
        eq.Low.Enabled = true; eq.Low.FreqHz = 300; eq.Low.GainDb = -20; eq.Low.Width = 3;
        eq.High.Enabled = true; eq.High.FreqHz = 3200; eq.High.GainDb = 6; eq.High.Width = 3;
        var low = Tone(300, rate, 1, 1.0, 0.3); var lowOut = Run(eq, low, rate, 1, 256);
        Assert.InRange(RmsDb(lowOut, 1, 0, rate / 2) - RmsDb(low, 1, 0, rate / 2), -21, -18.5);
        var hi = Tone(3200, rate, 1, 1.0, 0.2); var hiOut = Run(eq, hi, rate, 1, 256);
        Assert.InRange(RmsDb(hiOut, 1, 0, rate / 2) - RmsDb(hi, 1, 0, rate / 2), 5.0, 6.8);
    }

    [Fact]
    public void Changes_reach_a_running_filter_and_the_switches_work()
    {
        var rate = 16000; var eq = new ParametricEq(false); var p = new EqProcessor(rate, 1); var tone = Tone(1000, rate, 1, 3.5);
        byte[] Pass(int fromFrame, int frames) { var chunk = new byte[frames * 2]; Buffer.BlockCopy(tone, fromFrame * 2, chunk, 0, chunk.Length); p.Process(chunk, chunk.Length, eq); return chunk; }
        bool Same(byte[] x, int fromFrame) { for (var i = 0; i < x.Length; i++) if (x[i] != tone[fromFrame * 2 + i]) return false; return true; }
        double Gain(byte[] x, int fromFrame) { var src = new byte[x.Length]; Buffer.BlockCopy(tone, fromFrame * 2, src, 0, x.Length); return RmsDb(x, 1, 0, x.Length / 4) - RmsDb(src, 1, 0, x.Length / 4); }

        Assert.True(Same(Pass(0, 4000), 0));                                    // everything off: the audio is untouched
        eq.Enabled = true; Assert.True(Same(Pass(4000, 4000), 4000));            // master on, no band: untouched
        eq.Mid.Enabled = true; eq.Mid.GainDb = 0; Assert.True(Same(Pass(8000, 4000), 8000));   // band on at 0 dB: untouched
        eq.Mid.GainDb = 10; eq.Mid.FreqHz = 1000;                              // a change while the filter runs
        Assert.InRange(Gain(Pass(12000, 8000), 12000), 9.0, 10.8);
        eq.Mid.GainDb = -12; Assert.InRange(Gain(Pass(20000, 8000), 20000), -12.8, -11.0);       // the new level is used, not the old one
        eq.Enabled = false; Pass(28000, 100); Assert.True(Same(Pass(28100, 3000), 28100));      // master off: straight through again
        eq.Enabled = true; eq.Mid.GainDb = 10; Pass(31100, 3000); Assert.InRange(Gain(Pass(34100, 8000), 34100), 9.0, 10.8);   // and on again
    }
}
