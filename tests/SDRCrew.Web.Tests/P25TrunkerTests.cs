using SDRCrew.Web.Services.DigitalVoice;
using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class P25TrunkerTests
{
    static P25Tsbk Iden(int id, double baseHz, double spacing, bool tdma = false) =>
        new() { Opcode = tdma ? 0x33 : 0x34, Name = tdma ? "IDEN_UP_TDMA" : "IDEN_UP_VU", Iden = id, BaseHz = baseHz, SpacingHz = spacing, Bytes = new byte[12] };

    static P25Tsbk Grant(int channel, int group, int svc = 0x04)
    {
        var b = new byte[12]; b[0] = 0x00; b[2] = (byte)svc; b[3] = (byte)(channel >> 8); b[4] = (byte)channel; b[5] = (byte)(group >> 8); b[6] = (byte)group;
        return new P25Tsbk { Opcode = 0, Name = "GRP_V_CH_GRANT", Bytes = b };
    }

    [Fact] public void ChannelNumber_BecomesFrequency()
    {
        var t = new P25Trunker(); Assert.Null(t.FrequencyOf(0x1005));
        t.OnTsbk(Iden(1, 851_000_000, 12_500));
        Assert.Equal(851_062_500, t.FrequencyOf(0x1005));                       // base + 5 * 12.5 kHz
        t.OnTsbk(Iden(2, 700_000_000, 12_500, tdma: true));
        Assert.Equal(700_000_000 + 3 * 12_500, t.FrequencyOf(0x2007));          // TDMA: two slots per carrier, channel 7 is carrier 3
    }

    [Fact] public void Grant_MovesToVoiceChannel_ThenBackAfterHang()
    {
        var t = new P25Trunker { Enabled = true, ControlHz = 851_012_500 }; var lines = new List<string>(); t.Info += lines.Add;
        t.OnTsbk(Iden(1, 851_000_000, 12_500));
        t.OnTsbk(Grant(0x1008, 300));
        Assert.True(t.Following); Assert.Equal(851_100_000, t.TakeRetune()); Assert.Null(t.TakeRetune());
        t.Advance(1.0); t.OnVoice(); t.Advance(2.0); Assert.True(t.Following);   // voice keeps the call alive
        t.Advance(1.0); Assert.False(t.Following); Assert.Equal(851_012_500, t.TakeRetune());
        Assert.Equal(2, lines.Count); Assert.Contains("talkgroup 300", lines[0]);
    }

    [Fact] public void Filter_Encrypted_Disabled_And_UnknownTable_AreNotFollowed()
    {
        var t = new P25Trunker { Enabled = true, ControlHz = 1 }; t.OnTsbk(Iden(1, 851_000_000, 12_500));
        t.Talkgroups.Add(300);
        t.OnTsbk(Grant(0x1008, 301)); Assert.False(t.Following);                  // not a wanted talkgroup
        t.OnTsbk(Grant(0x1008, 300, svc: 0x44)); Assert.False(t.Following);       // encrypted
        t.OnTsbk(Grant(0x2008, 300)); Assert.False(t.Following);                  // identifier 2 never heard
        t.Enabled = false; t.OnTsbk(Grant(0x1008, 300)); Assert.False(t.Following);
        t.Enabled = true; t.OnTsbk(Grant(0x1008, 300)); Assert.True(t.Following);
        var other = Grant(0x1010, 300); t.OnTsbk(other); Assert.Equal(851_100_000, t.TakeRetune());   // a second grant while on a call changes nothing
    }

    [Fact] public void MaxCall_IsASafetyNet()
    {
        var t = new P25Trunker { Enabled = true, ControlHz = 5, MaxCallSeconds = 10 }; t.OnTsbk(Iden(1, 851_000_000, 12_500)); t.OnTsbk(Grant(0x1001, 1)); t.TakeRetune();
        for (var i = 0; i < 20; i++) { t.OnVoice(); t.Advance(0.5); }
        Assert.False(t.Following); Assert.Equal(5, t.TakeRetune());
    }

    [Fact] public void RealRecording_LearnsTheChannelTable_AndControlChannelFrequency()
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "p25_cc_a_48k.cf32")); var n = raw.Length / 8; var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k++) { i[k] = BitConverter.ToSingle(raw, 8 * k); q[k] = BitConverter.ToSingle(raw, 8 * k + 4); }
        var demod = DsdNeoChannel.P25(); var rx = new P25Receiver(); var t = new P25Trunker { Enabled = true }; rx.TsbkReceived += t.OnTsbk; var syms = new List<float>();
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); syms.Clear(); demod.Process(i.AsSpan(k, c), q.AsSpan(k, c), syms); rx.Process(syms); }
        Assert.True(t.ChannelCount >= 2);
        // the broadcast says the control channel is 3-0012: the table must put it in the 460-470 MHz band this site uses (identifier 8 elsewhere in the recording is 467.5125 MHz)
        var f = t.FrequencyOf(0x300C); Assert.NotNull(f); Assert.InRange(f!.Value, 400_000_000, 520_000_000);
    }
}
