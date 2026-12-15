using System;
using System.Linq;
using SDRCrew.Web.Services.Ftx;
using SDRCrew.Web.Services.Msk144;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class Msk144NativeTests
{
    private readonly ITestOutputHelper _out;
    public Msk144NativeTests(ITestOutputHelper o) { _out = o; }

    private static byte[] Bits(byte[] payload) { var b = new byte[77]; for (var i = 0; i < 77; i++) b[i] = (byte)((payload[i / 8] >> (7 - i % 8)) & 1); return b; }

    [Fact]
    public void Code_roundtrip_with_noise()
    {
        var payload = FtxMessage.PackStandard("K1JT", "WA4CQG", "EM72"); var bits = Bits(payload);
        var cw = Msk144Codec.Encode(bits);
        var rng = new Random(5);
        for (var trial = 0; trial < 20; trial++)
        {
            var llr = new float[128]; for (var i = 0; i < 128; i++) llr[i] = (float)((cw[i] == 1 ? 1 : -1) * 3.0 + rng.NextDouble() * 2 - 1 + (rng.NextDouble() - 0.5) * 3);
            var nh = Msk144Codec.Decode(llr, 10, out var m);
            Assert.True(nh >= 0, "trial " + trial);
            Assert.Equal(bits, m);
        }
    }

    [Fact]
    public void Real_recordings_against_jt9()
    {
        var dir = Js8NativeTests.RepoFile("research_notes", "samples", "msk144", "181211_120500.wav"); if (dir == null) return;
        foreach (var f in System.IO.Directory.GetFiles(System.IO.Path.GetDirectoryName(dir)!, "*.wav").OrderBy(x => x))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = new Msk144Decoder().Decode(Js8NativeTests.ReadWav(f));
            _out.WriteLine($"{System.IO.Path.GetFileName(f)}: {sw.Elapsed.TotalSeconds:0.0} s: " + string.Join(" ; ", r.Select(d => $"{d.Text} f {d.FrequencyHz:0} t {d.TimeSeconds:0.0} snr {d.SnrDb} avg {d.FramesAveraged}")));
        }
    }

    /// <summary>A burst of MSK144 frames (repeated) at <paramref name="snrDb"/> (power of the signal in 2500 Hz against the noise) inside 15 s of white Gaussian noise.</summary>
    internal static float[] Synth(string a, string b, string c, double snrDb, double startSeconds, double lengthSeconds, int seed, double carrier = 1500)
    {
        var bits = Bits(FtxMessage.PackStandard(a, b, c)); var cw = Msk144Codec.Encode(bits);
        var s8 = new[] { 0, 1, 1, 1, 0, 0, 1, 0 };
        var seq = new int[144]; for (var i = 0; i < 8; i++) { seq[i] = s8[i]; seq[56 + i] = s8[i]; }
        for (var i = 0; i < 48; i++) seq[8 + i] = cw[i]; for (var i = 0; i < 80; i++) seq[64 + i] = cw[48 + i];
        var bs = seq.Select(v => 2.0 * v - 1).ToArray(); var pp = Enumerable.Range(0, 12).Select(i => Math.Sin(i * Math.PI / 12)).ToArray();
        var xi = new double[864]; var xq = new double[864];
        for (var k = 0; k < 6; k++) xq[k] = bs[0] * pp[6 + k];
        for (var i = 1; i <= 71; i++) { var is0 = (i - 1) * 12 + 6; for (var k = 0; k < 12; k++) xq[is0 + k] = bs[2 * i] * pp[k]; }
        for (var k = 0; k < 6; k++) xq[864 - 6 + k] = bs[0] * pp[k];
        for (var i = 1; i <= 72; i++) { var is0 = (i - 1) * 12; for (var k = 0; k < 12; k++) xi[is0 + k] = bs[2 * i - 1] * pp[k]; }
        var n = 15 * 12000; var x = new float[n]; var rng = new Random(seed);
        // power of the unit-amplitude MSK signal is 0.5 (constant envelope); noise sigma from the 2500 Hz definition
        var amp = 1.0; var sigma = Math.Sqrt(amp * amp / 2 / Math.Pow(10, snrDb / 10) * 6000 / 2500);
        for (var i = 0; i < n; i++)
        {
            var g = sigma * Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble()); var t = i / 12000.0; var v = 0.0;
            if (t >= startSeconds && t < startSeconds + lengthSeconds) { var j = (int)Math.Round((t - startSeconds) * 12000) % 864; v = amp * (xi[j] * Math.Cos(2 * Math.PI * carrier * t) - xq[j] * Math.Sin(2 * Math.PI * carrier * t)); }
            x[i] = (float)((v + g) * 0.05);
        }
        return x;
    }

    [Fact]
    public void Synthetic_burst_decodes_and_jt9_agrees()
    {
        var x = Synth("K1ABC", "G4XYZ", "IO91", 10, 4.0, 0.3, 1);
        var r = new Msk144Decoder().Decode(x); _out.WriteLine(string.Join(" ; ", r.Select(d => $"{d.Text} f {d.FrequencyHz:0} t {d.TimeSeconds:0.0} snr {d.SnrDb}")));
        Assert.Contains(r, d => d.Text == "K1ABC G4XYZ IO91");
        var jt9 = Jt65NativeTests.Jt9Path(); if (jt9 == null) return;
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "000000_0001.wav"); WsprNativeTests.WriteWav(path, x);
        var theirs = Jt65NativeTests.RunJt9(path, "-k -p 15 -d 3 -f 1500 -F 100"); _out.WriteLine("jt9: " + string.Join(" | ", theirs));
        Assert.Contains(theirs, l => l.Contains("K1ABC G4XYZ IO91"));
    }

    [Fact]
    public void Weak_bursts_against_jt9()
    {
        if (Environment.GetEnvironmentVariable("MSK_HEAVY") != "1" || Jt65NativeTests.Jt9Path() == null) return;
        var n = int.Parse(Environment.GetEnvironmentVariable("MSK_N") ?? "10"); var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "000000_0001.wav");
        foreach (var snr in (Environment.GetEnvironmentVariable("MSK_SNR") ?? "-3,0,3").Split(',').Select(double.Parse))
        {
            int mine = 0, theirs = 0, falseMine = 0;
            for (var seed = 1; seed <= n; seed++)
            {
                var x = Synth("K1ABC", "G4XYZ", "IO91", snr, 3.0 + seed * 0.37, 0.25, seed, 1500 + (seed % 5 - 2) * 20);
                var r = new Msk144Decoder().Decode(x); if (r.Any(d => d.Text == "K1ABC G4XYZ IO91")) mine++; falseMine += r.Count(d => d.Text != "K1ABC G4XYZ IO91");
                WsprNativeTests.WriteWav(path, x); if (Jt65NativeTests.RunJt9(path, "-k -p 15 -d 3 -f 1500 -F 100").Any(l => l.Contains("K1ABC G4XYZ IO91"))) theirs++;
            }
            _out.WriteLine($"SNR {snr} dB (2500 Hz): native {mine}/{n} (false {falseMine}), jt9 {theirs}/{n}");
        }
    }
}
