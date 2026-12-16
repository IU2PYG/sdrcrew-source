using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DmrCsbkTextTests
{
    static byte[] Block(int lbOpcode, int fid, params byte[] content) { var b = new byte[12]; b[0] = (byte)lbOpcode; b[1] = (byte)fid; content.CopyTo(b, 2); return b; }

    [Fact] public void Aloha_FromRealControlChannel_NamesSiteAndNetwork()
    {
        // the C_ALOHA heard on the recorded Tier III control channel: system code 0x1005 = Small model, net field 0, site field 5; shown +1 as radios are programmed
        var b = Block(0x80 | 25, 0, 0, 0, 0, 0, 0, 0, 0, 0); b[5] = 0x40; b[6] = 0x14;      // bits 40-53 = 0x1005, then the two partition bits
        var (a, _, _) = DmrCsbkText.Describe(b);
        Assert.Contains("Small network 1 site 6", a);
        Assert.Contains("1005", a);
    }

    [Fact] public void GroupVoiceGrant_ReadsChannelSlotTargetAndSource()
    {
        // TV_GRANT: logical channel 5 in bits 16-27, timeslot bit 28 = 1, target 4242, source 7001
        var b = Block(49, 0); b[2] = 0x00; b[3] = 0x58;                              // bits 16-27 = 5, bit 28 = 1
        b[4] = 0x00; b[5] = 0x10; b[6] = 0x92; b[7] = 0x00; b[8] = 0x1B; b[9] = 0x59;   // target bits 32-55, source bits 56-79
        var (t, tgt, src) = DmrCsbkText.Describe(b);
        Assert.Contains("Talkgroup Voice Channel Grant", t);
        Assert.Contains("channel 5", t); Assert.Contains("slot 2", t);
        Assert.Equal(0x001092, tgt); Assert.Equal(0x001B59, src);
    }

    [Fact] public void ConnectPlus_VoiceGrant_AndAdjacentSites()
    {
        var v = Block(3, 0x06, 0, 0, 100, 0, 0, 200, 0x38, 2);       // source 100, group 200, LCN 3, slot 2, group call
        var (t, tgt, src) = DmrCsbkText.Describe(v);
        Assert.Contains("Connect Plus group voice grant", t); Assert.Contains("channel 3", t); Assert.Contains("slot 2", t); Assert.Equal(200, tgt); Assert.Equal(100, src);
        var (adj, _, _) = DmrCsbkText.Describe(Block(1, 0x06, 7, 9, 0, 0, 0, 0, 0, 0));
        Assert.Contains("7, 9", adj);
    }

    [Fact] public void SystemCode_SplitsNetworkAndSiteByModel()
    {
        Assert.Contains("Tiny network 1 site 1", DmrCsbkText.SystemCode(0x0000));
        Assert.Contains("Huge network 1 site 1", DmrCsbkText.SystemCode(0x3000));
        Assert.Contains("Large network 2 site 4", DmrCsbkText.SystemCode(0x2000 | (1 << 8) | 3));   // Large: 8 site bits
    }

    [Fact] public void CapacityPlus_ChannelStatus_ShowsBlockSlotAndRestChannel()
    {
        var b = new byte[12]; b[0] = 0x3E; b[1] = 0x10; b[2] = 0xC0 | 0x20 | 0x05;      // single block, timeslot bit 1, rest channel 5 (bits 19-23 = 00101)
        var (text, _, _) = DmrCsbkText.Describe(b);
        Assert.Contains("single block", text); Assert.Contains("timeslot 2", text); Assert.Contains("LSN 5", text);
    }
}
