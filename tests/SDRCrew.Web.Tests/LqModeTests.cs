using System.Text.Json;
using System.Text.RegularExpressions;
using SDRCrew.Web.Services.Ftx;
using Xunit;

namespace SDRCrew.Web.Tests;

// LQ8, LQ4, LQ2 and LQ16 (HB9IPH): our receive side against the author's reference vectors, then whole slots with noise.
public class LqModeTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public LqModeTests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    private sealed record Vector(string Id, FtxProtocol Mode, string Text, byte[] Payload, byte[] Tones);

    private static List<Vector> Vectors()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "lq_golden.json")));
        return doc.RootElement.GetProperty("vectors").EnumerateArray().Select(v => new Vector(v.GetProperty("id").GetString()!,
            Enum.Parse<FtxProtocol>(v.GetProperty("mode").GetString()!, true), v.GetProperty("text").GetString()!,
            Convert.FromHexString(v.GetProperty("payload").GetString()!), v.GetProperty("tones").GetString()!.Select(c => (byte)(c - '0')).ToArray())).ToList();
    }

    [Fact]
    public void TonesMatchTheReferenceVectors()
    {
        var all = Vectors(); Assert.Equal(196, all.Count);
        foreach (var v in all) Assert.True(FtxCodec.Tones(v.Payload, v.Mode).SequenceEqual(v.Tones), v.Id);
    }

    [Fact]
    public void MessagesAreWrittenAsInTheReferenceVectors()
    {
        var all = Vectors();
        // every callsign that appears in a vector counts as heard before, so hashed ones can be written out
        var known = all.SelectMany(v => Regex.Split(v.Text, @"[\s<>]+")).Where(t => t.Length >= 3 && t.Any(char.IsDigit) && t.Any(char.IsLetter))
            .SelectMany(t => new[] { t, t.EndsWith("/P") ? t[..^2] : t }).Distinct().ToList();
        var wrong = new List<string>();
        foreach (var v in all.Where(v => v.Mode == FtxProtocol.Lq8))
        {
            // where the reference shows the bare hash, the author's vector was written without knowing the callsign
            var text = LqMessage.Unpack(v.Payload, Regex.IsMatch(v.Text, "<[0-9a-f]{4,6}>") ? null : known)?.Text;
            if (text != v.Text) wrong.Add($"{v.Id}: expected \"{v.Text}\", got \"{text}\"");
        }
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    [Theory]
    [InlineData(FtxProtocol.Lq8, -16.0)]
    [InlineData(FtxProtocol.Lq16, -19.0)]
    [InlineData(FtxProtocol.Lq4, -12.0)]
    [InlineData(FtxProtocol.Lq2, -8.0)]
    public void SlotsWithNoiseAreDecoded(FtxProtocol proto, double snr)
    {
        var sigs = Vectors().Where(v => v.Mode == proto && v.Id.StartsWith("GV_CQ_STD_01") || v.Mode == proto && v.Id.StartsWith("GV_FREE_TEXT_05")).ToList();
        Assert.Equal(2, sigs.Count);
        const int Fs = 12000; var ok = 0;
        for (var seed = 0; seed < 3; seed++)
        {
            var rng = new Random(50 + seed); var x = new float[(int)(proto.SlotSeconds() * Fs)]; const double Sigma = 0.05; var fine = new FtxFine(proto, Fs);
            for (var i = 0; i < x.Length; i++) x[i] = (float)(Sigma * Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble()));
            var start = proto == FtxProtocol.Lq2 ? 0.2 : 0.5; var amp = Math.Sqrt(2 * Math.Pow(10, snr / 10) * (2 * Sigma * Sigma / Fs) * 2500);
            for (var s = 0; s < sigs.Count; s++)
            {
                var tones = sigs[s].Tones; var first = (int)(start * Fs); var last = Math.Min(x.Length - 1, (int)((start + tones.Length * fine.SymbolPeriod) * Fs) - 1);
                var ph = fine.Phase(tones, 700 + 800 * s + 3.3 * seed, first / (double)Fs - start, Fs, last - first + 1);
                for (var i = first; i <= last; i++) x[i] += (float)(amp * Math.Cos(ph[i - first]));
            }
            var got = new FtxDecoder(proto).Decode(x);
            _out.WriteLine($"{proto} {snr} dB: " + string.Join(" | ", got.Select(g => $"{g.Text} {g.SnrDb:0} dB {g.TimeSeconds:0.00} s")));
            ok += sigs.Count(v => got.Any(g => g.Text == v.Text));
            Assert.All(got, g => Assert.Contains(g.Text, sigs.Select(v => v.Text)));
        }
        Assert.Equal(6, ok);
    }
}
