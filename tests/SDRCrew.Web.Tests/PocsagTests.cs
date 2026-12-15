using SDRCrew.Web.Services.Pager;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native POCSAG: a transmitter built from ITU-R M.584 (preamble, batches, BCH(31,21), parity) through synthetic FM audio. Real recordings are tested separately when present.
public class PocsagTests
{
    private const double Fs = 22050;

    // ---- the transmitter ----
    private static uint AddressWord(int address, int func) => PocsagDecoder.Encode((uint)(((address >> 3) << 2) | func));
    private static uint MessageWord(uint data20) => PocsagDecoder.Encode((1u << 20) | data20);

    private static List<uint> TextWords(string text)
    {
        var bits = new List<int>();
        foreach (var c in text) for (var i = 0; i < 7; i++) bits.Add((c >> i) & 1);        // least significant bit first
        for (var i = 0; i < 7; i++) bits.Add(i == 2 ? 1 : 0);                              // EOT
        while (bits.Count % 20 != 0) bits.Add(0);
        var w = new List<uint>();
        for (var i = 0; i < bits.Count; i += 20) { uint v = 0; for (var k = 0; k < 20; k++) v = (v << 1) | (uint)bits[i + k]; w.Add(MessageWord(v)); }
        return w;
    }

    private static List<uint> NumericWords(string digits)
    {
        const string map = "0123456789*U -][";
        var nibs = digits.Select(c => { var v = map.IndexOf(c); return ((v & 1) << 3) | ((v & 2) << 1) | ((v & 4) >> 1) | ((v & 8) >> 3); }).ToList();
        while (nibs.Count % 5 != 0) nibs.Add(3);                                           // space padding... value 3 reversed = 12 = ' '
        var w = new List<uint>();
        for (var i = 0; i < nibs.Count; i += 5) { uint v = 0; for (var k = 0; k < 5; k++) v = (v << 4) | (uint)nibs[i + k]; w.Add(MessageWord(v)); }
        return w;
    }

    private static List<int> Transmission(params (int addr, int func, List<uint> body)[] msgs)
    {
        var frames = new List<uint>[8]; for (var f = 0; f < 8; f++) frames[f] = new();
        var cw = new List<uint>();
        // lay the messages out frame by frame: an address goes into the frame given by its three low bits, the message follows
        var slots = new uint[16 * 40]; var used = 0; for (var i = 0; i < slots.Length; i++) slots[i] = PocsagDecoder.IdleWord;
        foreach (var (addr, func, body) in msgs)
        {
            var pos = used; while (pos % 2 != 0 || (pos / 2) % 8 != (addr & 7)) pos++;      // an address sits in the frame given by its three low bits
            slots[pos++] = AddressWord(addr, func);
            foreach (var b in body) slots[pos++] = b;
            used = pos;
        }
        var batches = Math.Min(40, (used + 15) / 16);
        var bits = new List<int>();
        for (var i = 0; i < 576; i++) bits.Add(i & 1 ^ 1);
        for (var b = 0; b < Math.Max(1, batches); b++)
        {
            Add(bits, PocsagDecoder.SyncWord);
            for (var i = 0; i < 16; i++) Add(bits, slots[b * 16 + i]);
        }
        return bits;
    }

    private static void Add(List<int> bits, uint w) { for (var i = 31; i >= 0; i--) bits.Add((int)((w >> i) & 1)); }

    private static float[] Audio(List<int> bits, int baud, bool invert, double noise, int seed, double clockOffsetPpm = 0)
    {
        var rnd = new Random(seed); var sps = Fs / baud * (1 + clockOffsetPpm * 1e-6);
        var n = (int)((bits.Count + 40) * sps) + 2000; var a = new float[n]; var lead = (int)(sps * 20);
        for (var i = 0; i < n; i++)
        {
            var k = (int)((i - lead) / sps); double v = 0;
            if (k >= 0 && k < bits.Count) v = bits[k] == 1 ? -1 : 1;                        // a 1 is the lower frequency
            a[i] = (float)((invert ? -v : v) * 0.6 + (rnd.NextDouble() - 0.5) * 2 * noise);
        }
        // the band limit of a real channel
        var y = 0f; for (var i = 0; i < n; i++) { y += 0.5f * (a[i] - y); a[i] = y; }
        return a;
    }

