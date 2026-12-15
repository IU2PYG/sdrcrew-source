using SDRCrew.Web.Services.Codec;
using SDRCrew.Web.Services.Modes;
using Xunit;

namespace SDRCrew.Web.Tests;

public class FsqTests
{
    private static string Run(short[] audio)
    {
        var d = new FsqDecoder(); var sb = new System.Text.StringBuilder(); d.Text += t => sb.Append(t);
        for (var i = 0; i < audio.Length; i += 800) d.Feed(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
        return sb.ToString();
    }

    [Theory]
    [InlineData(3.0, 1500)] [InlineData(6.0, 1200)] [InlineData(1.5, 1700)]
    public void CleanSignalDecodes(double baud, double centre)
    {
        var text = "cq cq de iu2pyg fsq test 73 The Quick Brown Fox";
        var x = FsqTx.Generate(text, centre, baud, idleChars: baud == 1.5 ? 40 : 60);
        var audio = new PcmResampler(12000, 8000).Process(x).Select(v => (short)(v * 12000)).ToArray();
        var got = Run(audio);
        Assert.True(got.Contains("iu2pyg fsq test") && got.Contains("Quick Brown"), $"baud {baud}: [{got}]");
    }

    // fldigi's FSQ only writes into its own monitor window, never into the text the batch mode saves, so there is no fldigi cross-check here: the tone and varicode tables are fldigi's own
}
