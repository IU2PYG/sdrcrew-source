using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class NxdnControlTextTests
{
    [Fact] public void LocationId_CategoryDecidesTheCodeWidths()
    {
        Assert.Equal("global, system 5, site 9", NxdnControlText.Location((5 << 12) | 9));
        Assert.Equal("regional, system 300, site 7", NxdnControlText.Location((2 << 22) | (300 << 8) | 7));
        Assert.Equal("local, system 1000, site 3", NxdnControlText.Location((1 << 22) | (1000 << 5) | 3));
    }

    [Fact] public void ServiceInfo_And_SiteInfo_AreDescribed()
    {
        var b = new byte[18]; b[0] = 0x18; b[1] = 0x00; b[2] = 0x50; b[3] = 0x09;           // location id 0x005009
        b[6] = 0x82; b[7] = 0x00;                                                       // services: multi-site + voice
        b[11] = 0x10;                                                                    // restriction: access cycle 1 -> 20 frames
        b[15] = 0x00; b[16] = 0x40;                                                      // adjacent sites 0, control channel from bit 124
        var text = NxdnControlText.Describe(0x18, b);
        Assert.Contains("global, system 5, site 9", text); Assert.Contains("multi-site", text); Assert.Contains("voice calls", text);
    }

    [Fact] public void ShortMessage_GivesNothing() => Assert.Equal("", NxdnControlText.Describe(0x18, new byte[9]));

    [Fact] public void AdjacentSites_ListsEachLocationAndChannel()
    {
        var b = new byte[16]; b[0] = 0x1B; b[1] = 0x00; b[2] = 0x50; b[3] = 0x09;           // first entry: location 0x005009
        // channel 100 = 0b0001100100 at bits 38..47
        var ch = 100; for (var i = 0; i < 10; i++) { var p = 38 + i; if (((ch >> (9 - i)) & 1) != 0) b[p >> 3] |= (byte)(0x80 >> (p & 7)); }
        var text = NxdnControlText.Describe(0x1B, b);
        Assert.Contains("global, system 5, site 9", text); Assert.Contains("channel 100", text);
    }

    [Fact] public void StationIdentification_ReadsTheCharacters()
    {
        var b = new byte[12]; b[0] = 0x17; b[1] = 0x80 | 0x40 | 5; var id = "IU2PYG"u8.ToArray(); id.CopyTo(b, 2);
        Assert.Equal("station identification (complete): \"IU2PYG\"", NxdnControlText.Describe(0x17, b));
        b[1] = 0x80 | 2; Assert.Contains("first part", NxdnControlText.Describe(0x17, b)); Assert.Contains("\"IU2\"", NxdnControlText.Describe(0x17, b));
    }
}