    private static List<PagerMessage> Decode(float[] audio, int baud)
    {
        var d = new PocsagDecoder(baud, Fs); var l = new List<PagerMessage>(); d.Message += l.Add;
        for (var i = 0; i < audio.Length; i += 1000) d.Process(audio.AsSpan(i, Math.Min(1000, audio.Length - i)));
        d.Flush(); return l;
    }

    [Theory] [InlineData(512)] [InlineData(1200)] [InlineData(2400)]
    public void Text_AllRates_BothPolarities(int baud)
    {
        foreach (var inv in new[] { false, true })
        {
            var bits = Transmission((1234567, 3, TextWords("Ciao dal reparto 5, prova POCSAG!")));
            var msg = Decode(Audio(bits, baud, inv, 0.05, 1), baud);
            var m = Assert.Single(msg);
            Assert.Equal(1234567, m.Address); Assert.Equal(3, m.Function); Assert.Equal("Ciao dal reparto 5, prova POCSAG!", m.Text); Assert.Equal("POCSAG" + baud, m.Protocol);
        }
    }

    [Fact] public void Numeric_And_TwoMessagesInTheSameBatch()
    {
        var bits = Transmission((100, 0, NumericWords("0123456789 -U*")), (2000000, 3, TextWords("Hello")));
        var msg = Decode(Audio(bits, 1200, false, 0.05, 2), 1200);
        Assert.True(msg.Count == 2, string.Join(" | ", msg.Select(m => $"{m.Address}/{m.Function}/'{m.Text}'")));
        Assert.Equal(100, msg[0].Address); Assert.True(msg[0].IsNumeric); Assert.StartsWith("0123456789 -U*", msg[0].Text);
        Assert.Equal(2000000, msg[1].Address); Assert.Equal("Hello", msg[1].Text);
    }

    [Fact] public void LongMessage_SpansSeveralBatches()
    {
        var text = string.Join(" ", Enumerable.Range(0, 40).Select(i => "parola" + i));
        var msg = Decode(Audio(Transmission((8, 3, TextWords(text))), 512, false, 0.05, 3), 512);
        Assert.Equal(text, Assert.Single(msg).Text);
    }

    [Fact] public void BitErrors_AreCorrected()
    {
        var bits = Transmission((777, 3, TextWords("Errori corretti dal BCH")));
        var rnd = new Random(7);
        // one wrong bit in about every second codeword, two in a few
        for (var cw = 0; cw < (bits.Count - 576) / 32; cw++)
        {
            var at = 576 + cw * 32;
            if (cw % 17 == 0) continue;                                                       // leave the sync words alone
            if (cw % 2 == 0) bits[at + rnd.Next(32)] ^= 1;
            if (cw % 7 == 0) bits[at + rnd.Next(32)] ^= 1;
        }
        var d = new PocsagDecoder(1200, Fs); var l = new List<PagerMessage>(); d.Message += l.Add;
        d.Process(Audio(bits, 1200, false, 0.02, 4)); d.Flush();
        Assert.Equal("Errori corretti dal BCH", Assert.Single(l).Text);
        Assert.True(d.CodewordsCorrected > 0);
    }

    [Fact] public void Bch_RoundTrip_AndErrorCorrection()
    {
        var rnd = new Random(11);
        for (var t = 0; t < 200; t++)
        {
            var w = PocsagDecoder.Encode((uint)rnd.Next(1 << 21));
            Assert.Equal(0u, PocsagDecoder.Syndrome31(w >> 1));
            Assert.Equal(0, System.Numerics.BitOperations.PopCount(w) & 1);
        }
        Assert.Equal(0x7CD215D8u, PocsagDecoder.SyncWord); Assert.Equal(0u, PocsagDecoder.Syndrome31(PocsagDecoder.SyncWord >> 1));       // the published sync word is a valid codeword
        Assert.Equal(0u, PocsagDecoder.Syndrome31(PocsagDecoder.IdleWord >> 1));
    }

    [Fact] public void Noise_And_SlowClockError_DoNotBreakIt()
    {
        var bits = Transmission((424242, 3, TextWords("Rumore e orologio")));
        var msg = Decode(Audio(bits, 1200, true, 0.25, 5, clockOffsetPpm: 800), 1200);
        Assert.Equal("Rumore e orologio", Assert.Single(msg).Text);
    }

    [Fact] public void PureNoise_GivesNoMessages()
    {
        var rnd = new Random(9); var a = new float[200000]; for (var i = 0; i < a.Length; i++) a[i] = (float)(rnd.NextDouble() - 0.5);
        foreach (var b in new[] { 512, 1200, 2400 }) Assert.Empty(Decode(a, b));
    }

