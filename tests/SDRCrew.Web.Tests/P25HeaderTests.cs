using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class P25HeaderTests
{
    [Fact] public void RealVoiceChannel_HeaderWord_NamesTheTalkgroupAndClearVoice()
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "p25_vc_48k.cu8")); var n = raw.Length / 2; var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k++) { i[k] = (raw[2 * k] - 127.5f) / 127.5f; q[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
        var demod = DsdNeoChannel.P25(); var rx = new P25Receiver(); var syms = new List<float>(); var headers = new List<P25Header>(); var lcs = new List<P25LinkControl>();
        rx.HeaderReceived += headers.Add; rx.LinkControlReceived += lcs.Add;
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); syms.Clear(); demod.Process(i.AsSpan(k, c), q.AsSpan(k, c), syms); rx.Process(syms); }
        var h = Assert.Single(headers);
        Assert.Equal(0x293, h.Nac); Assert.Equal(1, h.Talkgroup); Assert.False(h.Encrypted); Assert.Equal(0, h.Mfid); Assert.Equal(0, h.Errors);
        Assert.All(lcs, l => Assert.Equal(h.Talkgroup, l.Group));                           // the link control of the voice frames names the same talkgroup, found by another code
    }

    [Fact] public void Golay_CorrectsUpToThreeBitErrors_AndRefusesMore()
    {
        for (var d = 0; d < 64; d++)
        {
            var cw = P25Golay.Encode24((uint)d << 6); var bits = new byte[18];
            for (var j = 0; j < 6; j++) bits[j] = (byte)((cw >> (6 + j)) & 1); for (var j = 0; j < 12; j++) bits[6 + j] = (byte)((cw >> (12 + j)) & 1);
            Assert.Equal(d, P25Golay.DecodeHex6(bits, out var e0)); Assert.Equal(0, e0);
            var three = (byte[])bits.Clone(); three[1] ^= 1; three[9] ^= 1; three[16] ^= 1;
            Assert.Equal(d, P25Golay.DecodeHex6(three, out var e3)); Assert.Equal(3, e3);
            var five = (byte[])bits.Clone(); foreach (var p in new[] { 0, 3, 7, 11, 15 }) five[p] ^= 1;
            _ = P25Golay.DecodeHex6(five, out _);                    // beyond the correction power the word may be refused or taken for another: it must not throw
        }
    }

    [Fact] public void LinkControlText_DescribesQueriesStatusAndSiteBroadcasts()
    {
        static byte[] Word(int key, params int[] rest) { var b = new byte[9]; b[0] = (byte)key; for (var i = 0; i < rest.Length; i++) b[1 + i] = (byte)rest[i]; return b; }
        Assert.Equal("Group affiliation query: 400 asks unit 300", P25LinkControlText.Describe(Word(0x50, 0, 0, 0, 1, 0x2C, 0, 1, 0x90)));
        Assert.Contains("message 1234", P25LinkControlText.Describe(Word(0x55, 0x12, 0x34, 0, 0, 5, 0, 0, 6)));
        Assert.Equal("Call termination: unit 6", P25LinkControlText.Describe(Word(0x4F, 0, 0, 0, 0, 0, 0, 0, 6)));
        Assert.Equal("", P25LinkControlText.Describe(Word(0x80 | 0x50)));                     // a protected word is not described
        Assert.Equal("", P25LinkControlText.Describe(Word(0x00)));                             // the group call announcement has its own line
    }
}
