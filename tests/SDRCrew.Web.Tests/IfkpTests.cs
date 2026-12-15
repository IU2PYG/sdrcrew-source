using SDRCrew.Web.Services.Codec;
using SDRCrew.Web.Services.Modes;
using Xunit;

namespace SDRCrew.Web.Tests;

public class IfkpTests
{
    private static string Run(short[] audio)
    {
        var d = new IfkpDecoder(); var sb = new System.Text.StringBuilder(); d.Text += t => sb.Append(t);
        for (var i = 0; i < audio.Length; i += 800) d.Feed(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
        return sb.ToString();
    }

    [Theory]
    [InlineData(1, 1500)] [InlineData(2, 1300)] [InlineData(0, 1800)]
    public void CleanSignalDecodes(int speed, double centre)
    {
        var text = "cq cq de iu2pyg ifkp test 73 The Quick Brown Fox";
        var x16 = IfkpTx.Generate(text, centre, speed, idleSymbols: speed == 0 ? 60 : 60);
        var audio = new PcmResampler(16000, 8000).Process(x16).Select(v => (short)(v * 12000)).ToArray();
        var got = Run(audio);
        Assert.True(got.Contains("iu2pyg ifkp test") && got.Contains("Quick Brown"), $"speed {speed}: [{got}]");
    }

    // our transmitter's audio decoded by the real fldigi (IFKP = 163 in the bundled 4.2.13)
    [Fact]
    public void FldigiDecodesOurIfkp()
    {
        var ff = AacRepo.Find("tools", "fldigi", "fldigi.exe"); if (ff == null) return;
        var x16 = IfkpTx.Generate("cq cq de iu2pyg ifkp test 73  ", 1500, 1, idleSymbols: 20);
        var audio = x16.Select(v => (short)(v * 12000)).ToArray(); var ok = false;
        foreach (var freq in new[] { 1500, 1300, 1700 })
        {
            var got = IfkVersusFldigi.RunFldigi(ff, audio, 16000, 163, freq);
            if (got.Contains("iu2pyg ifkp")) { ok = true; break; }
        }
        Assert.True(ok, "fldigi did not decode our IFKP");
    }
}
