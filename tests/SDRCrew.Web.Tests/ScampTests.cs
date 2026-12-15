using SDRCrew.Web.Services.Modes;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class ScampTests
{
    private readonly ITestOutputHelper _out;
    public ScampTests(ITestOutputHelper o) { _out = o; }

    private const string Message = "CQ CQ DE IU2PYG SCAMP TEST 73";

    internal static string Run(ScampParams p, short[] audio)
    {
        var d = new ScampDecoder(p); var sb = new System.Text.StringBuilder(); d.Text += t => sb.Append(t);
        for (var i = 0; i < audio.Length; i += 800) d.Feed(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
        return sb.ToString();
    }

    internal static short[] WithNoise(short[] x, double rms, int seed)
    {
        var rnd = new Random(seed); var o = new short[x.Length];
        for (var i = 0; i < x.Length; i++) { double u1 = 1 - rnd.NextDouble(), u2 = rnd.NextDouble(); o[i] = (short)Math.Clamp(x[i] + Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2) * rms, -32768, 32767); }
        return o;
    }

    // the "end of transmission" frame is the reserved code 0x03C through the Golay code and the complement bits
    [Fact]
    public void EndOfTransmissionFrameMatches() =>
        Assert.Equal(0x1B75426Cu, ScampProtocol.AddReversalBits(ScampProtocol.GolayEncode(0x03C)));

    [Fact]
    public void GolayCorrectsThreeErrors()
    {
        var rnd = new Random(3);
        for (var t = 0; t < 200; t++)
        {
            var word = rnd.Next(0, 4096); var enc = ScampProtocol.GolayEncode(word);
            for (var e = 0; e < 3; e++) enc ^= 1u << rnd.Next(0, 24);
            var got = ScampProtocol.GolayDecode(enc, out _);
            // up to three flipped bits (some may cancel): always repaired
            Assert.Equal(word, got);
        }
    }

    [Theory]
    [InlineData("scampfsk")] [InlineData("scampook")] [InlineData("scfskfst")] [InlineData("scfskslw")] [InlineData("scookslw")] [InlineData("scfskvsl")]
    public void CleanSignalDecodes(string id)
    {
        var p = ScampParams.Find(id)!;
        var audio = ScampTx.Generate(p, Message, 1500, lead: 4000);
        var got = Run(p, audio);
        _out.WriteLine($"{id}: [{got.Replace("\n", "|")}]");
        Assert.Contains("IU2PYG SCAMP TEST", got);
    }

    [Theory]
    [InlineData("scampfsk")] [InlineData("scampook")] [InlineData("scfskvsl")]
    public void WorksAtOtherCarriers(string id)
    {
        var p = ScampParams.Find(id)!;
        foreach (var hz in new[] { 900.0, 1873.4, 2610.0 })
        {
            var got = Run(p, ScampTx.Generate(p, Message, hz, lead: 6000));
            Assert.True(got.Contains("IU2PYG SCAMP TEST"), $"{id} at {hz} Hz: [{got}]");
        }
    }

    [Theory]
    [InlineData("scampfsk")] [InlineData("scampook")] [InlineData("scfskfst")] [InlineData("scfskslw")] [InlineData("scookslw")] [InlineData("scfskvsl")]
    public void NoiseAloneGivesNoText(string id)
    {
        var p = ScampParams.Find(id)!; var x = WithNoise(new short[8000 * 40], 3000, 5);
        var got = Run(p, x);
        Assert.True(got.Length == 0, $"{id} printed [{got}] from noise");
    }
}
