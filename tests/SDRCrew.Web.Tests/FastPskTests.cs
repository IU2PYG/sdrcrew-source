using SDRCrew.Web.Services.Modes;
using Xunit;

namespace SDRCrew.Web.Tests;

public class FastPskTests
{
    private static string Run(PskDecoder d, short[] audio)
    {
        var sb = new System.Text.StringBuilder(); d.Text += t => sb.Append(t); d.Info += t => sb.Append('{').Append(t).Append('}');
        for (var i = 0; i < audio.Length; i += 800) d.Feed(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
        return sb.ToString();
    }

    [Theory]
    [InlineData(250, false)] [InlineData(500, false)] [InlineData(1000, false)] [InlineData(500, true)]
    public void FastPskDecodes(double baud, bool qpsk)
    {
        var text = "CQ CQ DE IU2PYG FAST PSK TEST 73  ";
        var audio = PskTx.Generate(text, baud, 1500, qpsk, idleSymbols: (int)(baud * 3), tailSymbols: 200);
        var got = Run(new PskDecoder(baud, qpsk), audio);
        Assert.True(got.Contains("FAST PSK TEST"), $"{baud} qpsk={qpsk}: [{got}]");
    }

    // our transmitter's audio decoded by the real fldigi (BPSK500 = 64, BPSK1000 = 65, QPSK500 = 76)
    [Theory]
    [InlineData(500, false, 64)] [InlineData(1000, false, 65)] [InlineData(500, true, 76)]
    public void FldigiDecodesOurFastPsk(double baud, bool qpsk, int modem)
    {
        var ff = AacRepo.Find("tools", "fldigi", "fldigi.exe"); if (ff == null) return;
        var audio = PskTx.Generate("CQ CQ DE IU2PYG FAST PSK TEST 73  ", baud, 1500, qpsk, idleSymbols: (int)(baud * 2), tailSymbols: 200);
        var got = IfkVersusFldigi.RunFldigi(ff, audio, 8000, modem, 1500);
        Assert.True(got.Contains("FAST PSK TEST"), "fldigi decoded: [" + got + "]");
    }
}
