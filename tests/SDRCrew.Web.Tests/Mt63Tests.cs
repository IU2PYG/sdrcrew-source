using SDRCrew.Web.Services.Modes;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class Mt63Tests
{
    private readonly ITestOutputHelper _out;
    public Mt63Tests(ITestOutputHelper o) { _out = o; }

    internal const string Message = "CQ CQ DE IU2PYG MT63 TEST 73";

    internal static short[] WithNoise(short[] clean, double rms, int seed)
    {
        var r = new Random(seed); var o = new short[clean.Length];
        for (var i = 0; i < o.Length; i++)
        {
            var u1 = 1.0 - r.NextDouble(); var u2 = r.NextDouble(); var g = Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            o[i] = (short)Math.Clamp(clean[i] + g * rms, short.MinValue, short.MaxValue);
        }
        return o;
    }

    internal static string Run(Mt63Params p, short[] audio)
    {
        var d = new Mt63StreamDecoder(p); var sb = new System.Text.StringBuilder(); d.Text += t => sb.Append(t);
        for (var i = 0; i < audio.Length; i += 800) d.Feed(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
        return sb.ToString();
    }

    [Theory]
    [InlineData("mt63-500s")] [InlineData("mt63-500l")] [InlineData("mt63-1000s")] [InlineData("mt63-1000l")] [InlineData("mt63-2000s")] [InlineData("mt63-2000l")]
    public void RoundTrip(string id)
    {
        var p = Mt63Params.Find(id)!;
        var audio = Mt63Tx.Generate(p, Message, 1500, idleSymbols: 40, lead: 8000, tail: 16000);
        var got = Run(p, audio);
        _out.WriteLine($"{id}: [{got}]");
        Assert.Contains("IU2PYG MT63 TEST", got);
    }
}

// fldigi.exe cannot be the oracle for MT63 (its benchmark mode hands the whole file to rx_process in one call and MT63 drops it); the original code is used instead, see tools/mt63ref

public class Mt63Reference
{
    private readonly ITestOutputHelper _out;
    public Mt63Reference(ITestOutputHelper o) { _out = o; }

    internal static short[] ReadWav(string name)
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "mt63", name)); var n = (raw.Length - 44) / 2; var s = new short[n];
        Buffer.BlockCopy(raw, 44, s, 0, n * 2); return s;
    }

    // audio made by the ORIGINAL MT63 transmitter of fldigi (compiled stand-alone, see tools/mt63ref): our receiver must read it
    [Theory]
    [InlineData("mt63-500s", "mt63_500s.wav")] [InlineData("mt63-500l", "mt63_500l.wav")] [InlineData("mt63-1000s", "mt63_1000s.wav")] [InlineData("mt63-1000l", "mt63_1000l.wav")]
    [InlineData("mt63-2000s", "mt63_2000s.wav")] [InlineData("mt63-2000l", "mt63_2000l.wav")] [InlineData("mt63-500s", "mt63_500s_c1700.wav")] [InlineData("mt63-1000l", "mt63_1000l_c1250.wav")]
    public void ReadsOriginalTransmitter(string id, string file)
    {
        var p = Mt63Params.Find(id)!; var got = Mt63Tests.Run(p, ReadWav(file));
        _out.WriteLine($"{file}: [{got.Replace("\n", "|")}]");
        Assert.Contains("CQ CQ DE IU2PYG MT63 TEST 73", got);
    }
}

public class Mt63Trace
{
    // MT63_TRACE=<wav> MT63_ID=<id> MT63_OUT=<csv>: the receiver's raw output per symbol, same columns as the reference harness
    [Fact]
    public void Trace()
    {
        var wav = Environment.GetEnvironmentVariable("MT63_TRACE"); if (wav == null) return;
        var p = Mt63Params.Find(Environment.GetEnvironmentVariable("MT63_ID") ?? "mt63-1000s")!;
        var raw = File.ReadAllBytes(wav); var n = (raw.Length - 44) / 2; var s = new short[n]; Buffer.BlockCopy(raw, 44, s, 0, n * 2);
        var center = double.Parse(Environment.GetEnvironmentVariable("MT63_CENTER") ?? "1500", System.Globalization.CultureInfo.InvariantCulture);
        var integ = int.Parse(Environment.GetEnvironmentVariable("MT63_INTEG") ?? "16");
        var rx = new Mt63Rx(); rx.Preset(center, p.Bandwidth, p.LongInterleave, integ);
        var sb = new System.Text.StringBuilder();
        for (var o = 0; o < n; o += 1024)
        {
            var len = Math.Min(1024, n - o); var d = new double[len]; for (var i = 0; i < len; i++) d[i] = s[o + i] / 32768.0;
            rx.Output.Clear(); rx.Process(d, len);
            foreach (var c in rx.Output) sb.Append(System.FormattableString.Invariant($"{(rx.Locked ? 1 : 0)},{c},{rx.FecSnr:0.000},{rx.TotalFreqOffset:0.0}\n"));
        }
        File.WriteAllText(Environment.GetEnvironmentVariable("MT63_OUT")!, sb.ToString());
    }
}

public class Mt63Noise
{
    private readonly ITestOutputHelper _out;
    public Mt63Noise(ITestOutputHelper o) { _out = o; }

    // pure noise must not print anything (the receiver locks now and then on noise, the gate keeps the text clean)
    [Theory]
    [InlineData("mt63-500s")] [InlineData("mt63-500l")] [InlineData("mt63-1000s")] [InlineData("mt63-1000l")] [InlineData("mt63-2000s")] [InlineData("mt63-2000l")]
    public void NoiseOnlyPrintsNothing(string id)
    {
        var p = Mt63Params.Find(id)!; var noise = Mt63Tests.WithNoise(new short[8000 * 90], 3000, 7);
        var got = Mt63Tests.Run(p, noise);
        _out.WriteLine($"{id}: [{got.Replace("\n", "|")}]");
        Assert.True(got.Length <= 2, $"{id} printed {got.Length} characters on noise: [{got}]");
    }

    static double Lcs(string a, string b)
    {
        if (a.Length == 0) return 0; var m = new int[a.Length + 1, b.Length + 1];
        for (var i = 1; i <= a.Length; i++) for (var j = 1; j <= b.Length; j++) m[i, j] = a[i - 1] == b[j - 1] ? m[i - 1, j - 1] + 1 : Math.Max(m[i - 1, j], m[i, j - 1]);
        return m[a.Length, b.Length] / (double)a.Length;
    }

    // how much of the message survives at a given noise level (the original receiver, by hand with the same audio: see PROVE_FLDIGI_NATIVO.md)
    [Theory]
    [InlineData("mt63-1000s", "mt63_1000s.wav", 4000)] [InlineData("mt63-1000l", "mt63_1000l.wav", 6000)] [InlineData("mt63-500l", "mt63_500l.wav", 6000)] [InlineData("mt63-2000l", "mt63_2000l.wav", 6000)]
    public void WithNoise(string id, string file, int rms)
    {
        var p = Mt63Params.Find(id)!; var clean = Mt63Reference.ReadWav(file); double got = 0; const int runs = 3;
        for (var seed = 1; seed <= runs; seed++) got += Lcs("CQ CQ DE IU2PYG MT63 TEST 73", Mt63Tests.Run(p, Mt63Tests.WithNoise(clean, rms, seed))) / runs;
        _out.WriteLine($"{id} noise {rms}: {got * 100:0} %");
        Assert.True(got >= 0.8, $"{id}: only {got * 100:0} % at noise {rms}");
    }
}
