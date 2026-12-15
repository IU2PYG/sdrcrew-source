using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests;

public class TesterKeyTests
{
    [Fact] public void Codec_RoundTrip()
    {
        foreach (var k in new[] { "", "a", "e3836d80-TEST-0123456789abcdef", new string('x', 200) })
            Assert.Equal(k, TesterKeyCodec.Decode(TesterKeyCodec.Encode(k)));
    }

    // the same value that tools/release.ps1 writes into the alpha installer (computed with its PowerShell code)
    [Fact] public void Codec_ReadsWhatTheReleaseScriptWrites() => Assert.Equal("e3836d80-TEST-0123456789abcdef", TesterKeyCodec.Decode("NndqcEQBTx1MODU7NQBbVEtgcGd1RV1OTAMPFA0H"));

    [Fact] public void Codec_GarbageGivesEmpty() { Assert.Equal("", TesterKeyCodec.Decode("not base64 !!")); Assert.Equal("", TesterKeyCodec.Decode("")); }
}
