using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Js8;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class Js8NativeTests
{
    private readonly ITestOutputHelper _out;
    public Js8NativeTests(ITestOutputHelper o) { _out = o; }

    internal static string? RepoFile(params string[] parts)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null) { var p = Path.Combine(new[] { d.FullName }.Concat(parts).ToArray()); if (File.Exists(p)) return p; d = d.Parent; }
        return null;
    }

    internal static string? Js8CliPath() => RepoFile("tools", "js8", "js8cli.exe");

    /// <summary>The frames a js8cli run printed: "snr dt freq mode type quality frame | message".</summary>
    internal static List<(int Snr, double Dt, double Freq, int Type, string Frame, string Text)> RunJs8Cli(string wav, char mode)
    {
        var exe = Js8CliPath(); var res = new List<(int, double, double, int, string, string)>(); if (exe == null) return res;
        var psi = new ProcessStartInfo { FileName = exe, Arguments = $"\"{wav}\" {mode}", WorkingDirectory = Path.GetDirectoryName(exe)!, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var pr = Process.Start(psi)!; var o = pr.StandardOutput.ReadToEnd(); pr.WaitForExit(120000);
        foreach (var l in o.Split('\n'))
        {
            var bar = l.IndexOf('|'); if (bar < 0) continue;
            var f = l[..bar].Split(' ', StringSplitOptions.RemoveEmptyEntries); if (f.Length < 7) continue;
            res.Add((int.Parse(f[0]), double.Parse(f[1], System.Globalization.CultureInfo.InvariantCulture), double.Parse(f[2], System.Globalization.CultureInfo.InvariantCulture), int.Parse(f[4]), f[6], l[(bar + 1)..].Trim()));
        }
        return res;
    }

    /// <summary>A period of one or more JS8 signals plus white noise; SNR is in 2500 Hz as JS8Call reports it.</summary>
    internal static float[] Synth(Js8Submode mode, (string Frame, int Type, double FreqHz, double SnrDb, double StartSeconds)[] signals, int seed = 1)
    {
        var n = 12000 * mode.Seconds; var x = new float[n]; var rnd = new Random(seed);
        double sigma = 0.1;
        for (var i = 0; i < n; i++) { double u1 = 1 - rnd.NextDouble(), u2 = rnd.NextDouble(); x[i] = (float)(sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2)); }
        foreach (var s in signals)
        {
            var tones = Js8Codec.Tones(s.Frame, s.Type, mode.Costas)!;
            // noise power in 2500 Hz = sigma^2 * 2500 / 6000; amplitude from the SNR
            var a = Math.Sqrt(2 * sigma * sigma * (2500.0 / 6000.0) * Math.Pow(10, s.SnrDb / 10));
            double phase = 0; var start = (int)Math.Round(s.StartSeconds * 12000);
            for (var k = 0; k < Js8Codec.Symbols; k++)
                for (var j = 0; j < mode.Nsps; j++)
                {
                    var idx = start + k * mode.Nsps + j;
                    phase += 2 * Math.PI * (s.FreqHz + tones[k] * mode.ToneSpacing) / 12000;
                    if (idx >= 0 && idx < n) x[idx] += (float)(a * Math.Sin(phase));
                }
        }
        return x;
    }

    internal static float[] ReadWav(string path)
    {
        var b = File.ReadAllBytes(path); var pos = 12;
        while (pos + 8 <= b.Length)
        {
            var len = BitConverter.ToInt32(b, pos + 4);
            if (b[pos] == 'd' && b[pos + 1] == 'a' && b[pos + 2] == 't' && b[pos + 3] == 'a')
            {
                var n = Math.Min(len, b.Length - pos - 8) / 2; var x = new float[n];
                for (var i = 0; i < n; i++) x[i] = BitConverter.ToInt16(b, pos + 8 + 2 * i) / 32768f;
                return x;
            }
            pos += 8 + len + (len & 1);
        }
        return Array.Empty<float>();
    }

    [Fact]
    public void Encoder_is_a_codeword()
    {
        var msg = Js8Codec.MessageBits("TESTTEST1234", 0)!;
        var cw = Js8Codec.Encode(msg);
        Assert.Equal(0, Js8Codec.Check(cw));
        var back = Js8Codec.Extract(cw);
        Assert.NotNull(back); Assert.Equal("TESTTEST1234", back!.Value.Frame); Assert.Equal(0, back.Value.Type);
    }

    [Fact]
    public void Js8cli_reads_our_encoder()
    {
        if (Js8CliPath() == null) return;
        var path = Path.Combine(Path.GetTempPath(), "js8_enc_test.wav");
        var frames = new[] { ("TESTTEST1234", 0), ("2Y-wUW3FOjFp", 3), ("HIDINGOUT+-a", 7) };
        foreach (var (frame, type) in frames)
        {
            WsprNativeTests.WriteWav(path, Synth(Js8Submode.A, new[] { (frame, type, 1000.0, 10.0, 0.5) }));
            var r = RunJs8Cli(path, 'A');
            _out.WriteLine($"{frame}/{type}: " + string.Join(" ; ", r.Select(d => $"{d.Frame} t{d.Type} {d.Snr} dB dt {d.Dt} f {d.Freq}")));
            Assert.Contains(r, d => d.Frame == frame && d.Type == type);
        }
    }

    /// <summary>The recordings of the JS8Call test set (research_notes/samples/js8, GPL-3, not committed) against what js8cli reads from them.</summary>
    [Fact]
    public void Test_set_against_js8cli()
    {
        var dir = RepoFile("research_notes", "samples", "js8", "A_1_4.wav"); if (dir == null) return;
        dir = Path.GetDirectoryName(dir)!;
        int common = 0, missing = 0, extra = 0; double cpu = 0;
        foreach (var wav in Directory.GetFiles(dir, "*.wav").OrderBy(f => f))
        {
            var name = Path.GetFileNameWithoutExtension(wav); var mode = Js8Submode.FromLetter(name[0]);
            var oracle = File.ReadAllLines(Path.Combine(dir, name + ".js8cli.txt")).Where(l => l.Contains('|')).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
            var expected = oracle.Select(f => f[6]).ToList();
            var sw = Stopwatch.StartNew(); var got = new Js8Decoder(mode).Decode(ReadWav(wav)); cpu += sw.Elapsed.TotalSeconds;
            var gotFrames = got.Select(g => g.Frame).ToList();
            var c = expected.Count(e => gotFrames.Contains(e)); var m = expected.Count - c; var x = gotFrames.Count(g => !expected.Contains(g));
            common += c; missing += m; extra += x;
            _out.WriteLine($"{name}: expected {expected.Count} common {c} missing {m} extra {x}  ({sw.Elapsed.TotalSeconds:0.0} s)");
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            foreach (var o in oracle) { var g = got.FirstOrDefault(d => d.Frame == o[6]); if (g != null) _out.WriteLine($"    {o[6]} snr oracle {o[0]} ours {g.SnrDb:0.0} | dt oracle {o[1]} ours {g.Dt:0.00} | f oracle {o[2]} ours {g.FrequencyHz:0.0}"); }
            foreach (var e in expected.Where(e => !gotFrames.Contains(e))) _out.WriteLine("    missing " + e);
            foreach (var g in got.Where(g => !expected.Contains(g.Frame))) _out.WriteLine($"    extra {g.Frame} t{g.Type} {g.SnrDb:0} dB f {g.FrequencyHz:0.0}  [{Js8Message.Unpack(g.Frame, g.Type)?.Trim()}]");
        }
        _out.WriteLine($"TOTAL common {common}  missing {missing}  extra {extra}  cpu {cpu:0.0} s");
    }

    [Fact]
    public void Trace_one_file()
    {
        var spec = Environment.GetEnvironmentVariable("JS8_TRACE"); if (string.IsNullOrEmpty(spec)) return;   // "A_1_4:790:820"
        var parts = spec.Split(':'); var wav = RepoFile("research_notes", "samples", "js8", parts[0] + ".wav"); if (wav == null) return;
        double lo = double.Parse(parts[1]), hi = double.Parse(parts[2]);
        var dec = new Js8Decoder(Js8Submode.FromLetter(parts[0][0])) { Trace = l => { if (l.StartsWith("timing") || !double.TryParse(l.Split(" ")[2], out var f) || (f >= lo && f <= hi)) _out.WriteLine(l); } };
        var r = dec.Decode(ReadWav(wav));
        foreach (var d in r.Where(d => d.FrequencyHz >= lo && d.FrequencyHz <= hi)) _out.WriteLine($"DECODED {d.Frame} f {d.FrequencyHz:0.0} dt {d.Dt:0.00} snr {d.SnrDb:0.0}");
    }

    [Fact]
    public void Analyse_known_signal()
    {
        var spec = Environment.GetEnvironmentVariable("JS8_ANALYSE"); if (string.IsNullOrEmpty(spec)) return;   // "A_1_4:SJWkJnSNwzqH:3:806.3:0.707:-0.13"
        var p = spec.Split(':'); var wav = RepoFile("research_notes", "samples", "js8", p[0] + ".wav"); if (wav == null) return;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var l in new Js8Decoder(Js8Submode.FromLetter(p[0][0])).Analyse(ReadWav(wav), p[1], int.Parse(p[2]), double.Parse(p[3], inv), double.Parse(p[4], inv), double.Parse(p[5], inv))) _out.WriteLine(l);
    }

    [Fact]
    public void Messages_text_against_js8cli()
    {
        var any = RepoFile("research_notes", "samples", "js8", "A_1_4.wav"); if (any == null) return;
        var dir = Path.GetDirectoryName(any)!; int ok = 0, bad = 0;
        foreach (var txt in Directory.GetFiles(dir, "*.js8cli.txt"))
            foreach (var l in File.ReadAllLines(txt).Where(l => l.Contains('|')))
            {
                var bar = l.IndexOf('|'); var f = l[..bar].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var want = l[(bar + 1)..].Trim(); var got = Js8Message.Unpack(f[6], int.Parse(f[4]))?.Trim();
                if (got == want) ok++; else { bad++; _out.WriteLine($"{Path.GetFileName(txt)} {f[6]} type {f[4]}: want [{want}] got [{got}]"); }
            }
        _out.WriteLine($"texts ok {ok} wrong {bad}");
        Assert.Equal(0, bad);
    }

    [Fact]
    public void Synthetic_sensitivity_and_snr()
    {
        if (Environment.GetEnvironmentVariable("JS8_HEAVY") != "1") return;
        var mode = Js8Submode.FromLetter((Environment.GetEnvironmentVariable("JS8_MODE") ?? "A")[0]);
        foreach (var snr in (Environment.GetEnvironmentVariable("JS8_SNRS") ?? "0,-10,-16,-18,-20,-22").Split(',').Select(double.Parse))
        {
            int ok = 0, n = int.Parse(Environment.GetEnvironmentVariable("JS8_N") ?? "6"); var est = new List<double>();
            for (var seed = 1; seed <= n; seed++)
            {
                var x = Synth(mode, new[] { ("TESTTEST1234", 0, 1000.0 + seed * 7.3, snr, mode.StartDelay + 0.1 * seed) }, seed);
                var r = new Js8Decoder(mode).Decode(x);
                var hit = r.FirstOrDefault(d => d.Frame == "TESTTEST1234"); if (hit != null) { ok++; est.Add(hit.SnrDb); }
            }
            _out.WriteLine($"mode {mode.Letter} true {snr,5} dB: decoded {ok}/{n}  estimated SNR mean {(est.Count > 0 ? est.Average() : double.NaN):0.0}");
        }
    }

    [Fact]
    public void Js8cli_reads_our_encoder_in_every_submode()
    {
        if (Js8CliPath() == null) return;
        var path = Path.Combine(Path.GetTempPath(), "js8_enc_modes.wav");
        foreach (var mode in new[] { Js8Submode.B, Js8Submode.C, Js8Submode.E, Js8Submode.I })
        {
            WsprNativeTests.WriteWav(path, Synth(mode, new[] { ("2Y-wUW3FOjFp", 3, 1000.0, 14.0, mode.StartDelay) }));
            var r = RunJs8Cli(path, mode.Letter);
            _out.WriteLine($"{mode.Letter}: " + string.Join(" ; ", r.Select(d => $"{d.Frame} t{d.Type} {d.Snr} dB dt {d.Dt} f {d.Freq}")));
            Assert.Contains(r, d => d.Frame == "2Y-wUW3FOjFp" && d.Type == 3);
        }
    }

    [Fact]
    public void Subtraction_reveals_a_weak_neighbour()
    {
        if (Environment.GetEnvironmentVariable("JS8_HEAVY") != "1") return;
        foreach (var gap in new[] { 12.5, 9.4, 6.25, 3.1 })
            foreach (var passes in new[] { 1, 3 })
            {
                int ok = 0, n = 5;
                for (var seed = 1; seed <= n; seed++)
                {
                    var x = Synth(Js8Submode.A, new[] { ("STRONGSIGNAL", 0, 1000.0, 10.0, 0.6), ("WEAKSIGNAL12", 0, 1000.0 + gap, -14.0, 0.8 + 0.05 * seed) }, seed);
                    var r = new Js8Decoder(Js8Submode.A) { Passes = passes }.Decode(x);
                    if (r.Any(d => d.Frame == "WEAKSIGNAL12")) ok++;
                }
                _out.WriteLine($"gap {gap} Hz, passes {passes}: weak signal decoded {ok}/{n}");
            }
    }

    [Fact]
    public void Subtraction_depth()
    {
        if (Environment.GetEnvironmentVariable("JS8_HEAVY") != "1") return;
        var mode = Js8Submode.A;
        var sig = Synth(mode, new[] { ("STRONGSIGNAL", 0, 1000.0, 10.0, 0.6) }, 1);
        var noise = Synth(mode, Array.Empty<(string, int, double, double, double)>(), 1);          // same noise (same seed), no signal
        var dec = new Js8Decoder(mode); var found = dec.Decode(sig);
        _out.WriteLine("decoded: " + string.Join(", ", found.Select(d => $"{d.Frame} f {d.FrequencyHz:0.00} dt {d.Dt:0.000} snr {d.SnrDb:0.0}")));
        if (found.Count == 0) return;
        var work = (float[])sig.Clone(); dec.Subtract(work, found[0]);
        double Pow(float[] a, float[] b) { double e = 0; for (var i = 0; i < a.Length; i++) { var d = a[i] - (b == null ? 0 : b[i]); e += d * d; } return e; }
        var before = Pow(sig, noise); var after = Pow(work, noise);                                   // energy of (signal) and of what is left of it
        _out.WriteLine($"signal energy {before:0.0}, left after subtraction {after:0.0}: cancellation {10 * Math.Log10(before / after):0.0} dB");
    }

    [Fact]
    public void Noise_only_gives_nothing()
    {
        if (Environment.GetEnvironmentVariable("JS8_HEAVY") != "1") return;
        var total = 0;
        foreach (var mode in new[] { Js8Submode.A, Js8Submode.B, Js8Submode.C, Js8Submode.E, Js8Submode.I })
            for (var seed = 1; seed <= 6; seed++)
            {
                var x = Synth(mode, Array.Empty<(string, int, double, double, double)>(), 100 + seed);
                var r = new Js8Decoder(mode).Decode(x); total += r.Count;
                foreach (var d in r) _out.WriteLine($"FALSE {mode.Letter} {d.Frame} t{d.Type} {d.SnrDb:0.0} dB");
            }
        _out.WriteLine($"noise-only periods: 30, false decodes {total}");
        Assert.Equal(0, total);
    }

    [Fact]
    public void Sensitivity_against_js8cli()
    {
        if (Environment.GetEnvironmentVariable("JS8_HEAVY") != "1" || Js8CliPath() == null) return;
        var path = Path.Combine(Path.GetTempPath(), "js8_sens.wav"); var mode = Js8Submode.A; var n = int.Parse(Environment.GetEnvironmentVariable("JS8_N") ?? "3");
        foreach (var snr in (Environment.GetEnvironmentVariable("JS8_SNRS") ?? "-16,-18,-20,-22").Split(',').Select(double.Parse))
        {
            int ours = 0, theirs = 0;
            for (var seed = 1; seed <= n; seed++)
            {
                var x = Synth(mode, new[] { ("TESTTEST1234", 0, 1000.0 + seed * 7.3, snr, mode.StartDelay + 0.1 * seed) }, seed);
                if (new Js8Decoder(mode).Decode(x).Any(d => d.Frame == "TESTTEST1234")) ours++;
                WsprNativeTests.WriteWav(path, x); if (RunJs8Cli(path, 'A').Any(d => d.Frame == "TESTTEST1234")) theirs++;
            }
            _out.WriteLine($"true {snr} dB: ours {ours}/{n}  js8cli {theirs}/{n}");
        }
    }
}
