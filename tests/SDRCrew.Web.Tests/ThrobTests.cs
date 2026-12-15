using SDRCrew.Web.Services.Modes;
using Xunit;

namespace SDRCrew.Web.Tests;

public class ThrobTests
{
    private static string Run(ThrobParams p, short[] audio)
    {
        var d = new ThrobDecoder(p); var sb = new System.Text.StringBuilder(); d.Text += t => sb.Append(t);
        for (var i = 0; i < audio.Length; i += 800) d.Feed(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
        return sb.ToString();
    }

    [Theory]
    [InlineData("throb1")] [InlineData("throb2")] [InlineData("throb4")] [InlineData("throbx1")] [InlineData("throbx2")] [InlineData("throbx4")]
    public void CleanSignalDecodes(string id)
    {
        var p = ThrobParams.Find(id)!; var text = "CQ DE IU2PYG TEST 73";
        var idle = Math.Max(12, (int)(30.0 * 8000 / p.SymLen));
        var audio = ThrobTx.Generate(p, text, 1500, idle).Select(v => (short)(v * 12000)).ToArray();
        var got = Run(p, audio);
        Assert.True(got.Replace(" ", "").Contains("IU2PYG") || got.Contains("TEST"), $"{id}: [{got}]");
    }

    // our transmitter's audio decoded by the real fldigi
    [Theory]
    [InlineData("throb1")] [InlineData("throb4")] [InlineData("throbx2")]
    public void FldigiDecodesOurThrob(string id)
    {
        var ff = AacRepo.Find("tools", "fldigi", "fldigi.exe"); if (ff == null) return;
        var p = ThrobParams.Find(id)!; var text = "CQ DE IU2PYG TEST 73";
        var audio = ThrobTx.Generate(p, text, 1500, 8).Select(v => (short)(v * 12000)).ToArray(); var ok = false;
        foreach (var freq in new[] { 1500, 1560, 1440, 2000 })
        {
            var got = IfkVersusFldigi.RunFldigi(ff, audio, 8000, p.FldigiModem, freq);
            if (got.Replace(" ", "").Contains("IU2PYG") || got.Contains("TEST")) { ok = true; break; }
        }
        Assert.True(ok, "fldigi did not decode our " + id);
    }
}
