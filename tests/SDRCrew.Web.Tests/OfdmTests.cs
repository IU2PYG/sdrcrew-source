using SDRCrew.Web.Services.Modes;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

// OFDM 500F/750F/2000F/2000 of fldigi (KL4YFD). The audio in TestData/ofdm was made by fldigi 4.1.23's own transmit code compiled stand-alone
// (tools/ofdmref); 4.1.23 is the last release where these modes work (4.2.x comments them out and falls back to PSK31).
public class OfdmTests
{
    private readonly ITestOutputHelper _out;
    public OfdmTests(ITestOutputHelper o) { _out = o; }

    internal static short[] ReadWav(string name)
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "ofdm", name)); var n = (raw.Length - 44) / 2; var s = new short[n];
        Buffer.BlockCopy(raw, 44, s, 0, n * 2); return s;
    }

    [Theory]
    [InlineData("ofdm500f")] [InlineData("ofdm750f")] [InlineData("ofdm2000f")] [InlineData("ofdm2000")]
    public void ReadsOriginalTransmitter(string id)
    {
        var p = Psk8Params.Find(id)!;
        var got = Psk8Tests.Run(p, Psk8Tests.To8k(ReadWav(id + ".wav")), info: _out);
        _out.WriteLine($"{id}: [{got.Replace("\n", "|")}]");
        Assert.Contains("CQ CQ DE IU2PYG OFDM TEST 73 THE QUICK BROWN FOX", got);
    }

    [Theory]
    [InlineData("ofdm500f")] [InlineData("ofdm750f")] [InlineData("ofdm2000f")] [InlineData("ofdm2000")]
    public void ReadsOriginalTransmitterCarrierGiven(string id)
    {
        var p = Psk8Params.Find(id)!; var audio = Psk8Tests.To8k(ReadWav(id + ".wav"));
        var d = new Psk8Decoder(p); d.ForceCarrier(p.Center); var sb = new System.Text.StringBuilder(); d.Text += t => sb.Append(t); d.Info += i => _out.WriteLine("info: " + i);
        for (var i = 0; i < audio.Length; i += 800) d.Feed(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
        _out.WriteLine($"{id}: [{sb.ToString().Replace((char)10, (char)124)}]");
        Assert.Contains("CQ CQ DE IU2PYG OFDM TEST 73 THE QUICK BROWN FOX", sb.ToString());
    }

    // our transmitter (sample for sample the same as fldigi's, checked block by block) through our receiver, with the carriers to be found
    [Theory]
    [InlineData("ofdm500f")] [InlineData("ofdm750f")] [InlineData("ofdm2000f")] [InlineData("ofdm2000")]
    public void RoundTrip(string id)
    {
        var p = Psk8Params.Find(id)!;
        var audio = Psk8Tests.To8k(Psk8Tx.Generate(p, "CQ CQ DE IU2PYG OFDM TEST 73 THE QUICK BROWN FOX", p.Center + 40, idleChars: 5));
        var got = Psk8Tests.Run(p, audio);
        _out.WriteLine($"{id}: [{got}]");
        Assert.Contains("OFDM TEST 73 THE QUICK BROWN FOX", got);
    }

    // pure noise must not print anything
    [Theory]
    [InlineData("ofdm500f")] [InlineData("ofdm750f")] [InlineData("ofdm2000f")] [InlineData("ofdm2000")]
    public void NoiseOnlyPrintsNothing(string id)
    {
        var p = Psk8Params.Find(id)!; var noise = Psk8Tests.To8k(new short[16000 * 90], 3000, 5);
        var got = Psk8Tests.Run(p, noise);
        Assert.True(got.Length <= 3, $"{id} printed {got.Length} characters on noise: [{got}]");
    }

    static double Lcs(string a, string b)
    {
        if (a.Length == 0) return 0; var m = new int[a.Length + 1, b.Length + 1];
        for (var i = 1; i <= a.Length; i++) for (var j = 1; j <= b.Length; j++) m[i, j] = a[i - 1] == b[j - 1] ? m[i - 1, j - 1] + 1 : Math.Max(m[i - 1, j], m[i, j - 1]);
        return m[a.Length, b.Length] / (double)a.Length;
    }

    // white noise on the original transmitter's audio; the real fldigi 4.1.23 reads (measured 2026-11-24, 2 seeds): 500F at 9000 100 %, 750F at 5000 100 %, 2000F at 2500 100 %
    [Theory]
    [InlineData("ofdm500f", 9000)] [InlineData("ofdm750f", 5000)] [InlineData("ofdm2000f", 2500)]
    public void WithNoise(string id, int rms)
    {
        var p = Psk8Params.Find(id)!; var clean = ReadWav(id + ".wav"); double got = 0; const int runs = 2;
        for (var seed = 1; seed <= runs; seed++) got += Lcs("CQ CQ DE IU2PYG OFDM TEST 73 THE QUICK BROWN FOX", Psk8Tests.Run(p, Psk8Tests.To8k(Mt63Tests.WithNoise(clean, rms, seed)))) / runs;
        _out.WriteLine($"{id} noise {rms}: {got * 100:0} %");
        Assert.True(got >= 0.9, $"{id}: only {got * 100:0} % at noise {rms}");
    }
}