    // ---- real recordings ----
    internal static (float[] Audio, int Rate) ReadWav(string path)
    {
        var b = File.ReadAllBytes(path); var ch = BitConverter.ToInt16(b, 22); var rate = BitConverter.ToInt32(b, 24); var bits = BitConverter.ToInt16(b, 34);
        var at = 12; while (at + 8 < b.Length && System.Text.Encoding.ASCII.GetString(b, at, 4) != "data") at += 8 + BitConverter.ToInt32(b, at + 4);
        at += 8; var bytes = bits / 8; var n = (b.Length - at) / (bytes * ch); var a = new float[n];
        for (var i = 0; i < n; i++) a[i] = bits == 16 ? BitConverter.ToInt16(b, at + i * bytes * ch) / 32768f : BitConverter.ToInt32(b, at + i * bytes * ch) / 2147483648f;
        return (a, rate);
    }

    [Theory] [InlineData(0)] [InlineData(4)] [InlineData(8)]
    public void RealTransmission_Rrruark_RadioLibEncoder(int n)
    {
        var (a, rate) = ReadWav(Path.Combine(AppContext.BaseDirectory, "TestData", "pager", $"pager_addr{n}.wav"));
        var d = new PocsagDecoder(1200, rate); var l = new List<PagerMessage>(); d.Message += l.Add;
        d.Process(a); d.Flush();
        var m = Assert.Single(l);
        Assert.Equal(1100000 + n, m.Address); Assert.Equal(3, m.Function);
        Assert.Equal("This is a test of the pager. It should span a couple frames.", m.Text);
    }

    // local research recordings (not in the repository: licence not stated); the test is skipped when they are not on this disk
    private static string? Research(string name)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        { var p = Path.Combine(dir, "research_notes", "samples", "pager", "wav", name); if (File.Exists(p)) return p; }
        return null;
    }

    [Theory] [InlineData("POCSAG_512.wav", 512)] [InlineData("POCSAG_1200.wav", 1200)] [InlineData("POCSAG_2400.wav", 2400)]
    public void RealRecording_Sigidwiki_NumericMessage_AllRates(string file, int baud)
    {
        var p = Research(file); if (p == null) return;
        var (a, rate) = ReadWav(p);
        var d = new PocsagDecoder(baud, rate); var l = new List<PagerMessage>(); d.Message += l.Add;
        d.Process(a); d.Flush();
        var m = l.FirstOrDefault(x => x.Address == 1234567);
        Assert.NotNull(m); Assert.StartsWith("45461141", m!.Text.Replace(".", "."));
    }

    [Fact] public void RealRecording_Sigidwiki_ManyPages_1200()
    {
        var p = Research("POCSAG_Sound.wav"); if (p == null) return;
        var (a, rate) = ReadWav(p);
        var d = new PocsagDecoder(1200, rate); var l = new List<PagerMessage>(); d.Message += l.Add;
        d.Process(a); d.Flush();
        Console.WriteLine($"POCSAG_Sound: {l.Count} messages, {d.CodewordsCorrected} codewords corrected");
        Assert.True(l.Count >= 20, $"only {l.Count} messages");        // the reference decoder finds 24
    }

    // ---- FLEX on local research recordings (not in the repository) ----
    [Fact] public void Flex_1600_2Level_RealRecording_FrameAndPage()
    {
        var p = Research("FLEX_2-LVL_1600_bps.wav"); if (p == null) return;
        var (a, rate) = ReadWav(p);
        var d = new FlexDecoder(rate); var l = new List<PagerMessage>(); d.Message += l.Add;
        d.Process(a);
        Assert.Contains(l, m => m.Address == 1913 && !m.IsNumeric && m.Text.Length > 10);      // the reference decoder finds this page (cycle 3 frame 111)
    }

    [Fact] public void Flex_6400_4Level_RealRecording_LongAddressPages()
    {
        var p = Research("FLEX_6400bps.wav"); if (p == null) return;
        var (a, rate) = ReadWav(p);
        var d = new FlexDecoder(rate); var l = new List<PagerMessage>(); d.Message += l.Add;
        d.Process(a);
        foreach (var cap in new[] { 5780262L, 7196505L, 3644953L, 3644966L, 3644963L }) Assert.Contains(l, m => m.Address == cap);   // pages of the reference decode, long addresses
    }
}
