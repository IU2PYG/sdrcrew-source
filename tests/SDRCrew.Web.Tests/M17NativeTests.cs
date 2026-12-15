using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native M17: the numbers of the protocol specification, a transmitter model of our own for round trips, and (where present) the reference recordings of the M17 project.
public class M17NativeTests
{
    private static byte[] Ascii(string s) => System.Text.Encoding.ASCII.GetBytes(s);

    [Fact] public void Crc_SpecificationTestVectors()
    {
        Assert.Equal(0xFFFF, M17Fec.Crc16(Array.Empty<byte>(), 0)); Assert.Equal(0x206E, M17Fec.Crc16(Ascii("A"), 1)); Assert.Equal(0x772B, M17Fec.Crc16(Ascii("123456789"), 9));
        var all = new byte[256]; for (var i = 0; i < 256; i++) all[i] = (byte)i; Assert.Equal(0x1C31, M17Fec.Crc16(all, 256));
    }

    [Fact] public void Address_SpecificationExample_AndRoundTrip()
    {
        Assert.Equal(new byte[] { 0, 0, 0, 0x9F, 0xDD, 0x51 }, M17Fec.EncodeAddress("AB1CD"));
        Assert.Equal("AB1CD", M17Fec.Address(M17Fec.EncodeAddress("AB1CD"), 0)); Assert.Equal("IU2PYG", M17Fec.Address(M17Fec.EncodeAddress("IU2PYG"), 0));
        Assert.Equal("BROADCAST", M17Fec.Address(new byte[] { 255, 255, 255, 255, 255, 255 }, 0));
    }

    [Fact] public void Interleaver_SpecificationValues_AndInverse()
    {
        Assert.Equal(137, M17Fec.Qpp(1)); Assert.Equal(90, M17Fec.Qpp(2)); Assert.Equal(47, M17Fec.Qpp(367)); Assert.Equal(366, M17Fec.Qpp(278));
        var set = new HashSet<int>(); for (var i = 0; i < 368; i++) set.Add(M17Fec.Qpp(i)); Assert.Equal(368, set.Count);
        var rnd = new Random(2); var b = new byte[368]; for (var i = 0; i < 368; i++) b[i] = (byte)rnd.Next(2); Assert.Equal(b, M17Fec.Deinterleave(M17Fec.Interleave(b)));
    }

    [Fact] public void Puncturers_KeepTheSpecifiedCounts()
    {
        Assert.Equal(46, M17Fec.P1.Count(x => x == 1)); Assert.Equal(368, M17Fec.Puncture(new byte[488], M17Fec.P1).Length); Assert.Equal(272, M17Fec.Puncture(new byte[296], M17Fec.P2).Length);
    }

    private static byte[] MakeLsf(string dst, string src, int type)
    {
        var l = new byte[30]; M17Fec.EncodeAddress(dst).CopyTo(l, 0); M17Fec.EncodeAddress(src).CopyTo(l, 6); l[12] = (byte)(type >> 8); l[13] = (byte)type;
        var c = M17Fec.Crc16(l, 28); l[28] = (byte)(c >> 8); l[29] = (byte)c; return l;
    }

