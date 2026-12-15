using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Jt65;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class Jt65NativeTests
{
    private readonly ITestOutputHelper _out;
    public Jt65NativeTests(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void Reed_Solomon_corrects_errors_and_erasures()
    {
        var rnd = new Random(3);
        for (var trial = 0; trial < 300; trial++)
        {
            var msg = Enumerable.Range(0, 12).Select(_ => rnd.Next(64)).ToArray();
            var cw = Jt65Codec.RsEncode(msg);
            Assert.Equal(msg, cw.Skip(51).ToArray());
            var ne = rnd.Next(0, 52); var maxErr = (51 - ne) / 2; var nerr = rnd.Next(0, maxErr + 1);
            var pos = Enumerable.Range(0, 63).OrderBy(_ => rnd.Next()).ToArray();
            var rx = (int[])cw.Clone(); var era = pos.Take(ne).ToList();
            foreach (var p in era) rx[p] = rnd.Next(64);
            foreach (var p in pos.Skip(ne).Take(nerr)) rx[p] ^= 1 + rnd.Next(63);
            var dec = Jt65Codec.RsDecode(rx, era);
            Assert.NotNull(dec); Assert.Equal(cw, dec);
        }
    }

    [Fact]
    public void Reed_Solomon_refuses_too_many_errors()
    {
        var rnd = new Random(4); var wrong = 0;
        for (var trial = 0; trial < 200; trial++)
        {
            var msg = Enumerable.Range(0, 12).Select(_ => rnd.Next(64)).ToArray(); var cw = Jt65Codec.RsEncode(msg);
            var rx = (int[])cw.Clone();
            foreach (var p in Enumerable.Range(0, 63).OrderBy(_ => rnd.Next()).Take(40)) rx[p] ^= 1 + rnd.Next(63);
            var dec = Jt65Codec.RsDecode(rx); if (dec != null && !dec.SequenceEqual(cw)) wrong++;
        }
        _out.WriteLine($"40 errors: decoded to a different codeword {wrong}/200 times");
        Assert.True(wrong <= 1);
    }

    [Theory]
    [InlineData("K1ABC G4XYZ IO91")]
    [InlineData("CQ IU2PYG JN45")]
    [InlineData("IU2PYG K1ABC -15")]
    [InlineData("K1ABC IU2PYG R-07")]
    [InlineData("K1ABC IU2PYG RRR")]
    [InlineData("K1ABC IU2PYG 73")]
    [InlineData("CQ 123 IU2PYG JN45")]
    [InlineData("HELLO WORLD")]
    public void Message_roundtrip(string text)
    {
        var sym = Jt65Message.Pack(text);
        Assert.NotNull(sym);
        Assert.Equal(text, Jt65Message.Unpack(sym!));
    }

    internal static string? Jt9Path() => Js8NativeTests.RepoFile("tools", "wsjtx", "jt9.exe");

    /// <summary>jt9's lines for a wav: "hhmm snr dt freq mode message".</summary>
    internal static List<string> RunJt9(string wav, string options)
    {
        var exe = Jt9Path(); var res = new List<string>(); if (exe == null) return res;
        var tmp = System.IO.Path.GetTempPath().TrimEnd(System.IO.Path.DirectorySeparatorChar);
        var psi = new System.Diagnostics.ProcessStartInfo { FileName = exe, Arguments = $"{options} -a \"{tmp}\" -t \"{tmp}\" \"{wav}\"", WorkingDirectory = System.IO.Path.GetDirectoryName(exe)!, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var pr = System.Diagnostics.Process.Start(psi)!; var o = pr.StandardOutput.ReadToEnd(); pr.WaitForExit(180000);
        foreach (var l in o.Split((char)10)) { var t = l.Trim(); if (t.Length > 10 && !t.StartsWith("<")) res.Add(t); }
        return res;
    }

    /// <summary>A 60 s period at 12 kHz with JT65 signals (submode A: tone spacing 2.69 Hz, symbols of 4096/11025 s) and white noise; SNR in 2500 Hz.</summary>
    internal static float[] Synth((string Message, double FreqHz, double SnrDb, double StartSeconds)[] signals, int seed = 1, int sub = 0)
    {
        var n = 12000 * 60; var x = new float[n]; var rnd = new Random(seed); const double sigma = 0.1;
        for (var i = 0; i < n; i++) { double u1 = 1 - rnd.NextDouble(), u2 = rnd.NextDouble(); x[i] = (float)(sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2)); }
        var df = 11025.0 / 4096 * (1 << sub); var symSamples = 4096.0 / 11025 * 12000;                                  // the symbols are the same for A, B and C: only the tone spacing grows
        foreach (var sg in signals)
        {
            var tones = Jt65Codec.Tones(Jt65Message.Pack(sg.Message)!);
            var a = Math.Sqrt(2 * sigma * sigma * (2500.0 / 6000.0) * Math.Pow(10, sg.SnrDb / 10));
            double phase = 0; var start = sg.StartSeconds * 12000;
            for (var k = 0; k < Jt65Codec.Symbols; k++)
            {
                var i0 = (int)Math.Round(start + k * symSamples); var i1 = (int)Math.Round(start + (k + 1) * symSamples);
                for (var i = i0; i < i1; i++) { phase += 2 * Math.PI * (sg.FreqHz + tones[k] * df) / 12000; if (i >= 0 && i < n) x[i] += (float)(a * Math.Sin(phase)); }
            }
        }
        return x;
    }

    [Fact]
    public void Jt9_reads_our_encoder()
    {
        if (Jt9Path() == null) return;
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "000000_0001.wav");
        foreach (var msg in new[] { "K1ABC G4XYZ IO91", "CQ IU2PYG JN45", "IU2PYG K1ABC -15", "HELLO WORLD" })
        {
            WsprNativeTests.WriteWav(path, Synth(new[] { (msg, 1500.0, 0.0, 1.0) }));
            var r = RunJt9(path, "-6 -d 3");
            _out.WriteLine($"[{msg}] -> " + string.Join(" ; ", r));
            Assert.Contains(r, l => l.Contains(msg));
        }
    }

    [Fact]
    public void Decodes_synthetic_signals()
    {
        foreach (var snr in (Environment.GetEnvironmentVariable("JT65_SNRS") ?? "0,-15,-20,-23,-25,-27").Split(',').Select(double.Parse))
        {
            int ok = 0, n = int.Parse(Environment.GetEnvironmentVariable("JT65_N") ?? "4"); var est = new List<double>(); var zs = new List<double>();
            for (var seed = 1; seed <= n; seed++)
            {
                var x = Synth(new[] { ("K1ABC G4XYZ IO91", 1100.0 + seed * 13.7, snr, 1.0 + 0.1 * seed) }, seed);
                var r = new Jt65Decoder().Decode(x);
                var hit = r.FirstOrDefault(d => d.Text == "K1ABC G4XYZ IO91"); if (hit != null) { ok++; est.Add(hit.SnrDb); zs.Add(hit.SoftZ); }
            }
            _out.WriteLine($"true {snr,4} dB: decoded {ok}/{n}  SNR estimate {(est.Count > 0 ? est.Average() : double.NaN):0.0}  z {(zs.Count > 0 ? zs.Average() : double.NaN):0.0}");
        }
    }

    [Fact]
    public void Trace_one_synthetic()
    {
        var snr = Environment.GetEnvironmentVariable("JT65_TRACE"); if (string.IsNullOrEmpty(snr)) return;
        for (var seed = 1; seed <= 6; seed++)
        {
            var f0 = 1100.0 + seed * 13.7;
            var x = Synth(new[] { ("K1ABC G4XYZ IO91", f0, double.Parse(snr), 1.0 + 0.1 * seed) }, seed);
            var truth = Jt65Codec.RsEncode(Jt65Message.Pack("K1ABC G4XYZ IO91")!);
            var r = new Jt65Decoder { Truth = truth, Trace = l => { if (l.StartsWith("cand f") && Math.Abs(double.Parse(l.Split(' ')[2]) - f0) < 8 || l.StartsWith("   truth")) _out.WriteLine($"seed {seed}: " + l); } }.Decode(x);
            foreach (var d in r) _out.WriteLine($"seed {seed}: DECODED {d.Text} f {d.FrequencyHz:0.0} snr {d.SnrDb:0.0} z {d.SoftZ:0.0}");
        }
    }

    [Fact]
    public void Sensitivity_against_jt9()
    {
        if (Environment.GetEnvironmentVariable("JT65_HEAVY") != "1" || Jt9Path() == null) return;
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "000000_0001.wav"); var n = int.Parse(Environment.GetEnvironmentVariable("JT65_N") ?? "6");
        foreach (var snr in (Environment.GetEnvironmentVariable("JT65_SNRS") ?? "-22,-23,-24,-25,-26").Split(',').Select(double.Parse))
        {
            int ours = 0, theirs = 0;
            for (var seed = 1; seed <= n; seed++)
            {
                var x = Synth(new[] { ("K1ABC G4XYZ IO91", 1100.0 + seed * 13.7, snr, 1.0 + 0.1 * seed) }, seed);
                if (new Jt65Decoder().Decode(x).Any(d => d.Text == "K1ABC G4XYZ IO91")) ours++;
                WsprNativeTests.WriteWav(path, x); if (RunJt9(path, "-6 -d 3 -f " + (1100 + seed * 14)).Any(l => l.Contains("K1ABC G4XYZ IO91"))) theirs++;
            }
            _out.WriteLine($"true {snr} dB: ours {ours}/{n}  jt9 {theirs}/{n}");
        }
    }

    [Fact]
    public void Exact_alignment_versus_refined()
    {
        var snr = Environment.GetEnvironmentVariable("JT65_TRACE"); if (string.IsNullOrEmpty(snr)) return;
        var truth = Jt65Codec.RsEncode(Jt65Message.Pack("K1ABC G4XYZ IO91")!);
        for (var seed = 1; seed <= 6; seed++)
        {
            var f0 = 1100.0 + seed * 13.7; var t0 = 1.0 + 0.1 * seed;
            var x = Synth(new[] { ("K1ABC G4XYZ IO91", f0, double.Parse(snr), t0) }, seed);
            var dec = new Jt65Decoder();
            var (c, r) = dec.Analyse(x, f0, t0, truth);
            var (c2, _) = dec.Analyse(x, f0 + 0.3, t0, truth); var (c3, _) = dec.Analyse(x, f0, t0 + 0.004, truth); var (c4, _) = dec.Analyse(x, f0 + 0.1, t0 + 0.002, truth);
            _out.WriteLine($"seed {seed}: exact: {c}/63 correct (mean true-tone/mean ratio {r:0.0}); freq +0.3 Hz: {c2}; time +4 ms: {c3}; +0.1 Hz +2 ms: {c4}");
        }
    }

    [Fact]
    public void Correct_decisions_versus_time_offset()
    {
        var snr = Environment.GetEnvironmentVariable("JT65_TRACE"); if (string.IsNullOrEmpty(snr)) return;
        var truth = Jt65Codec.RsEncode(Jt65Message.Pack("K1ABC G4XYZ IO91")!); var dec = new Jt65Decoder();
        foreach (var seed in new[] { 2, 5 })
        {
            var f0 = 1100.0 + seed * 13.7; var t0 = 1.0 + 0.1 * seed;
            var x = Synth(new[] { ("K1ABC G4XYZ IO91", f0, double.Parse(snr), t0) }, seed);
            var line = $"seed {seed}: ";
            foreach (var off in new[] { -0.12, -0.08, -0.06, -0.04, -0.02, 0, 0.02, 0.04, 0.06, 0.08, 0.12 }) line += $"{off * 1000:+0;-0}ms:{dec.Analyse(x, f0, t0 + off, truth).Correct} ";
            _out.WriteLine(line);
        }
    }

    [Fact]
    public void Truth_distances_exact_versus_found()
    {
        var snr = Environment.GetEnvironmentVariable("JT65_TRACE"); if (string.IsNullOrEmpty(snr)) return;
        var truth = Jt65Codec.RsEncode(Jt65Message.Pack("K1ABC G4XYZ IO91")!); var dec = new Jt65Decoder();
        for (var seed = 1; seed <= 6; seed++)
        {
            var f0 = 1100.0 + seed * 13.7; var t0 = 1.0 + 0.1 * seed;
            var x = Synth(new[] { ("K1ABC G4XYZ IO91", f0, double.Parse(snr), t0) }, seed);
            var (h, sft) = dec.Distances(x, f0, t0, truth);
            _out.WriteLine($"seed {seed}: exact alignment: nhard {h}, nsoft {sft}, ntotal {h + sft}");
        }
    }

    [Fact]
    public void Decode_at_exact_alignment()
    {
        var snr = Environment.GetEnvironmentVariable("JT65_TRACE"); if (string.IsNullOrEmpty(snr)) return;
        for (var seed = 1; seed <= 6; seed++)
        {
            var f0 = 1100.0 + seed * 13.7; var t0 = 1.0 + 0.1 * seed;
            var x = Synth(new[] { ("K1ABC G4XYZ IO91", f0, double.Parse(snr), t0) }, seed);
            var line = "";
            var truth2 = Jt65Codec.RsEncode(Jt65Message.Pack("K1ABC G4XYZ IO91")!); var found = 0;
            var r = new Jt65Decoder { Truth = truth2, Trace = l => { if (l.StartsWith("cand f")) line = l; if (l.StartsWith("   truth found")) { found++; if (found <= 2) _out.WriteLine($"seed {seed}: " + l); } } }.DecodeAt(x, f0, t0);
            _out.WriteLine($"seed {seed}: exact alignment -> {(r?.Text ?? "nothing")} | {line}");
        }
    }

    [Fact]
    public void Jt9_per_seed()
    {
        var snr = Environment.GetEnvironmentVariable("JT65_TRACE"); if (string.IsNullOrEmpty(snr) || Jt9Path() == null) return;
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "000000_0001.wav");
        for (var seed = 1; seed <= 6; seed++)
        {
            var x = Synth(new[] { ("K1ABC G4XYZ IO91", 1100.0 + seed * 13.7, double.Parse(snr), 1.0 + 0.1 * seed) }, seed); WsprNativeTests.WriteWav(path, x);
            var line = $"seed {seed}:";
            foreach (var d in new[] { 1, 2, 3 }) line += $" d{d}:" + (RunJt9(path, $"-6 -d {d} -f {1100 + seed * 14}").Any(l => l.Contains("K1ABC G4XYZ IO91")) ? "yes" : "no ");
            _out.WriteLine(line);
        }
    }

    [Fact]
    public void Refinement_accuracy()
    {
        var snr = Environment.GetEnvironmentVariable("JT65_TRACE"); if (string.IsNullOrEmpty(snr)) return;
        var n = int.Parse(Environment.GetEnvironmentVariable("JT65_N") ?? "8"); double sdt = 0, sdf = 0; var dec = new Jt65Decoder();
        for (var seed = 1; seed <= n; seed++)
        {
            var f0 = 1100.0 + seed * 13.7; var t0 = 1.0 + 0.1 * seed;
            var x = Synth(new[] { ("K1ABC G4XYZ IO91", f0, double.Parse(snr), t0) }, seed);
            var (f, t) = dec.RefineFrom(x, f0 + 0.3 * (seed % 2 == 0 ? 1 : -1), t0 + 0.05 * (seed % 3 - 1));
            sdt += (t - t0) * (t - t0); sdf += (f - f0) * (f - f0);
            _out.WriteLine($"seed {seed}: time error {(t - t0) * 1000:+0.0;-0.0} ms, frequency error {f - f0:+0.00;-0.00} Hz");
        }
        _out.WriteLine($"rms time error {Math.Sqrt(sdt / n) * 1000:0.0} ms, rms frequency error {Math.Sqrt(sdf / n):0.00} Hz (objective {Environment.GetEnvironmentVariable("JT65_OBJ") ?? "0"})");
    }

    [Fact]
    public void Real_JT65B_recordings()
    {
        var any = Js8NativeTests.RepoFile("research_notes", "samples", "jt65", "000000_0004.wav"); if (any == null) return;
        var dir = System.IO.Path.GetDirectoryName(any)!;
        foreach (var wav in System.IO.Directory.GetFiles(dir, "0*.wav").OrderBy(f => f))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = new Jt65Decoder(1).Decode(Js8NativeTests.ReadWav(wav));
            _out.WriteLine($"{System.IO.Path.GetFileName(wav)}: {sw.Elapsed.TotalSeconds:0.0} s: " + string.Join(" ; ", r.Select(d => $"{d.Text} f {d.FrequencyHz:0} dt {d.Dt:0.0} snr {d.SnrDb:0}")));
        }
    }

    [Fact]
    public void Trace_real_file()
    {
        var spec = Environment.GetEnvironmentVariable("JT65_FILE"); if (string.IsNullOrEmpty(spec)) return;     // "000000_0004:1"
        var p = spec.Split(':'); var wav = Js8NativeTests.RepoFile("research_notes", "samples", "jt65", p[0] + ".wav"); if (wav == null) return;
        var r = new Jt65Decoder(int.Parse(p[1])) { Trace = l => _out.WriteLine(l) }.Decode(Js8NativeTests.ReadWav(wav));
        foreach (var d in r) _out.WriteLine($"DECODED {d.Text} f {d.FrequencyHz:0.0} dt {d.Dt:0.00} snr {d.SnrDb:0.0}");
    }

    [Fact]
    public void Submodes_B_and_C_against_jt9()
    {
        if (Environment.GetEnvironmentVariable("JT65_HEAVY") != "1" || Jt9Path() == null) return;
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "000000_0001.wav");
        foreach (var (sub, letter) in new[] { (1, "B"), (2, "C") })
            foreach (var snr in new[] { -10.0, -20.0, -23.0 })
            {
                var x = Synth(new[] { ("K1ABC G4XYZ IO91", 1300.0, snr, 1.5) }, 3, sub); WsprNativeTests.WriteWav(path, x);
                var ours = new Jt65Decoder(sub).Decode(x).Any(d => d.Text == "K1ABC G4XYZ IO91");
                var theirs = RunJt9(path, $"-6 -b {letter} -d 3 -f 1300").Any(l => l.Contains("K1ABC G4XYZ IO91"));
                _out.WriteLine($"JT65{letter} true {snr} dB: ours {(ours ? "yes" : "no")}, jt9 {(theirs ? "yes" : "no")}");
            }
    }

    [Fact]
    public void Real_file_truth_distances()
    {
        var wav = Js8NativeTests.RepoFile("research_notes", "samples", "jt65", "000000_0004.wav"); if (wav == null || Environment.GetEnvironmentVariable("JT65_FILE") == null) return;
        var truth = Jt65Codec.RsEncode(Jt65Message.Pack("K1ABC G4XYZ IO91")!); var x = Js8NativeTests.ReadWav(wav); var dec = new Jt65Decoder(1);
        foreach (var df in new[] { -2.0, -1.0, 0.0, 1.0, 2.0 })
            foreach (var dt in new[] { -0.02, 0.0, 0.02 })
                foreach (var sm in new[] { 0, 1, 2 })
                {
                    var (h, s) = dec.Distances(x, 1700.0 + df, 3.50 + dt, truth, sm);
                    _out.WriteLine($"df {df:+0.0;-0.0} dt {dt * 1000:+0;-0} ms smooth {sm}: nhard {h} nsoft {s} ntotal {h + s}");
                }
    }

    [Fact]
    public void Noise_only_gives_nothing()
    {
        if (Environment.GetEnvironmentVariable("JT65_HEAVY") != "1") return;
        var total = 0; var n = int.Parse(Environment.GetEnvironmentVariable("JT65_N") ?? "20"); var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var seed = 1; seed <= n; seed++)
            foreach (var d in new Jt65Decoder().Decode(Synth(Array.Empty<(string, double, double, double)>(), 200 + seed))) { total++; _out.WriteLine($"FALSE {d.Text} f {d.FrequencyHz:0} snr {d.SnrDb:0.0}"); }
        _out.WriteLine($"noise-only periods: {n}, false decodes {total}, {sw.Elapsed.TotalSeconds / n:0.0} s per period");
    }

    [Fact]
    public void Real_file_drift()
    {
        var wav = Js8NativeTests.RepoFile("research_notes", "samples", "jt65", "000000_0004.wav"); if (wav == null || Environment.GetEnvironmentVariable("JT65_FILE") == null) return;
        var truth = Jt65Codec.RsEncode(Jt65Message.Pack("K1ABC G4XYZ IO91")!);
        foreach (var l in new Jt65Decoder(1).DriftProfile(Js8NativeTests.ReadWav(wav), 1700.0, 3.50, truth)) _out.WriteLine(l);
    }
}
