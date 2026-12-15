using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native P25 phase 1 receiver: NID/BCH, trellis blocks with CRC-CCITT and the trunking messages, on two real control channel recordings (GopherTrunk, Apache-2.0, see TestData/NOTICE.txt).
public class P25NativeTests
{
    [Fact] public void Nid_EncodeThenDecode_CorrectsErrors()
    {
        var w = P25Fec.NidWord(0x164, 7, 0); var rx = (byte[])w.Clone(); rx[3] ^= 1; rx[20] ^= 1; rx[40] ^= 1; rx[55] ^= 1;
        Assert.True(P25Fec.DecodeNid(rx, 11, out var nac, out var duid, out _)); Assert.Equal(0x164, nac); Assert.Equal(7, duid);
    }

    private static (List<P25Tsbk> t, List<P25Frame> f) Run(string file)
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", file)); var n = raw.Length / 8; var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k++) { i[k] = BitConverter.ToSingle(raw, 8 * k); q[k] = BitConverter.ToSingle(raw, 8 * k + 4); }
        var demod = DsdNeoChannel.P25(); var rx = new P25Receiver(); var t = new List<P25Tsbk>(); var f = new List<P25Frame>();
        rx.TsbkReceived += t.Add; rx.FrameReceived += f.Add; var syms = new List<float>();
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); syms.Clear(); demod.Process(i.AsSpan(k, c), q.AsSpan(k, c), syms); rx.Process(syms); }
        return (t, f);
    }

    [Theory] [InlineData("p25_cc_a_48k.cf32")] [InlineData("p25_cc_b_48k.cf32")]
    public void RealRecording_ControlChannel(string file)
    {
        var (tsbks, frames) = Run(file);
        Assert.True(frames.Count >= 10); Assert.All(frames, f => { Assert.Equal(0x164, f.Nac); Assert.Equal(7, f.Duid); });
        Assert.True(tsbks.Count >= 25);
        var iden = tsbks.Where(t => t.Name.StartsWith("IDEN_UP")).ToList(); Assert.True(iden.Count >= 8);
        Assert.Contains(iden, t => t.Iden == 8 && Math.Abs(t.BaseHz - 467512500) < 1 && Math.Abs(t.SpacingHz - 6250) < 1);
        var net = tsbks.FirstOrDefault(t => t.Name == "NET_STS_BCST"); Assert.NotNull(net); Assert.Equal(0xBEE00, net!.Wacn); Assert.Equal(0x164, net.SystemId);
        var rfss = tsbks.First(t => t.Name == "RFSS_STS_BCST"); Assert.Equal(2, rfss.RfssId); Assert.Equal(7, rfss.SiteId); Assert.Equal(0x164, rfss.SystemId);
    }

    [Theory] [InlineData(12, 6)] [InlineData(8, 4)] [InlineData(16, 8)]
    public void ReedSolomon_RoundTrip_CorrectsUpToT(int nsym, int t)
    {
        var rnd = new Random(7); var k = nsym == 12 ? 12 : nsym == 8 ? 16 : 20; var info = new int[k]; for (var i = 0; i < k; i++) info[i] = rnd.Next(64);
        var cw = info.Concat(P25Rs.Parity(info, nsym)).ToArray(); Assert.Equal(0, P25Rs.Decode((int[])cw.Clone(), nsym));
        var bad = (int[])cw.Clone(); for (var e = 0; e < t; e++) bad[e * 3 + 1] ^= rnd.Next(1, 64);
        Assert.Equal(t, P25Rs.Decode(bad, nsym)); Assert.Equal(cw, bad);
        var worse = (int[])cw.Clone(); for (var e = 0; e < t + 3; e++) worse[e * 2] ^= rnd.Next(1, 64);
        _ = P25Rs.Decode(worse, nsym);                              // beyond t the result is undefined, it just must not throw
    }

    [Fact] public void VoiceMap_NineFrames_NoStatusBitsAllDistinct()
    {
        var all = new HashSet<int>();
        for (var f = 0; f < 9; f++) { var p = P25VoiceMap.Positions(f); Assert.Equal(144, p.Length); foreach (var b in p) { Assert.NotEqual(35, (b / 2) % 36); Assert.True(all.Add(b)); } }
        Assert.Equal(9 * 144, all.Count);
    }

    private static string? Find(string rel) { var d = AppContext.BaseDirectory; for (var i = 0; i < 8 && d != null; i++, d = Path.GetDirectoryName(d)) { var f = Path.Combine(d, rel); if (File.Exists(f)) return f; } return null; }

    // The voice recording (Signal Identification Wiki, Motorola XTS5000, licence not stated) is kept out of the repository: the test only runs where research_notes/samples/p25/voice_if_24k.cf32 exists.
    [Fact] public void RealRecording_VoiceChannel_LdusLinkControlAndAudio()
    {
        var path = Find(Path.Combine("research_notes", "samples", "p25", "voice_if_24k.cf32")); if (path == null) return;
        var raw = File.ReadAllBytes(path); var n = raw.Length / 8; var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k++) { i[k] = BitConverter.ToSingle(raw, 8 * k); q[k] = BitConverter.ToSingle(raw, 8 * k + 4); }
        var demod = DsdNeoChannel.P25(24000); var rx = new P25Receiver(); var voice = new List<P25Voice>(); var lcs = new List<P25LinkControl>(); var es = new List<P25EncryptionSync>();
        rx.VoiceReceived += voice.Add; rx.LinkControlReceived += lcs.Add; rx.EncryptionSyncReceived += es.Add; var syms = new List<float>();
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); syms.Clear(); demod.Process(i.AsSpan(k, c), q.AsSpan(k, c), syms); rx.Process(syms); }
        Assert.True(voice.Count >= 200); Assert.All(voice, v => Assert.Equal(0x293, v.Nac));
        Assert.True(voice.Count(v => v.Errors == 0) >= voice.Count * 0.95);
        Assert.True(lcs.Count >= 10); Assert.All(lcs, l => { Assert.Equal(1, l.Group); Assert.Equal(1, l.Source); Assert.False(l.Encrypted); });
        Assert.True(es.Count >= 10); Assert.All(es, e => Assert.False(e.Encrypted));
        var rms = voice.Select(v => Math.Sqrt(v.Pcm.Select(x => (double)x * x).Average())).ToList(); Assert.True(rms.Max() > 3000);
    }
}
