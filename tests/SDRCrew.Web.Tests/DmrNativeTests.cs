using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native DMR receiver (ETSI TS 102 361-1): code round trips and two real recordings (GopherTrunk, Apache-2.0, see TestData/NOTICE.txt).
public class DmrNativeTests
{
    private static byte[] RandomBits(int n, int seed) { var r = new Random(seed); var b = new byte[n]; for (var i = 0; i < n; i++) b[i] = (byte)r.Next(2); return b; }

    [Fact] public void Golay_RoundTrip_CorrectsTwoErrors()
    {
        for (var v = 0; v < 256; v += 7)
        {
            var w = DmrFec.GolayEncode(v); w[2] ^= 1; w[15] ^= 1;
            Assert.Equal(v, DmrFec.GolayDecode(w, out _));
        }
    }

    [Fact] public void Bptc_RoundTrip_CorrectsScatteredErrors()
    {
        var info = RandomBits(96, 1); var tx = DmrFec.BptcEncode(info);
        Assert.Equal(info, DmrFec.BptcDecode(tx));
        tx[10] ^= 1; tx[77] ^= 1; tx[150] ^= 1;
        Assert.Equal(info, DmrFec.BptcDecode(tx));
    }

    [Fact] public void ReedSolomon_ParityAndCheck()
    {
        var m = new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x18, 0x40, 0x34, 0xE8 };      // a group call to talkgroup 24 from 4209000
        var p = DmrFec.Rs129Parity(m);
        var b = m.Concat(new[] { (byte)(p[0] ^ 0x99), (byte)(p[1] ^ 0x99), (byte)(p[2] ^ 0x99) }).ToArray();
        Assert.True(DmrFec.Rs129Check(b, 0x99)); Assert.False(DmrFec.Rs129Check(b, 0x96));
        b[3] ^= 1; Assert.False(DmrFec.Rs129Check(b, 0x99));
    }

    private static (float[] i, float[] q) Load(string file)
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", file)); var n = raw.Length / 8; var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k++) { i[k] = BitConverter.ToSingle(raw, 8 * k); q[k] = BitConverter.ToSingle(raw, 8 * k + 4); }
        return (i, q);
    }

    [Fact] public void RealRecording_GroupCallTerminator()
    {
        var (i, q) = Load("dmr_voice_term_48k.cf32"); var rx = new DmrReceiver(48000); var lcs = new List<DmrLinkControl>();
        rx.LinkControlReceived += lcs.Add;
        for (var k = 0; k < i.Length; k += 4800) { var c = Math.Min(4800, i.Length - k); rx.Process(i.AsSpan(k, c), q.AsSpan(k, c)); }
        Assert.Equal(12, rx.ColourCode); Assert.True(rx.DataBursts >= 40); Assert.True(lcs.Count >= 20);
        Assert.All(lcs, lc => { Assert.True(lc.Terminator); Assert.True(lc.GroupCall); Assert.Equal(24, lc.Target); Assert.Equal(4209000, lc.Source); Assert.Equal(12, lc.ColourCode); });
    }

    [Fact] public void RealRecording_TierThreeControlChannel_CsbkWithValidCrc()
    {
        var (i, q) = Load("dmr_t3_cc_48k.cf32"); var rx = new DmrReceiver(48000); var csbks = new List<DmrCsbk>();
        rx.CsbkReceived += csbks.Add;
        for (var k = 0; k < i.Length; k += 4800) { var c = Math.Min(4800, i.Length - k); rx.Process(i.AsSpan(k, c), q.AsSpan(k, c)); }
        Assert.True(csbks.Count >= 20); Assert.All(csbks, c => Assert.True(c.CrcOk)); Assert.Equal(0, rx.ColourCode);
    }

    [Theory]
    [InlineData("dmr_direct_keyup_48k.cs16")]
    [InlineData("dmr_direct_ptt2_48k.cs16")]
    public void RealRecording_DirectMode_VoiceHeaderAndSuperframeSync(string file)
    {
        // simplex, carrier 1.6 kHz off the centre: the level estimate must find the offset by itself
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", file)); var n = raw.Length / 4; var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k++) { i[k] = BitConverter.ToInt16(raw, 4 * k) / 32768f; q[k] = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f; }
        var rx = new DmrReceiver(48000); var lcs = new List<DmrLinkControl>(); rx.LinkControlReceived += lcs.Add;
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); rx.Process(i.AsSpan(k, c), q.AsSpan(k, c)); }
        Assert.NotEmpty(lcs); Assert.All(lcs, lc => { Assert.False(lc.Terminator); Assert.True(lc.GroupCall); Assert.Equal(99, lc.Target); Assert.Equal(3024109, lc.Source); Assert.Equal(1, lc.ColourCode); });
        Assert.True(rx.VoiceBursts >= 2);
    }

    [Fact] public void Emb_QuadraticResidue_RoundTrip()
    {
        for (var v = 0; v < 128; v++) { var w = DmrFec.QrEncode(v); w[1] ^= 1; w[12] ^= 1; Assert.Equal(v, DmrFec.QrDecode(w)); }
    }

    [Fact] public void EmbeddedLinkControl_RoundTrip_AndCorrectsOneBitPerRow()
    {
        var lc = RandomBits(72, 7); lc[0] = 0; var tx = DmrFec.EmbeddedLcEncode(lc);
        Assert.Equal(128, tx.Length); Assert.Equal(lc, DmrFec.EmbeddedLcDecode(tx));
        tx[3] ^= 1; tx[40] ^= 1; tx[97] ^= 1;       // three different rows: one wrong bit each
        Assert.Equal(lc, DmrFec.EmbeddedLcDecode(tx));
        var bad = DmrFec.EmbeddedLcEncode(lc); bad[0] ^= 1; bad[8] ^= 1;      // two wrong bits in the same row: detected, not corrected
        Assert.Null(DmrFec.EmbeddedLcDecode(bad));
    }

    [Theory]
    [InlineData("dmr_direct_keyup_48k.cs16")]
    [InlineData("dmr_direct_ptt2_48k.cs16")]
    public void RealRecording_VoiceSuperframe_EmbeddedLinkControl(string file)
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", file)); var n = raw.Length / 4; var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k++) { i[k] = BitConverter.ToInt16(raw, 4 * k) / 32768f; q[k] = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f; }
        var rx = new DmrReceiver(48000); var emb = new List<DmrLinkControl>(); var vb = new List<DmrVoiceBurst>();
        rx.LinkControlReceived += lc => { if (lc.Embedded) emb.Add(lc); }; rx.VoiceBurstReceived += vb.Add;
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); rx.Process(i.AsSpan(k, c), q.AsSpan(k, c)); }
        Assert.NotEmpty(emb); Assert.All(emb, lc => { Assert.Equal(99, lc.Target); Assert.Equal(3024109, lc.Source); Assert.Equal(1, lc.ColourCode); });
        Assert.Contains(vb, v => v.Index == 4 && v.Lcss == 2 && v.ColourCode == 1);          // burst E closes the embedded message
        Assert.All(vb, v => { Assert.Equal(3, v.VocoderBits.Length); Assert.All(v.VocoderBits, f => Assert.Equal(72, f.Length)); });
    }

    [Theory]
    [InlineData(-3000)]
    [InlineData(2500)]
    public void ShortKeyUp_OffFrequency_IsStillHeard(int offsetHz)
    {
        // every level of a signal off frequency is shifted: a short transmission is over before an automatic correction has caught up
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "dmr_direct_ptt2_48k.cs16")); var n = raw.Length / 4; var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k++)
        {
            float a = BitConverter.ToInt16(raw, 4 * k) / 32768f, b = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f; var w = 2 * Math.PI * offsetHz * k / 48000.0;
            i[k] = (float)(a * Math.Cos(w) - b * Math.Sin(w)); q[k] = (float)(a * Math.Sin(w) + b * Math.Cos(w));
        }
        var rx = new DmrReceiver(48000); var lcs = new List<DmrLinkControl>(); var vb = new List<DmrVoiceBurst>(); rx.LinkControlReceived += lcs.Add; rx.VoiceBurstReceived += vb.Add;
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); rx.Process(i.AsSpan(k, c), q.AsSpan(k, c)); }
        Assert.True(vb.Count >= 10, $"voice bursts {vb.Count}"); Assert.Contains(lcs, l => l.Source == 3024109 && l.Target == 99);
    }

    [Fact] public void Cach_Tact_Hamming_CorrectsOneBit()
    {
        // AT=1, TC=1, LCSS=2 -> parity from table B.17
        var info = 0b1110; var p = 0; int[] h = { 0b101, 0b111, 0b110, 0b011 }; for (var r = 0; r < 4; r++) if (((info >> (3 - r)) & 1) != 0) p ^= h[r];
        var word = new byte[7]; for (var i = 0; i < 4; i++) word[i] = (byte)((info >> (3 - i)) & 1); for (var i = 0; i < 3; i++) word[4 + i] = (byte)((p >> (2 - i)) & 1);
        Assert.Equal(info, DmrFec.TactDecode(word));
        word[2] ^= 1; Assert.Equal(info, DmrFec.TactDecode(word));
    }

    [Fact] public void RealRecordings_RepeaterSlots_FollowTheCach()
    {
        // a Tier II terminator is in one slot and the idle burst of the other; a Tier III control channel has CSBK in slot 1 and idle in slot 2
        var (i, q) = Load("dmr_t3_cc_48k.cf32"); var rx = new DmrReceiver(48000); var bursts = new List<DmrBurst>(); rx.BurstReceived += bursts.Add;
        for (var k = 0; k < i.Length; k += 4800) { var c = Math.Min(4800, i.Length - k); rx.Process(i.AsSpan(k, c), q.AsSpan(k, c)); }
        Assert.All(bursts.Where(b => b.DataTypeName == "CSBK"), b => Assert.Equal(1, b.Slot));
        Assert.All(bursts.Where(b => b.DataTypeName == "Idle"), b => Assert.Equal(2, b.Slot));
        var (i2, q2) = Load("dmr_voice_term_48k.cf32"); var rx2 = new DmrReceiver(48000); var b2 = new List<DmrBurst>(); rx2.BurstReceived += b2.Add;
        for (var k = 0; k < i2.Length; k += 4800) { var c = Math.Min(4800, i2.Length - k); rx2.Process(i2.AsSpan(k, c), q2.AsSpan(k, c)); }
        Assert.All(b2.Where(b => b.DataTypeName == "Terminator with LC"), b => Assert.Equal(2, b.Slot));
        Assert.All(b2.Where(b => b.DataTypeName == "Idle"), b => Assert.Equal(1, b.Slot));
    }

    [Theory]
    [InlineData("dmr_direct_keyup_48k.cs16")]
    [InlineData("dmr_direct_ptt2_48k.cs16")]
    public void RealRecording_Ambe2_FramesAreClean_AndSpeechIsVoiced(string file)
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", file)); var n = raw.Length / 4; var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k += 1) { i[k] = BitConverter.ToInt16(raw, 4 * k) / 32768f; q[k] = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f; }
        var rx = new DmrReceiver(48000); var dec = new AmbePlus2Decoder(); var pcm = new List<short>(); var errs = new List<int>();
        rx.VoiceBurstReceived += vb => { foreach (var f in vb.VocoderBits) { pcm.AddRange(dec.Decode(f)); errs.Add(dec.LastErrors); } };
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); rx.Process(i.AsSpan(k, c), q.AsSpan(k, c)); }
        Assert.True(errs.Count >= 30);
        Assert.True(errs.Count(e => e <= 2) >= errs.Count * 9 / 10);      // the deinterleaver and Golay codes are right: a wrong frame arrangement gives many errors
        // the last frames carry a voiced vowel of a male voice: strong periodicity at a pitch of 90-130 Hz
        var x = pcm.Skip(pcm.Count - 8 * 160).Select(v => (double)v).ToArray(); var mean = x.Average(); x = x.Select(v => v - mean).ToArray();
        double Ac(int lag) { double s = 0; for (var k = 0; k + lag < x.Length; k++) s += x[k] * x[k + lag]; return s; }
        var r0 = Ac(0); var best = 0.0; var bestLag = 0;
        for (var lag = 8000 / 200; lag <= 8000 / 70; lag++) { var r = Ac(lag) / r0; if (r > best) { best = r; bestLag = lag; } }
        Assert.True(best > 0.5, $"periodicity {best}"); Assert.InRange(8000.0 / bestLag, 85, 135);
    }

    [Fact]
    public void Concealment_fades_the_last_good_voice_out_without_a_jump()
    {
        var file = "dmr_direct_keyup_48k.cs16";
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", file)); var n = raw.Length / 4; var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k++) { i[k] = BitConverter.ToInt16(raw, 4 * k) / 32768f; q[k] = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f; }
        var rx = new DmrReceiver(48000); var dec = new AmbePlus2Decoder(); var good = new List<short>();
        rx.VoiceBurstReceived += vb => { foreach (var f in vb.VocoderBits) { var o = dec.Decode(f); if (dec.LastStatus == 0) { good.Clear(); good.AddRange(o); } } };
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); rx.Process(i.AsSpan(k, c), q.AsSpan(k, c)); }
        Assert.NotEmpty(good);
        double Rms(short[] a) => Math.Sqrt(a.Select(v => (double)v * v).Average());
        var energies = new List<double>();
        for (var m = 0; m < 9; m++) energies.Add(Rms(dec.Conceal()));
        Assert.True(energies[8] < 1, $"fade not finished: {energies[8]}");
        for (var m = 1; m < 7; m++) Assert.True(energies[m] <= energies[m - 1] * 1.6 + 1, $"energy rises at {m}: {string.Join(",", energies.Select(e => (int)e))}");
    }
}
