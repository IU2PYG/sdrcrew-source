using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Our own transmitter (the inverse of the receiver's steps) checks the dPMR receiver; the on-air layout itself is checked against DSD-neo on a real recording.
public class DpmrNativeTests
{
    private static byte[] Cch(int number, int id, int version)
    {
        var bits = new byte[48];
        void Put(int at, int count, int v) { for (var i = 0; i < count; i++) bits[at + i] = (byte)((v >> (count - 1 - i)) & 1); }
        Put(0, 2, number); Put(2, 12, id); Put(14, 3, 0); Put(17, 2, version);
        Put(41, 7, DpmrReceiver.Crc7(bits, 41));
        var h = new[] { "101011001000", "110101100100", "111010110010", "010110010001" };
        var words = new byte[72];
        for (var w = 0; w < 6; w++)
        {
            Array.Copy(bits, 8 * w, words, 12 * w, 8);
            for (var row = 0; row < 4; row++) { var p = 0; for (var c = 0; c < 8; c++) p ^= words[12 * w + c] & (h[row][c] - '0'); words[12 * w + 8 + row] = (byte)p; }
        }
        var air = new byte[72]; var k = 0;
        for (var j = 0; j < 6; j++) for (var i = 0; i < 12; i++) air[i * 6 + j] = words[k++];
        return DpmrReceiver.Descramble(air);
    }

    private static readonly float[] LevelOfDibit = { 1, 3, -1, -3 };

    private static List<float> Transmission(int called, int calling, int version, bool inverted)
    {
        var levels = new List<float>(); var rnd = new Random(5);
        void Dibits(byte[] bits) { for (var i = 0; i < bits.Length; i += 2) levels.Add(LevelOfDibit[bits[i] * 2 + bits[i + 1]]); }
        void Voice() { for (var i = 0; i < 144; i++) levels.Add(LevelOfDibit[rnd.Next(4)]); }
        for (var f = 0; f < 8; f++)
        {
            var (first, id) = f % 2 == 0 ? (0, called) : (2, calling);
            foreach (var c in "113333131331") levels.Add(c == '1' ? 3 : -3);
            Dibits(Cch(first, id >> 12, version)); Voice();
            var colour = 0x57DD75;                                              // colour code 2
            Dibits(Enumerable.Range(0, 24).Select(i => (byte)((colour >> (23 - i)) & 1)).ToArray());
            Dibits(Cch(first + 1, id & 0xFFF, version)); Voice();
        }
        for (var i = 0; i < 40; i++) levels.Add(LevelOfDibit[rnd.Next(4)]);
        return inverted ? levels.Select(l => -l).ToList() : levels;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reads_identities_colour_code_and_voice(bool inverted)
    {
        const int called = 0x123456, calling = 0x0ABCDE;
        var rx = new DpmrReceiver(); DpmrCall? last = null; var voice = 0;
        rx.CallReceived += c => last = c; rx.VoiceReceived += _ => voice++;
        rx.Process(Transmission(called, calling, 0, inverted));
        Assert.Equal(8, rx.Frames);
        Assert.Equal(DpmrReceiver.AirInterfaceId(called), last!.Called);
        Assert.Equal(DpmrReceiver.AirInterfaceId(calling), last.Calling);
        Assert.Equal(2, last.ColourCode);
        Assert.Equal(64, voice);
    }

    [Fact]
    public void Scrambled_voice_is_reported_and_not_played()
    {
        var rx = new DpmrReceiver(); var scrambled = false; var voice = 0;
        rx.CallReceived += c => scrambled |= c.Scrambled; rx.VoiceReceived += _ => voice++;
        rx.Process(Transmission(0x111111, 0x222222, 3, false));
        Assert.True(scrambled);
        Assert.Equal(0, voice);
    }

    [Fact]
    public void Noise_is_not_dPMR()
    {
        var rnd = new Random(11);
        var rx = new DpmrReceiver();
        rx.Process(Enumerable.Range(0, 200_000).Select(_ => LevelOfDibit[rnd.Next(4)]).ToList());
        Assert.Equal(0, rx.Frames);
    }

    private static byte[] Crc(byte[] bits, int count, int poly, int width)
    {
        var reg = 0; var mask = (1 << width) - 1;
        for (var i = 0; i < count; i++) reg = (((reg >> (width - 1)) ^ bits[i]) & 1) != 0 ? ((reg << 1) ^ poly) & mask : (reg << 1) & mask;
        return Enumerable.Range(0, width).Select(i => (byte)((reg >> (width - 1 - i)) & 1)).ToArray();
    }

    private static byte[] Words(byte[] data)
    {
        var h = new[] { "101011001000", "110101100100", "111010110010", "010110010001" };
        var words = new byte[data.Length / 8 * 12];
        for (var w = 0; w < data.Length / 8; w++)
        {
            Array.Copy(data, 8 * w, words, 12 * w, 8);
            for (var row = 0; row < 4; row++) { var p = 0; for (var c = 0; c < 8; c++) p ^= words[12 * w + c] & (h[row][c] - '0'); words[12 * w + 8 + row] = (byte)p; }
        }
        return words;
    }

    [Fact]
    public void Reads_the_header_and_the_end_frame()
    {
        var info = new byte[80];
        void Put(int at, int count, int v) { for (var i = 0; i < count; i++) info[at + i] = (byte)((v >> (count - 1 - i)) & 1); }
        Put(4, 24, 0x123456); Put(28, 24, 0x0ABCDE);
        Crc(info, 72, 0x07, 8).CopyTo(info, 72);
        var coded = Words(info); var air = new byte[120];
        for (var r = 0; r < 12; r++) for (var c = 0; c < 10; c++) air[r * 10 + c] = coded[c * 12 + r];
        air = DpmrReceiver.Descramble(air);

        var end = new byte[24]; Crc(end, 17, 0x09, 7).CopyTo(end, 17);
        var endAir = DpmrReceiver.Descramble(Words(end));

        var levels = new List<float>();
        void Word(string w) { foreach (var c in w) levels.Add(c == '1' ? 3 : -3); }
        void Dibits(byte[] bits) { for (var i = 0; i < bits.Length; i += 2) levels.Add(LevelOfDibit[bits[i] * 2 + bits[i + 1]]); }
        for (var i = 0; i < 200; i++) levels.Add(1);
        Word("111333331133131131111313"); Dibits(air);
        Dibits(Enumerable.Range(0, 24).Select(i => (byte)((0x57DD75 >> (23 - i)) & 1)).ToArray()); Dibits(air);
        Word("133131333311"); Dibits(endAir); Dibits(endAir);
        for (var i = 0; i < 100; i++) levels.Add(1);

        var rx = new DpmrReceiver(); DpmrCall? call = null; var ended = 0;
        rx.CallReceived += c => call = c; rx.CallEnded += () => ended++;
        rx.Process(levels);
        Assert.True(call!.FromHeader);
        Assert.Equal(DpmrReceiver.AirInterfaceId(0x123456), call.Called);
        Assert.Equal(DpmrReceiver.AirInterfaceId(0x0ABCDE), call.Calling);
        Assert.Equal(2, call.ColourCode);
        Assert.Equal(1, ended);
    }
}
