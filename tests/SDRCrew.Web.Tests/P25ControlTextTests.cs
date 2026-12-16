using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class P25ControlTextTests
{
    static byte[] Tsbk(int op, params byte[] content) { var b = new byte[12]; b[0] = (byte)op; content.CopyTo(b, 2); return b; }

    [Fact] public void RealRecording_ControlChannel_DescribesUpdatesAndSiteStatus()
    {
        // the blocks heard on the recorded control channel of system 164, RFSS 2, site 7
        var rfss = P25ControlText.Describe(new byte[] { 0x3A, 0x00, 0x00, 0x31, 0x64, 0x02, 0x07, 0x30, 0x0C, 0x70, 0x95, 0x01 });
        Assert.Equal("RFSS status: system 164, RFSS 2 site 7, control channel 3-0012", rfss);
        var net = P25ControlText.Describe(new byte[] { 0xBB, 0x00, 0x00, 0xBE, 0xE0, 0x01, 0x64, 0x30, 0x0C, 0x70, 0xC1, 0x3D });
        Assert.Equal("Network status: WACN BEE00, system 164, control channel 3-0012", net);
        var upd = P25ControlText.Describe(new byte[] { 0x02, 0x00, 0x10, 0xD5, 0x4E, 0xEA, 0x10, 0xD4, 0x4F, 0x12, 0x3E, 0x6B });
        Assert.Equal("Group voice channel grant update: talkgroup 20202 on 1-0213, talkgroup 20242 on 1-0212", upd);
    }

    [Fact] public void GroupGrant_ReadsOptionsChannelGroupAndSource()
    {
        var text = P25ControlText.Describe(Tsbk(0x00, 0x82, 0x20, 0x05, 0x01, 0x2C, 0x0F, 0x42, 0x40));    // emergency + priority 2, channel 2-0005, group 300, source 0x000F4240
        Assert.Contains("talkgroup 300", text); Assert.Contains("channel 2-0005", text); Assert.Contains("from 1000000", text); Assert.Contains("emergency", text); Assert.Contains("priority 2", text);
    }

    [Fact] public void UnitToUnitGrant_And_Deny_AreReadable()
    {
        var uu = P25ControlText.Describe(Tsbk(0x04, 0x10, 0x05, 0x00, 0x00, 0x64, 0x00, 0x00, 0xC8));       // channel 1-0005, target 100, source 200
        Assert.Contains("200 calls 100", uu); Assert.Contains("1-0005", uu);
        var deny = P25ControlText.Describe(Tsbk(0x27, 0x00, 0x31, 0x00, 0x00, 0x00, 0x00, 0x00, 0x2A));        // target group not authorized, unit 42
        Assert.Contains("target group not authorized", deny); Assert.Contains("unit 42", deny);
    }

    [Fact] public void ManufacturerAndInboundBlocks_AreNotDescribed()
    {
        var moto = Tsbk(0x00, 0x00, 0x0C); moto[1] = 0x90; Assert.Equal("", P25ControlText.Describe(moto));           // Motorola
        var inbound = Tsbk(0x40 | 0x00, 0x00); Assert.Equal("", P25ControlText.Describe(inbound));
    }
}
