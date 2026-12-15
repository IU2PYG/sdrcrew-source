using System;
using System.Linq;
using SDRCrew.Web.Services.Ftx;
using SDRCrew.Web.Services.Q65;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class Q65NativeTests
{
    private readonly ITestOutputHelper _out;
    public Q65NativeTests(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void Code_roundtrip()
    {
        var payload = FtxMessage.PackStandard("K1JT", "WA4CQG", "EM72");
        var msg = new int[13]; for (var s = 0; s < 12; s++) { var v = 0; for (var b = 0; b < 6; b++) { var i = s * 6 + b; v = (v << 1) | ((payload[i / 8] >> (7 - i % 8)) & 1); } msg[s] = v; }
        var l = 0; for (var b = 0; b < 5; b++) { var i = 72 + b; l = (l << 1) | ((payload[i / 8] >> (7 - i % 8)) & 1); } msg[12] = l * 2;
        var cw = Q65Codec.Encode(msg);
        // noiseless symbol probabilities: all mass on the sent tone
        var ix = new float[63 * 64]; for (var k = 0; k < 63; k++) for (var v = 0; v < 64; v++) ix[k * 64 + v] = v == cw[k] ? 0.97f : 0.03f / 63;
        var rc = Q65Codec.Decode(ix, 40, out var m2, out var y);
        Assert.True(rc >= 0, "rc " + rc); Assert.Equal(msg, m2); Assert.Equal(cw, y);
    }

    private static (int Period, int Sub) Mode(string name) => (int.Parse(new string(name.TakeWhile(char.IsDigit).ToArray())), name.SkipWhile(char.IsDigit).First() - 'A');

    [Fact]
    public void Real_recordings_against_jt9()
    {
        var any = Js8NativeTests.RepoFile("research_notes", "samples", "q65", "60A_EME_6m", "210106_1621.wav"); if (any == null) return;
        var root = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(any))!;
        var only = Environment.GetEnvironmentVariable("Q65_ONLY");
        foreach (var dir in System.IO.Directory.GetDirectories(root).OrderBy(d => d))
        {
            var (period, sub) = Mode(System.IO.Path.GetFileName(dir)); if (only != null && !System.IO.Path.GetFileName(dir).StartsWith(only)) continue;
            foreach (var wav in System.IO.Directory.GetFiles(dir, "*.wav").OrderBy(f => f))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var dec = new Q65Decoder(period, sub) { Depth = int.Parse(Environment.GetEnvironmentVariable("Q65_DEPTH") ?? "3"), Trace = l => _out.WriteLine(l) };
                var r = dec.Decode(Js8NativeTests.ReadWav(wav));
                _out.WriteLine($"{System.IO.Path.GetFileName(dir)}/{System.IO.Path.GetFileName(wav)}: {sw.Elapsed.TotalSeconds:0.0} s: " + string.Join(" ; ", r.Select(d => $"{d.Text} f {d.FrequencyHz:0} dt {d.Dt:0.0} snr {d.SnrDb}")));
            }
        }
    }

    private static readonly int[] Sync = { 1, 9, 12, 13, 15, 22, 23, 26, 27, 33, 35, 38, 46, 50, 55, 60, 62, 66, 69, 74, 76, 85 };

    internal static float[] Synth(string a, string b, string c, double snrDb, int period, int sub, double f0, double start, int seed)
    {
        var payload = FtxMessage.PackStandard(a, b, c);
        var msg = new int[13]; for (var s = 0; s < 12; s++) { var v = 0; for (var bb = 0; bb < 6; bb++) { var i = s * 6 + bb; v = (v << 1) | ((payload[i / 8] >> (7 - i % 8)) & 1); } msg[s] = v; }
        var l = 0; for (var bb = 0; bb < 5; bb++) { var i = 72 + bb; l = (l << 1) | ((payload[i / 8] >> (7 - i % 8)) & 1); } msg[12] = l * 2;
        var cw = Q65Codec.Encode(msg); var tone = new int[86]; var k = 0;
        for (var j = 1; j <= 85; j++) { if (Sync.Contains(j)) tone[j] = 0; else { tone[j] = cw[k] + 1; k++; } }
        var nsps = period switch { 15 => 1800, 30 => 3600, 60 => 7200, 120 => 16000, _ => 41472 }; var baud = 12000.0 / nsps; var n = period * 12000; var x = new float[n]; var rng = new Random(seed);
        var sigma = Math.Sqrt(0.5 / Math.Pow(10, snrDb / 10) * 6000 / 2500); double phase = 0;
        for (var i = 0; i < n; i++)
        {
            var g = sigma * Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble()); var t = i / 12000.0 - start; var v = 0.0;
            var sym = (int)Math.Floor(t / (nsps / 12000.0)) + 1;
            if (sym >= 1 && sym <= 85) { var f = f0 + tone[sym] * (1 << sub) * baud; phase += 2 * Math.PI * f / 12000.0; v = Math.Sin(phase); }
            x[i] = (float)((v + g) * 0.05);
        }
        return x;
    }

    [Fact]
    public void Synthetic_signal_decodes_and_jt9_agrees()
    {
        var x = Synth("K1ABC", "G4XYZ", "IO91", -15, 60, 0, 1200, 1.0, 1);
        var r = new Q65Decoder(60, 0).Decode(x); _out.WriteLine(string.Join(" ; ", r.Select(d => $"{d.Text} f {d.FrequencyHz:0.0} dt {d.Dt:0.00} snr {d.SnrDb}")));
        Assert.Contains(r, d => d.Text == "K1ABC G4XYZ IO91");
        var jt9 = Jt65NativeTests.Jt9Path(); if (jt9 == null) return;
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "000000_0001.wav"); WsprNativeTests.WriteWav(path, x);
        var theirs = Jt65NativeTests.RunJt9(path, "-3 -p 60 -b A -d 3 -f 1500 -F 1000"); _out.WriteLine("jt9: " + string.Join(" | ", theirs));
        Assert.Contains(theirs, l => l.Contains("K1ABC G4XYZ IO91"));
    }

    [Fact]
    public void Weak_signals_against_jt9()
    {
        if (Environment.GetEnvironmentVariable("Q65_HEAVY") != "1" || Jt65NativeTests.Jt9Path() == null) return;
        var n = int.Parse(Environment.GetEnvironmentVariable("Q65_N") ?? "8"); var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "000000_0001.wav");
        foreach (var snr in (Environment.GetEnvironmentVariable("Q65_SNR") ?? "-26,-24,-22").Split(',').Select(double.Parse))
        {
            int mine = 0, theirs = 0, falseMine = 0;
            for (var seed = 1; seed <= n; seed++)
            {
                var x = Synth("K1ABC", "G4XYZ", "IO91", snr, 60, 0, 900 + seed * 37.3, 1.0 + seed * 0.05, seed);
                var r = new Q65Decoder(60, 0).Decode(x); if (r.Any(d => d.Text == "K1ABC G4XYZ IO91")) mine++; falseMine += r.Count(d => d.Text != "K1ABC G4XYZ IO91");
                WsprNativeTests.WriteWav(path, x); if (Jt65NativeTests.RunJt9(path, "-3 -p 60 -b A -d 3 -f 1500 -F 1000").Any(l => l.Contains("K1ABC G4XYZ IO91"))) theirs++;
            }
            _out.WriteLine($"SNR {snr} dB (2500 Hz): native {mine}/{n} (false {falseMine}), jt9 {theirs}/{n}");
        }
    }

    [Fact]
    public void Synthetic_periods_and_submodes_decode_like_jt9()
    {
        foreach (var (period, sub, snr) in new[] { (15, 0, -8.0), (30, 0, -14.0), (60, 1, -14.0), (60, 2, -12.0), (120, 3, -12.0), (60, 4, -10.0) })
        {
            var x = Synth("K1ABC", "G4XYZ", "IO91", snr, period, sub, 1000 + sub * 100, period >= 60 ? 1.0 : 0.5, 7);
            var r = new Q65Decoder(period, sub) { Depth = 2 }.Decode(x); var mine = r.Any(d => d.Text == "K1ABC G4XYZ IO91");
            var jt9 = Jt65NativeTests.Jt9Path(); var theirs = "n/a";
            if (jt9 != null) { var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "000000_0001.wav"); WsprNativeTests.WriteWav(path, x); theirs = Jt65NativeTests.RunJt9(path, $"-3 -p {period} -b {(char)('A' + sub)} -d 3 -f 1500 -F 1000").Any(l => l.Contains("K1ABC G4XYZ IO91")).ToString(); }
            _out.WriteLine($"{period} s sub {(char)('A' + sub)} at {snr} dB: native {mine}, jt9 {theirs}");
            Assert.True(mine, $"{period}/{sub}");
        }
    }

    [Fact]
    public void A_priori_passes_help_on_weak_CQ_and_replies()
    {
        if (Environment.GetEnvironmentVariable("Q65_HEAVY") != "1") return;
        var snr = double.Parse(Environment.GetEnvironmentVariable("Q65_APSNR") ?? "-28", System.Globalization.CultureInfo.InvariantCulture); var n = int.Parse(Environment.GetEnvironmentVariable("Q65_N") ?? "8");
        foreach (var (a, b, c, text, mycall) in new[] { ("CQ", "K1ABC", "FN42", "CQ K1ABC FN42", (string?)null), ("IU2PYG", "K1ABC", "-12", "IU2PYG K1ABC -12", "IU2PYG") })
        {
            int plain = 0, ap = 0, falses = 0;
            for (var seed = 1; seed <= n; seed++)
            {
                var x = Synth(a, b, c, snr, 60, 0, 900 + seed * 41.1, 1.0 + seed * 0.05, 50 + seed);
                if (new Q65Decoder(60, 0) { UseAp = false }.Decode(x).Any(d => d.Text == text)) plain++;
                var r = new Q65Decoder(60, 0) { MyCall = mycall }.Decode(x); if (r.Any(d => d.Text == text)) ap++; falses += r.Count(d => d.Text != text);
            }
            _out.WriteLine($"{text} at {snr} dB: without AP {plain}/{n}, with AP {ap}/{n} (false {falses})");
        }
    }
}
