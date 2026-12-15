using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Our own transmitter (the inverse of the receiver's steps). The on-air layout itself is checked against DSD-neo on recordings.
public class P25Phase2NativeTests
{
    private const int Wacn = 0xBEE00, System_ = 0x164, Nac = 0x161;
    private const ulong Seed = ((ulong)Wacn << 24) | ((ulong)System_ << 12) | Nac;
    private static readonly float[] LevelOfDibit = { 1, 3, -1, -3 };
    private static readonly int[] DuidCode = { 0x00, 0x17, 0x2E, 0x39, 0x4B, 0x5C, 0x65, 0x72, 0x8D, 0x9A, 0xA3, 0xB4, 0xC6, 0xD1, 0xE8, 0xFF };
    private const ulong SIsch = 0x575D57F7FFUL;
    // the channel 1 I-ISCH ahead of superframe timeslots 1, 5 and 9 is codeword 32 + 8 * location
    private static readonly ulong[] IschChannel1 = { 0x1442f705efUL, 0x1d467a9e9dUL, 0x164af0f210UL };

    private static void Put(byte[] bits, int at, int count, ulong value) { for (var i = 0; i < count; i++) bits[at + i] = (byte)((value >> (count - 1 - i)) & 1); }

    private static byte[] Facch(int opcode, int algid, int source, int group)
    {
        var message = new byte[156];
        var mac = new byte[18]; mac[0] = (byte)(opcode << 5); mac[10] = (byte)algid;
        mac[13] = (byte)(source >> 16); mac[14] = (byte)(source >> 8); mac[15] = (byte)source; mac[16] = (byte)(group >> 8); mac[17] = (byte)group;
        for (var i = 0; i < 18; i++) Put(message, 8 * i, 8, mac[i]);
        Put(message, 144, 12, (ulong)P25Phase2Receiver.Crc12(message, 144));
        var info = new int[26]; for (var i = 0; i < 156; i++) info[i / 6] = (info[i / 6] << 1) | message[i];
        var parity = P25Rs.Parity(info, 28);
        var burst = new byte[320];
        var positions = new List<int>(); foreach (var (a, n) in new[] { (2, 72), (76, 62), (180, 22), (202, 42), (246, 72) }) positions.AddRange(Enumerable.Range(a, n));
        for (var i = 0; i < 270; i++) { var s = i / 6; var symbol = s < 26 ? info[s] : parity[s - 26]; burst[positions[i]] = (byte)((symbol >> (5 - i % 6)) & 1); }
        return burst;
    }

    // one window: its first timeslot is superframe timeslot "start" (0, 4 or 8)
    private static void Window(List<float> levels, int start, byte[] burst, int duid, Random rnd)
    {
        var sequence = new byte[4320]; P25Phase2Receiver.Sequence(Seed, sequence, 4320);
        var bits = new byte[1440];
        for (var ts = 0; ts < 4; ts++)
        {
            var b = (byte[])burst.Clone();
            for (var i = 0; i < 320; i++) b[i] ^= sequence[(360 * (start + ts) + 20 + i) % 4320];
            var code = DuidCode[duid]; var j = 0;
            foreach (var at in new[] { 0, 1, 74, 75, 244, 245, 318, 319 }) b[at] = (byte)((code >> (7 - j++)) & 1);
            Array.Copy(b, 0, bits, 360 * ts, 320);
            // the I-ISCH behind window timeslot fc says where the window starts; the others are sync words
            var loc = start == 0 ? 0 : start == 4 ? 1 : 2;
            if (ts < 3) Put(bits, 360 * ts + 320, 40, ts == 0 ? IschChannel1[loc] : SIsch);
            else Put(bits, 360 * ts + 320, 40, SIsch);
        }
        for (var i = 0; i < 1440; i += 2) levels.Add(LevelOfDibit[bits[i] * 2 + bits[i + 1]]);
    }

    private static List<float> Stream(byte[] burst, int duid, int windows)
    {
        var levels = new List<float>(); var rnd = new Random(3);
        var sync = new byte[40]; Put(sync, 0, 40, SIsch);
        for (var i = 0; i < 40; i += 2) levels.Add(LevelOfDibit[sync[i] * 2 + sync[i + 1]]);
        for (var w = 0; w < windows; w++) Window(levels, 4 * (w % 3), burst, duid, rnd);
        for (var i = 0; i < 100; i++) levels.Add(LevelOfDibit[rnd.Next(4)]);
        return levels;
    }

    [Fact]
    public void Works_out_the_scrambling_code_and_reads_the_call()
    {
        var rx = new P25Phase2Receiver(); P25P2Call? call = null; (int, int, int) network = default;
        rx.CallReceived += c => call = c; rx.NetworkReceived += (w, s, n) => network = (w, s, n);
        rx.Process(Stream(Facch(1, 0x80, 102657, 401), 9, 4));
        Assert.Equal((Wacn, System_, Nac), network);
        Assert.Equal(401, call!.Group);
        Assert.Equal(102657, call.Source);
        Assert.False(call.Encrypted);
        Assert.True(rx.Frames >= 3);
    }

    [Fact]
    public void An_encrypted_call_is_reported()
    {
        var rx = new P25Phase2Receiver(); P25P2Call? call = null;
        rx.SetNetwork(Wacn, System_, Nac);
        rx.CallReceived += c => call = c;
        rx.Process(Stream(Facch(1, 0x84, 1234, 7), 9, 4));
        Assert.True(call!.Encrypted);
    }

    [Fact]
    public void Voice_plays_only_once_the_channel_is_known_to_be_clear()
    {
        var rx = new P25Phase2Receiver(); var voice = 0;
        rx.SetNetwork(Wacn, System_, Nac);
        rx.VoiceReceived += (_, _) => voice++;
        rx.Process(Stream(new byte[320], 0, 3));                        // 4V bursts, encryption state unknown
        Assert.Equal(0, voice);
        var stream = Stream(Facch(1, 0x80, 1, 2), 9, 3);
        stream.RemoveRange(stream.Count - 100, 100);
        stream.AddRange(Stream(new byte[320], 0, 3).Skip(20));
        rx.Process(stream);
        Assert.True(voice > 0);
    }

    [Fact]
    public void Noise_is_not_P25_phase_2()
    {
        var rnd = new Random(7);
        var rx = new P25Phase2Receiver();
        rx.Process(Enumerable.Range(0, 300_000).Select(_ => LevelOfDibit[rnd.Next(4)]).ToList());
        Assert.Equal(0, rx.Frames);
    }
}
