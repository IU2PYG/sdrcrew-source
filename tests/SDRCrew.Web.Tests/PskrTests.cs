using SDRCrew.Web.Services.Modes;
using Xunit;

namespace SDRCrew.Web.Tests;

public class PskrTests
{
    [Theory]
    [InlineData(62.5, 0, 1500)] [InlineData(125, 40, 1400)] [InlineData(250, 80, 1600)] [InlineData(500, 160, 1500)] [InlineData(1000, 160, 1500)]
    public void PskrCleanSignalDecodes(double baud, int depth, double carrier)
    {
        var text = "CQ CQ DE IU2PYG PSK R TEST 73 ";
        var audio = PskTx.GeneratePskr(text, baud, carrier, depth, preamble: (int)(baud * 4), tailBits: 64 + depth * 16);
        var d = new PskDecoder(baud, false, depth); var sb = new System.Text.StringBuilder(); d.Text += t => sb.Append(t);
        for (var i = 0; i < audio.Length; i += 800) d.Feed(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
        Assert.True(sb.ToString().Contains("IU2PYG PSK R TEST"), "got: [" + sb + "]");
    }

    // our transmitter's audio decoded by the real fldigi
    [Theory]
    [InlineData(62.5, 0, 61)] [InlineData(125, 40, 138)] [InlineData(250, 80, 139)] [InlineData(500, 160, 140)] [InlineData(1000, 160, 141)]
    public void FldigiDecodesOurPskr(double baud, int depth, int modem)
    {
        var ff = AacRepo.Find("tools", "fldigi", "fldigi.exe"); if (ff == null) return;
        var audio = PskTx.GeneratePskr("CQ CQ DE IU2PYG PSK R TEST 73 ", baud, 1500, depth, preamble: (int)(baud * 4), tailBits: 64 + depth * 16);
        var got = IfkVersusFldigi.RunFldigi(ff, audio, 8000, modem, 1500);
        Assert.True(got.Contains("IU2PYG PSK R TEST"), "fldigi decoded: [" + got + "]");
    }
}
