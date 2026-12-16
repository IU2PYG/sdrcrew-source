using SDRCrew.Web.Services.DigitalVoice;
using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DmrTrunkerTests
{
    // Tier III TV_GRANT: LPCN in bits 16-27, timeslot bit 28, target bits 32-55, source bits 56-79 of the 12 byte block
    static DmrCsbk TierIII(int opcode, int lpcn, int target, bool crc = true)
    {
        var b = new byte[12]; b[2] = (byte)(lpcn >> 4); b[3] = (byte)((lpcn & 0xF) << 4); b[4] = (byte)(target >> 16); b[5] = (byte)(target >> 8); b[6] = (byte)target; b[9] = 0x0F;
        return new DmrCsbk("BS", 1, opcode, 0, true, b[2..10], crc, "grant", target, 1);
    }
    static DmrCsbk ConPlus(int channel, int group, int options = 2)
    {
        var c = new byte[8]; c[0] = 0; c[1] = 0; c[2] = 7; c[3] = (byte)(group >> 16); c[4] = (byte)(group >> 8); c[5] = (byte)group; c[6] = (byte)(channel << 4); c[7] = (byte)options;
        return new DmrCsbk("BS", 1, 0x03, 0x06, true, c, true, "con+", group, 7);
    }

    [Fact] public void ChannelList_IsReadInMhzOrHz_IgnoringJunk()
    {
        var m = DmrTrunker.ParseMap("# site\n1 431.5125\n2, 431.5375\n3;431550000\nabc 12\n4 0.5\n\n5\n");
        Assert.Equal(3, m.Count); Assert.Equal(431_512_500, m[1]); Assert.Equal(431_537_500, m[2]); Assert.Equal(431_550_000, m[3]);
    }

    [Fact] public void TierIII_GroupGrant_MovesAndReturns()
    {
        var t = new DmrTrunker { Enabled = true, ControlHz = 430_000_000 }; t.SetChannels("3 431.5\n4 431.5"); var lines = new List<string>(); t.Info += lines.Add;
        t.OnCsbk(TierIII(49, 4, 222));
        Assert.True(t.Following); Assert.Equal(431_500_000, t.TakeRetune()); Assert.Contains("talkgroup 222", lines[0]);
        t.OnVoice(); t.Advance(2.0); Assert.True(t.Following); t.Advance(1.0); Assert.False(t.Following); Assert.Equal(430_000_000, t.TakeRetune());
    }

    [Fact] public void ConnectPlus_GroupGrant_UsesTheChannelNumber()
    {
        var t = new DmrTrunker { Enabled = true, ControlHz = 1 }; t.SetChannels("5 440.0");
        t.OnCsbk(ConPlus(5, 1234)); Assert.True(t.Following); Assert.Equal(440_000_000, t.TakeRetune()); Assert.Equal(1234, t.CurrentTalkgroup);
    }

    [Fact] public void NotFollowed_UnlistedChannel_BadCrc_Filter_PrivateCall_AbsoluteChannel_Disabled()
    {
        var t = new DmrTrunker { Enabled = true, ControlHz = 1 }; t.SetChannels("4 431.5");
        t.OnCsbk(TierIII(49, 9, 222)); Assert.False(t.Following);                       // channel 9 not listed
        t.OnCsbk(TierIII(49, 4, 222, crc: false)); Assert.False(t.Following);
        t.OnCsbk(TierIII(51, 4, 222)); Assert.False(t.Following);                       // a data grant
        t.OnCsbk(TierIII(49, 0xFFF, 222)); Assert.False(t.Following);                   // the frequency comes in another message
        t.Talkgroups.Add(300); t.OnCsbk(TierIII(49, 4, 222)); Assert.False(t.Following);
        t.Talkgroups.Clear(); t.Enabled = false; t.OnCsbk(TierIII(49, 4, 222)); Assert.False(t.Following);
        t.Enabled = true; t.OnCsbk(TierIII(49, 4, 222)); Assert.True(t.Following);
    }

    [Fact] public void OnlyOneTrunkerFollowsAtATime()
    {
        var p = new P25Trunker { Enabled = true, ControlHz = 1 }; var d = new DmrTrunker { Enabled = true, ControlHz = 1 }; d.SetChannels("4 431.5");
        p.OtherBusy = () => d.Following; d.OtherBusy = () => p.Following;
        d.OnCsbk(TierIII(49, 4, 222)); Assert.True(d.Following);
        p.OnTsbk(new P25Tsbk { Opcode = 0x34, Name = "IDEN_UP_VU", Iden = 1, BaseHz = 851e6, SpacingHz = 12500, Bytes = new byte[12] });
        var g = new byte[12]; g[3] = 0x10; g[4] = 0x05; g[6] = 9; p.OnTsbk(new P25Tsbk { Opcode = 0, Name = "GRP_V_CH_GRANT", Bytes = g });
        Assert.False(p.Following);
    }
}