    private static void AddFrame(List<float> lv, ushort sync, byte[] payload368)
    {
        void Sym(int d) => lv.Add(d switch { 1 => 3f, 0 => 1f, 2 => -1f, _ => -3f });
        for (var i = 0; i < 8; i++) Sym((sync >> (14 - 2 * i)) & 3);
        for (var i = 0; i < 184; i++) Sym((payload368[2 * i] << 1) | payload368[2 * i + 1]);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public void SyntheticTransmission_LsfLateEntryAndVoice(bool lateEntry)
    {
        const int type = (2 << 1) | 1 | (5 << 7);                 // stream, voice, no encryption, CAN 5
        var lsf = MakeLsf("ALL", "IU2PYG", type); var lv = new List<float>();
        for (var i = 0; i < 192; i++) lv.Add(i % 2 == 0 ? 3f : -3f);                            // preamble
        if (!lateEntry) AddFrame(lv, M17Fec.SyncLsf, M17Fec.EncodeLsf(lsf));
        var stream = new byte[16];
        for (var f = 0; f < 18; f++) { stream[0] = (byte)f; AddFrame(lv, M17Fec.SyncStream, M17Fec.EncodeStream(lsf, f % 6, f == 17 ? 0x8000 | f : f, stream)); }
        for (var i = 0; i < 192; i++) lv.Add(i % 8 == 6 ? -3f : 3f);                           // end marker
        var rx = new M17Receiver(); var lsfs = new List<M17Lsf>(); var voice = new List<M17Voice>(); var ended = 0;
        rx.LsfReceived += lsfs.Add; rx.VoiceReceived += voice.Add; rx.TransmissionEnded += () => ended++;
        // some wrong symbols in every frame
        var rnd = new Random(9); for (var k = 200; k < lv.Count - 200; k += 37) lv[k] = -lv[k];
        for (var k = 0; k < lv.Count; k += 2000) rx.Process(lv.GetRange(k, Math.Min(2000, lv.Count - k)));
        Assert.Single(lsfs); Assert.Equal("IU2PYG", lsfs[0].Source); Assert.Equal("ALL", lsfs[0].Destination); Assert.Equal(5, lsfs[0].Can); Assert.True(lsfs[0].VoiceCodec2);
        Assert.True(voice.Count >= (lateEntry ? 11 : 16), $"voice frames {voice.Count}"); Assert.Equal(320, voice[0].Pcm.Length); Assert.Equal(1, ended);
        _ = rnd;
    }

    private static string? Find(string rel) { var d = AppContext.BaseDirectory; for (var i = 0; i < 8 && d != null; i++, d = Path.GetDirectoryName(d)) { var f = Path.Combine(d, rel); if (File.Exists(f)) return f; } return null; }

    // The reference recordings of the M17 project (M17_education/English/samples, licence not stated) are kept out of the repository: the test only runs where research_notes/samples/m17 exists.
    [Fact] public void ReferenceRecording_Bitstream_And_Baseband()
    {
        var bin = Find(Path.Combine("research_notes", "samples", "m17", "1.bin")); var rrc = Find(Path.Combine("research_notes", "samples", "m17", "1.rrc")); if (bin == null || rrc == null) return;
        var lv = new List<float>(); foreach (var b in File.ReadAllBytes(bin)) for (var k = 3; k >= 0; k--) lv.Add(((b >> (2 * k)) & 3) switch { 1 => 3f, 0 => 1f, 2 => -1f, _ => -3f });
        var rx = new M17Receiver(); var lsfs = new List<M17Lsf>(); var n = 0; var maxCost = 0; rx.LsfReceived += lsfs.Add; rx.VoiceReceived += v => { n++; maxCost = Math.Max(maxCost, v.Errors); };
        rx.Process(lv); Assert.Equal("AB1CDE", lsfs[0].Source); Assert.Equal("BROADCAST", lsfs[0].Destination); Assert.True(n >= 620); Assert.Equal(0, maxCost);
        var raw = File.ReadAllBytes(rrc); var x = new float[raw.Length / 2]; for (var k = 0; k < x.Length; k++) x[k] = BitConverter.ToInt16(raw, 2 * k);
        var t = new List<float>(); for (var p = 2; p < x.Length; p += 10) t.Add(x[p]); var sc = 2f / t.Average(v => Math.Abs(v)); for (var k = 0; k < t.Count; k++) t[k] *= sc;
        var rx2 = new M17Receiver(); var n2 = 0; rx2.VoiceReceived += v => n2++; rx2.Process(t); Assert.True(n2 >= 620);
    }

    // A 16-bit sync word with one tolerated error matches random symbols about three times in a thousand: on a channel with only noise the receiver
    // reported ~100 "frames" every 30 s (seen in a tester's log). Only frames that pass their own checks may be counted.
    [Fact] public void NoiseOnly_DoesNotProduceFrames_AndARealCallInsideNoiseIsStillFound()
    {
        var rnd = new Random(7); var noise = new List<float>();
        for (var i = 0; i < 4800 * 600; i++) noise.Add(rnd.Next(4) switch { 0 => 3f, 1 => 1f, 2 => -1f, _ => -3f } + (float)(rnd.NextDouble() - 0.5));   // ten minutes of random dibits
        var rx = new M17Receiver(); rx.Process(noise);
        Assert.True(rx.SyncHits > 1000, "the test needs plenty of false sync hits: " + rx.SyncHits);
        Assert.True(rx.Frames <= 1, $"false frames on noise: {rx.Frames} of {rx.SyncHits} sync hits");

        // the same noise with a real call in the middle
        const int type = (2 << 1) | 1 | (5 << 7);
        var lsf = MakeLsf("ALL", "IU2PYG", type); var lv = new List<float>(noise.GetRange(0, 4800 * 5));
        AddFrame(lv, M17Fec.SyncLsf, M17Fec.EncodeLsf(lsf));
        var stream = new byte[16];
        for (var f = 0; f < 18; f++) { stream[0] = (byte)f; AddFrame(lv, M17Fec.SyncStream, M17Fec.EncodeStream(lsf, f % 6, f == 17 ? 0x8000 | f : f, stream)); }
        lv.AddRange(noise.GetRange(4800 * 5, 4800 * 5));
        var rx2 = new M17Receiver(); var lsfs = new List<M17Lsf>(); var voice = 0; rx2.LsfReceived += lsfs.Add; rx2.VoiceReceived += v => voice++;
        rx2.Process(lv);
        Assert.Contains(lsfs, l => l.Source == "IU2PYG"); Assert.True(voice >= 16, "voice frames: " + voice);
    }
}
