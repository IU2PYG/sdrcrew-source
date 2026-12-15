using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SDRCrew.Web.Services.Modes;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class MfskNativeTests
{
    private readonly ITestOutputHelper _out;
    public MfskNativeTests(ITestOutputHelper o) { _out = o; }

    internal const string Sample = "CQ CQ CQ DE IU2PYG IU2PYG K. THE QUICK BROWN FOX JUMPS OVER THE LAZY DOG 0123456789";
    private static readonly Dictionary<string, int> FldigiId = new() { ["mfsk4"] = 41, ["mfsk8"] = 38, ["mfsk11"] = 42, ["mfsk16"] = 39, ["mfsk22"] = 43, ["mfsk31"] = 44, ["mfsk32"] = 40, ["mfsk64"] = 45, ["mfsk128"] = 46, ["mfsk64l"] = 47, ["mfsk128l"] = 48 };

    internal static float[] AddNoise(float[] x, double snrDbIn, int rate, int seed, double bandwidth)
    {
        // power of the signal (while it is on) against white Gaussian noise in a band of `bandwidth` Hz
        double ps = 0; var n = 0; foreach (var v in x) if (v != 0) { ps += v * (double)v; n++; }
        ps /= Math.Max(1, n);
        var pn = ps / Math.Pow(10, snrDbIn / 10) * (rate / 2.0) / bandwidth;
        var rng = new Random(seed); var o = new float[x.Length]; var sigma = Math.Sqrt(pn);
        for (var i = 0; i < x.Length; i++) o[i] = (float)(x[i] + sigma * Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble()));
        return o;
    }

    internal static string RunFldigi(float[] x, int modem, double freq)
    {
        var exe = Js8NativeTests.RepoFile("tools", "fldigi", "fldigi.exe"); if (exe == null) return "";
        var dir = Path.Combine(Path.GetTempPath(), "mfsktest_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        var wav = Path.Combine(dir, "in.wav"); var outp = Path.Combine(dir, "out.txt"); var home = Path.Combine(dir, "home"); Directory.CreateDirectory(home);
        var peak = x.Max(Math.Abs); var scaled = x.Select(v => v / peak * 0.5f).ToArray();
        // 8 s of noise at the end, like the app does, so the last symbols leave the interleaver
        var pad = new float[8 * 8000]; var rng = new Random(1); for (var i = 0; i < pad.Length; i++) pad[i] = (float)(rng.NextDouble() - 0.5) * 0.002f;
        WsprNativeTests.WriteWav(wav, scaled.Concat(pad).ToArray());
        var psi = new System.Diagnostics.ProcessStartInfo { FileName = exe, WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "--home-dir", home, "--benchmark-modem", modem.ToString(), "--benchmark-frequency", ((int)Math.Round(freq)).ToString(), "--benchmark-afc", "1", "--benchmark-squelch", "1", "--benchmark-squelch-level", "10", "--benchmark-input", wav, "--benchmark-output", outp }) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!; p.StandardOutput.ReadToEndAsync(); p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(120000)) { try { p.Kill(true); } catch { } }
        var text = File.Exists(outp) ? File.ReadAllText(outp, Encoding.Latin1) : "";
        try { Directory.Delete(dir, true); } catch { }
        return new string(text.Where(c => c >= 32 && c < 127 || c == '\n').ToArray());
    }

    internal static string RunNative(MfskParams p, float[] x, double freq)
    {
        var rx = new MfskReceiver(p, freq); var sb = new StringBuilder();
        rx.Char += c => sb.Append(c == '\r' ? '\n' : (char)c);
        foreach (var v in x) rx.Process(v);
        for (var i = 0; i < p.SampleRate * 8; i++) rx.Process(0);           // the flush
        return sb.ToString();
    }

    private static string Norm(string s) => new string(s.Where(c => c >= 32 && c < 127).ToArray()).Trim();

    private static int Errors(string text, string truth)
    {
        // approximate string matching: the cheapest alignment of the whole truth against any piece of the text found
        var a = Norm(text); var b = truth; var best = b.Length;
        var prev = new int[b.Length + 1]; var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = 0;
            for (var j = 1; j <= b.Length; j++) cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            best = Math.Min(best, cur[b.Length]);
            (prev, cur) = (cur, prev);
        }
        return best;
    }

    [Fact]
    public void Noiseless_round_trip()
    {
        foreach (var id in new[] { "mfsk8", "mfsk16", "mfsk31", "mfsk32", "mfsk64", "mfsk128", "mfsk64l", "mfsk128l" })
        {
            var p = MfskParams.Find(id)!; var x = MfskEncoder.Generate(p, Sample, 1500);
            var text = RunNative(p, x, 1500); _out.WriteLine($"{id}: {text.Replace('\n', '|')}");
            Assert.Contains(Sample.Substring(0, 60), text);
        }
    }

    [Fact]
    public void Fldigi_reads_our_transmitter()
    {
        if (Js8NativeTests.RepoFile("tools", "fldigi", "fldigi.exe") == null) return;
        foreach (var id in new[] { "mfsk16", "mfsk32", "mfsk64", "mfsk8", "mfsk64l", "mfsk128l" })
        {
            var p = MfskParams.Find(id)!; var x = MfskEncoder.Generate(p, Sample, 1500);
            var theirs = RunFldigi(x, FldigiId[id], 1500); _out.WriteLine($"{id} fldigi: {theirs.Replace('\n', '|')}");
            Assert.Contains(Sample.Substring(0, 40), theirs);
        }
    }

    [Fact]
    public void Weak_signals_against_fldigi()
    {
        if (Environment.GetEnvironmentVariable("MFSK_HEAVY") != "1") return;
        var id = Environment.GetEnvironmentVariable("MFSK_ID") ?? "mfsk16"; var p = MfskParams.Find(id)!;
        var clean = MfskEncoder.Generate(p, Sample, 1500);
        foreach (var snr in (Environment.GetEnvironmentVariable("MFSK_SNR") ?? "-8,-10,-12,-14").Split(',').Select(double.Parse))
        {
            int en = 0, ef = 0; const int Runs = 4;
            for (var seed = 1; seed <= Runs; seed++)
            {
                var x = AddNoise(clean, snr, p.SampleRate, seed, 2500);
                en += Errors(RunNative(p, x, 1500), Sample); ef += Errors(RunFldigi(x, FldigiId[id], 1500), Sample);
            }
            _out.WriteLine($"{id} SNR {snr} dB (2500 Hz): errors native {en}, fldigi {ef} (over {Runs} runs of {Sample.Length} characters)");
        }
    }

    private static short[] To8k(float[] x, int rate)
    {
        var peak = x.Max(Math.Abs); var g = 12000f / peak;                 // keeps the noise inside the 16 bits
        short S(double v) => (short)Math.Clamp(v * g, short.MinValue, short.MaxValue);
        if (rate == 8000) return x.Select(v => S(v)).ToArray();
        var n = (int)((long)x.Length * 8000 / rate); var o = new short[n];
        for (var i = 0; i < n; i++) { var pos = (double)i * rate / 8000; var k = (int)pos; var t = pos - k; var a = x[Math.Min(k, x.Length - 1)]; var b = x[Math.Min(k + 1, x.Length - 1)]; o[i] = S(a + (b - a) * t); }
        return o;
    }

    [Fact]
    public void Streaming_decoder_finds_the_carrier_and_reads_every_mode()
    {
        foreach (var (id, centre) in new[] { ("mfsk16", 1337.0), ("mfsk32", 1710.0), ("mfsk64", 1500.0), ("mfsk22", 1620.0), ("mfsk11", 1210.0), ("mfsk8", 1800.0) })
        {
            var p = MfskParams.Find(id)!; var x = MfskEncoder.Generate(p, Sample, centre);
            var pcm = To8k(AddNoise(x, -2, p.SampleRate, 3, 2500), p.SampleRate).ToList(); pcm.AddRange(new short[8000 * 4]);
            var dec = new MfskDecoder(p); var sb = new StringBuilder(); dec.Text += t => sb.Append(t); string info = ""; dec.Info += i => info = i;
            var arr = pcm.ToArray(); for (var i = 0; i < arr.Length; i += 1000) dec.Feed(arr.AsSpan(i, Math.Min(1000, arr.Length - i)));
            _out.WriteLine($"{id} @ {centre}: [{info}] {sb.ToString().Replace((char)10, (char)124)}");
            Assert.True(Errors(sb.ToString(), Sample) <= 6, $"{id}: {Errors(sb.ToString(), Sample)} errors");
        }
    }

    [Fact]
    public void Debug_carrier()
    {
        if (Environment.GetEnvironmentVariable("MFSK_DEBUG") == null) return;
        var p = MfskParams.Find("mfsk16")!; var x = MfskEncoder.Generate(p, Sample, 1337);
        var pcm = To8k(AddNoise(x, -6, 8000, 3, 2500), 8000);
        foreach (var n in new[] { 24000, 48000, 80000 }) _out.WriteLine($"{n}: carrier {SDRCrew.Web.Services.Modes.FldigiDecoder.FindCarrierPublic(pcm.Take(n).ToArray(), 250)} noise-free {SDRCrew.Web.Services.Modes.FldigiDecoder.FindCarrierPublic(To8k(x, 8000).Take(n).ToArray(), 250)}");
    }

    [Fact]
    public void Fldigi_reads_the_other_modes_too()
    {
        if (Environment.GetEnvironmentVariable("MFSK_HEAVY") != "1" || Js8NativeTests.RepoFile("tools", "fldigi", "fldigi.exe") == null) return;
        foreach (var id in new[] { "mfsk11", "mfsk22", "mfsk31", "mfsk128", "mfsk4" })
        {
            var p = MfskParams.Find(id)!; var x = MfskEncoder.Generate(p, Sample.Substring(0, 40), 1500);
            var theirs = RunFldigi(x, FldigiId[id], 1500); var ours = RunNative(p, x, 1500);
            _out.WriteLine($"{id}: fldigi errors {Errors(theirs, Sample.Substring(0, 40))}, native errors {Errors(ours, Sample.Substring(0, 40))}: fldigi [{theirs.Replace((char)10, (char)124)}]");
        }
    }
}
