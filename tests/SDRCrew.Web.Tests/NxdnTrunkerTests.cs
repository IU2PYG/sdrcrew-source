using SDRCrew.Web.Services.DigitalVoice;
using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class NxdnTrunkerTests
{
    // VCALL_ASSGN: type 0x04, call type in bits 16-18, source bits 24-39, destination bits 40-55, channel bits 62-71
    static NxdnMessage Assign(int type, int callType, int dst, int channel)
    {
        var b = new byte[10]; b[0] = (byte)type; b[2] = (byte)(callType << 5); b[3] = 0; b[4] = 7; b[5] = (byte)(dst >> 8); b[6] = (byte)dst; b[7] = (byte)(channel >> 8); b[8] = (byte)channel;
        return new NxdnMessage { Type = type, Name = "VCALL_ASSGN", Bytes = b, CallType = callType, Group = callType < 4, Source = 7, Destination = dst };
    }

    [Fact] public void GroupAssignment_MovesToTheListedChannel_ThenBack()
    {
        var t = new NxdnTrunker { Enabled = true, ControlHz = 460_000_000 }; t.SetChannels("300 461.2375\n301 461.2500");
        t.OnMessage(Assign(0x04, 1, 1234, 300));
        Assert.True(t.Following); Assert.Equal(461_237_500, t.TakeRetune()); Assert.Equal(1234, t.CurrentTalkgroup);
        t.OnVoice(); t.Advance(2.0); Assert.True(t.Following); t.Advance(1.0); Assert.False(t.Following); Assert.Equal(460_000_000, t.TakeRetune());
    }

    [Fact] public void ChannelNumber_UsesAllTenBits()
    {
        var t = new NxdnTrunker { Enabled = true, ControlHz = 1 }; t.SetChannels("1023 470.0");
        t.OnMessage(Assign(0x04, 0, 5, 1023)); Assert.True(t.Following); Assert.Equal(470_000_000, t.TakeRetune());
    }

    [Fact] public void NotFollowed_Individual_UnlistedChannel_OtherTypes_Filter()
    {
        var t = new NxdnTrunker { Enabled = true, ControlHz = 1 }; t.SetChannels("300 461.2375");
        t.OnMessage(Assign(0x04, 4, 5, 300)); Assert.False(t.Following);                // individual call
        t.OnMessage(Assign(0x04, 1, 5, 299)); Assert.False(t.Following);                // channel not listed
        t.OnMessage(Assign(0x0D, 1, 5, 300)); Assert.False(t.Following);                // data assignment
        t.Talkgroups.Add(9); t.OnMessage(Assign(0x04, 1, 5, 300)); Assert.False(t.Following);
        t.Talkgroups.Clear(); t.OnMessage(Assign(0x04, 1, 5, 300)); Assert.True(t.Following);
    }
}
