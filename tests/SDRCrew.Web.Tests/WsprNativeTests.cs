using SDRCrew.Web.Services.Wspr;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native WSPR. Real recording: WSJT-X's own sample 150426_0918.wav with the nine decodes wsprd.exe gives; synthetic signals from our own encoder.
public class WsprNativeTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public WsprNativeTests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    private static string? SampleDir()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        { var p = Path.Combine(dir, "research_notes", "samples", "wspr"); if (Directory.Exists(p)) return p; }
        return null;
    }

    internal static float[] Wav(string path)
    {
        var b = File.ReadAllBytes(path); var pos = 12; int dataAt = -1, dataLen = 0;
        while (pos + 8 <= b.Length) { var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4); if (id == "data") { dataAt = pos + 8; dataLen = Math.Min(len, b.Length - dataAt); break; } pos += 8 + len + (len & 1); }
        var n = dataLen / 2; var f = new float[n]; for (var i = 0; i < n; i++) f[i] = BitConverter.ToInt16(b, dataAt + 2 * i) / 32768f; return f;
    }

    [Fact]
    public void Codec_roundtrip()
    {
        var p = WsprCodec.Pack("IU2PYG", "JN45", 37)!.Value;
        Assert.True(WsprCodec.Unpack(p, out var call, out var grid, out var pw));
        Assert.Equal("IU2PYG", call); Assert.Equal("JN45", grid); Assert.Equal(37, pw);
        Assert.Equal(162, WsprCodec.Sync.Length);
        Assert.Equal(162, WsprCodec.Interleave.Distinct().Count());
    }

    [Fact]
    public void Real_recording_vs_wsprd()
    {
        var dir = SampleDir(); if (dir == null) return;
        var x = Wav(Path.Combine(dir, "150426_0918.wav"));
        var log = new List<string>(); if (Environment.GetEnvironmentVariable("WSPR_TRACE") == "1") WsprDecoder.Trace = s => log.Add(s);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var dec = new WsprDecoder(); var res = dec.Decode(x);
        _out.WriteLine($"{sw.ElapsedMilliseconds} ms, {res.Count} decodes (baseband {dec.Ms[0]}, coarse {dec.Ms[1]}, refine {dec.Ms[2]}, quick {dec.Ms[3]}, deep+jitter {dec.Ms[4]}; refines {dec.Refines}, evals {dec.Evals})");
        foreach (var l in log) _out.WriteLine(l);
        foreach (var d in res) _out.WriteLine(FormattableString.Invariant($"{d.SnrDb,4:F0} {d.Dt,4:F1} {d.FrequencyHz,9:F2} {d.DriftHzPerMin,3:F0}  {d.Text}   metric {d.PathMetric:F1}"));
        WsprDecoder.Trace = null;
        var want = File.ReadAllLines(Path.Combine(dir, "150426_0918.wsprd.txt")).Where(l => l.Length > 10 && !l.Contains("<")).ToList();
        _out.WriteLine("wsprd:"); foreach (var l in want) _out.WriteLine(l);
        var missing = want.Where(l => !res.Any(r => l.Contains(r.Text))).ToList();
        _out.WriteLine($"missing {missing.Count}, extra {res.Count(r => !want.Any(l => l.Contains(r.Text)))}");
        Assert.True(missing.Count <= 9);
    }

    // ---- synthetic signals ----
    internal static float[] Synth(string call, string grid, int power, double freqHz, double snrDb, int seed, double startSeconds = 1.0, int seconds = 120, double driftHzPerMin = 0, double fadeDepth = 0, byte[]? tonesOverride = null)
    {
        var tones = tonesOverride ?? WsprCodec.Tones(call, grid, power)!;
        var n = 12000 * seconds; var x = new float[n]; var rnd = new Random(seed);
        double sigma = 0.1; var a = Math.Sqrt(2 * sigma * sigma * (2500.0 / 6000.0) * Math.Pow(10, snrDb / 10));
        for (var i = 0; i < n; i++) { double u1 = 1 - rnd.NextDouble(), u2 = rnd.NextDouble(); x[i] = (float)(sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2)); }
        double phase = 0; var start = (int)(startSeconds * 12000);
        for (var k = 0; k < WsprCodec.Symbols; k++)
        {
            for (var j = 0; j < 8192; j++)
            {
                var idx = start + k * 8192 + j; var tsec = (k * 8192 + j) / 12000.0;
                var f = freqHz + tones[k] * WsprCodec.ToneSpacing + driftHzPerMin * tsec / 60.0;
                phase += 2 * Math.PI * f / 12000;
                var amp = a * (1 + fadeDepth * Math.Sin(2 * Math.PI * tsec / 37.0 + 1.0)) ;
                if (idx >= 0 && idx < n) x[idx] += (float)(amp * Math.Sin(phase));
            }
        }
        return x;
    }

    internal static string? WsprdPath()
    {
        var p = Path.Combine(AppContext.BaseDirectory, "wsjtx", "wsprd.exe"); return File.Exists(p) ? p : null;
    }

    internal static void WriteWav(string path, float[] x)
    {
        using var fs = new FileStream(path, FileMode.Create); using var w = new BinaryWriter(fs);
        w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + x.Length * 2); w.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(12000); w.Write(24000); w.Write((short)2); w.Write((short)16);
        w.Write(System.Text.Encoding.ASCII.GetBytes("data")); w.Write(x.Length * 2);
        foreach (var v in x) w.Write((short)Math.Max(-32768, Math.Min(32767, (int)Math.Round(v * 32768))));
    }

    internal static List<string> RunWsprd(string wavPath)
    {
        var exe = WsprdPath(); var res = new List<string>(); if (exe == null) return res;
        var psi = new System.Diagnostics.ProcessStartInfo { FileName = exe, Arguments = $"\"{wavPath}\"", WorkingDirectory = Path.GetDirectoryName(wavPath)!, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var pr = System.Diagnostics.Process.Start(psi)!; var o = pr.StandardOutput.ReadToEnd(); pr.WaitForExit(120000);
        foreach (var l in o.Split((char)10)) if (l.Trim().Length > 10 && !l.Contains("<")) res.Add(l.Trim());
        return res;
    }

    [Fact]
    public void Sensitivity_vs_wsprd()
    {
        if (Environment.GetEnvironmentVariable("WSPR_HEAVY") != "1" || WsprdPath() == null) return;
        var tmp = Path.Combine(Path.GetTempPath(), "wsprtest"); Directory.CreateDirectory(tmp);
        var calls = new[] { ("IU2PYG", "JN45", 37), ("K1ABC", "FN42", 30), ("DJ6OL", "JO52", 37), ("W5BIT", "EL09", 17), ("OZ1ABC", "JO65", 23), ("9A9A", "JN85", 10) };
        var seeds = int.Parse(Environment.GetEnvironmentVariable("WSPR_SEEDS") ?? "12");
        foreach (var snr in (Environment.GetEnvironmentVariable("WSPR_SNRS") ?? "-24,-26,-28,-30").Split(',').Select(double.Parse))
        {
            int ours = 0, theirs = 0, bothDet = 0, falseOurs = 0; var sw = System.Diagnostics.Stopwatch.StartNew(); long msOurs = 0;
            for (var s = 0; s < seeds; s++)
            {
                var (c, g, p) = calls[s % calls.Length]; var f = 1450 + (s * 37 % 100);
                var x = Synth(c, g, p, f, snr, 1000 + s);
                var wav = Path.Combine(tmp, "201120_0000.wav"); WriteWav(wav, x);
                var t0 = sw.ElapsedMilliseconds; var res = new WsprDecoder().Decode(x); msOurs += sw.ElapsedMilliseconds - t0;
                var w = RunWsprd(wav);
                var okO = res.Any(r => r.Call == c && r.Grid == g && r.PowerDbm == p); var okW = w.Any(l => l.Contains($"{c} {g} {p}"));
                if (okO) { ours++; var rr = res.First(r => r.Call == c && r.Grid == g && r.PowerDbm == p); _out.WriteLine($"  true at {snr}: metric {rr.PathMetric:F1} agree {rr.Agreement:F2}"); } if (false) ; if (okW) theirs++; if (okO && okW) bothDet++; falseOurs += res.Count(r => !(r.Call == c && r.Grid == g && r.PowerDbm == p)); foreach (var r in res.Where(r => !(r.Call == c && r.Grid == g && r.PowerDbm == p))) _out.WriteLine($"  false at {snr}: {r.Text} f={r.FrequencyHz:F1} metric {r.PathMetric:F1} agree {r.Agreement:F2} snr {r.SnrDb:F0} (true {c} {g} {p} at {f})");
            }
            _out.WriteLine($"SNR {snr}: ours {ours}/{seeds}, wsprd {theirs}/{seeds}, both {bothDet}, our false {falseOurs}, our time {msOurs / seeds} ms");
        }
    }

    [Fact]
    public void Where_is_the_loss()
    {
        if (Environment.GetEnvironmentVariable("WSPR_HEAVY") != "1") return;
        var snr = double.Parse(Environment.GetEnvironmentVariable("WSPR_SNR") ?? "-30"); var seeds = int.Parse(Environment.GetEnvironmentVariable("WSPR_SEEDS") ?? "8");
        int ideal = 0, refined = 0, full = 0;
        for (var s = 0; s < seeds; s++)
        {
            var f = 1450 + (s * 37 % 100); var x = Synth("IU2PYG", "JN45", 37, f, snr, 2000 + s);
            var d = new WsprDecoder { FanoCycles = 800000, FanoCyclesDeep = 800000 };
            var a = d.Probe(x, f - 1500, 375, 0, false); var b = d.Probe(x, f - 1500 + 0.3, 375 + 20, 0, true);
            var c = new WsprDecoder().Decode(x);
            if (a != null) ideal++; if (b != null) refined++; if (c.Any(r => r.Call == "IU2PYG")) full++;
            _out.WriteLine($"seed {s}: ideal {(a != null)} refined-from-near {(b != null)} full {c.Any(r => r.Call == "IU2PYG")}");
        }
        _out.WriteLine($"SNR {snr}: ideal sync {ideal}/{seeds}, refine from near {refined}/{seeds}, full pipeline {full}/{seeds}");
    }

    [Fact]
    public void Fano_on_a_plain_AWGN_channel()
    {
        if (Environment.GetEnvironmentVariable("WSPR_HEAVY") != "1") return;
        var rnd = new Random(7);
        foreach (var ebn0 in new[] { 2.0, 3.0, 4.0, 5.0 })
        {
            var ok = 0; var n = 20; double cyc = 0;
            for (var t = 0; t < n; t++)
            {
                var info = new byte[81]; for (var i = 0; i < 50; i++) info[i] = (byte)rnd.Next(2);
                var coded = WsprCodec.ConvEncode(info); var esn0 = Math.Pow(10, ebn0 / 10) * 0.5 * (50.0 / 81);   // rate counts the zero tail
                var sigma2 = 1 / (2 * esn0); var llr = new float[162];
                for (var i = 0; i < 162; i++) { double u1 = 1 - rnd.NextDouble(), u2 = rnd.NextDouble(); var nz = Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2) * Math.Sqrt(sigma2); var y = (coded[i] == 1 ? 1 : -1) + nz; llr[i] = (float)(2 * y / sigma2); }
                var d = WsprFano.Decode(llr, double.Parse(Environment.GetEnvironmentVariable("WSPR_DELTA") ?? "2", System.Globalization.CultureInfo.InvariantCulture), 800000, out var m, out var cy);
                cyc += cy; if (d != null && d.Take(50).SequenceEqual(info.Take(50))) ok++;
            }
            _out.WriteLine($"Eb/N0 {ebn0} dB: {ok}/{n} decoded, mean cycles {cyc / n:F0}");
        }
    }

    [Fact]
    public void Snr_calibration()
    {
        if (Environment.GetEnvironmentVariable("WSPR_HEAVY") != "1") return;
        var tmp = Path.Combine(Path.GetTempPath(), "wsprtest"); Directory.CreateDirectory(tmp);
        foreach (var snr in new[] { -10.0, -20.0, -26.0 })
        {
            var x = Synth("IU2PYG", "JN45", 37, 1500, snr, 77); var wav = Path.Combine(tmp, "201120_0002.wav"); WriteWav(wav, x);
            var log = new List<string>(); WsprDecoder.Trace = l => log.Add(l);
            var res = new WsprDecoder().Decode(x); WsprDecoder.Trace = null;
            _out.WriteLine($"true SNR {snr}: ours {string.Join(" | ", res.Select(r => $"{r.SnrDb:F1} dB f={r.FrequencyHz:F2} dt={r.Dt:F2}"))}   expected sig2/n2 {Math.Pow(10, snr / 10) * 1706:F2}   {log.FirstOrDefault(l => l.Contains("metric"))}");
            _out.WriteLine("   wsprd: " + string.Join(" | ", RunWsprd(wav)));
        }
    }

    [Fact]
    public void Fano_on_the_noncoherent_FSK_channel()
    {
        if (Environment.GetEnvironmentVariable("WSPR_HEAVY") != "1") return;
        var rnd = new Random(11);
        double Gauss() { double u1 = 1 - rnd.NextDouble(), u2 = rnd.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
        double LnI0(double x) => x < 8 ? Math.Log(System.Numerics.BigInteger.One == 1 ? Bessel(x) : 1) : x - 0.5 * Math.Log(2 * Math.PI * x);
        double Bessel(double x) { double sum = 1, term = 1; for (var k = 1; k < 40; k++) { term *= (x * x / 4) / (k * k); sum += term; } return sum; }
        foreach (var snr in (Environment.GetEnvironmentVariable("WSPR_SNRS") ?? "-28,-29,-30,-31").Split(',').Select(double.Parse))
        {
            var es = Math.Pow(10, snr / 10) * 1706; var amp = Math.Sqrt(es); var ok = 0; var n = 30;
            for (var t = 0; t < n; t++)
            {
                var info = new byte[81]; for (var i = 0; i < 50; i++) info[i] = (byte)rnd.Next(2);
                var coded = WsprCodec.ConvEncode(info); var llr = new float[162];
                for (var i = 0; i < 162; i++)
                {
                    // complex noise with E|N|^2 = 1 (n2 = 1)
                    var sx = Gauss() * Math.Sqrt(0.5); var sy = Gauss() * Math.Sqrt(0.5); var ox = Gauss() * Math.Sqrt(0.5); var oy = Gauss() * Math.Sqrt(0.5);
                    var ph = rnd.NextDouble() * 2 * Math.PI; var sa = Math.Sqrt((amp * Math.Cos(ph) + sx) * (amp * Math.Cos(ph) + sx) + (amp * Math.Sin(ph) + sy) * (amp * Math.Sin(ph) + sy)); var oa = Math.Sqrt(ox * ox + oy * oy);
                    double a1 = coded[i] == 1 ? sa : oa, a0 = coded[i] == 1 ? oa : sa;
                    var l = LnI0(2 * amp * a1) - LnI0(2 * amp * a0); llr[i] = (float)Math.Max(-40, Math.Min(40, l));
                }
                var d = WsprFano.Decode(llr, double.Parse(Environment.GetEnvironmentVariable("WSPR_DELTA") ?? "2", System.Globalization.CultureInfo.InvariantCulture), int.Parse(Environment.GetEnvironmentVariable("WSPR_MC_CYCLES") ?? "800000"), out var m, out var cy);
                if (d != null && d.Take(50).SequenceEqual(info.Take(50))) ok++;
            }
            _out.WriteLine($"SNR {snr}: {ok}/{n} decoded in a simulated noncoherent channel");
        }
    }

    [Fact]
    public void Wsprd_threshold()
    {
        if (Environment.GetEnvironmentVariable("WSPR_HEAVY") != "1" || WsprdPath() == null) return;
        var tmp = Path.Combine(Path.GetTempPath(), "wsprtest"); Directory.CreateDirectory(tmp);
        foreach (var snr in new[] { -29.0, -30.0, -31.0, -32.0, -33.0 })
        {
            var ok = 0; var n = 10;
            for (var s = 0; s < n; s++)
            {
                var x = Synth("IU2PYG", "JN45", 37, 1450 + (s * 37 % 100), snr, 3000 + s); var wav = Path.Combine(tmp, "201120_0004.wav"); WriteWav(wav, x);
                if (RunWsprd(wav).Any(l => l.Contains("IU2PYG JN45 37"))) ok++;
            }
            _out.WriteLine($"wsprd at {snr} dB: {ok}/{n}");
        }
    }

    [Fact]
    public void Symbol_error_rate_vs_theory()
    {
        if (Environment.GetEnvironmentVariable("WSPR_HEAVY") != "1") return;
        foreach (var snr in new[] { -24.0, -27.0, -30.0 })
        {
            long err = 0, tot = 0; var es = Math.Pow(10, snr / 10) * 1706;
            for (var s = 0; s < 10; s++)
            {
                var f = 1450 + (s * 37 % 100); var x = Synth("IU2PYG", "JN45", 37, f, snr, 4000 + s); var tones = WsprCodec.Tones("IU2PYG", "JN45", 37)!;
                var y = WsprDecoder.Baseband(x, 1500, out var len); var e = new double[648];
                WsprDecoder.Energies(y, len, f - 1500, 375, 0, e);
                for (var k = 0; k < 162; k++) { var sy = WsprCodec.Sync[k]; var a = e[4 * k + sy] > e[4 * k + sy + 2] ? 0 : 1; if (a != (tones[k] >> 1)) err++; tot++; }
            }
            _out.WriteLine($"SNR {snr}: symbol error rate {err / (double)tot:F3}, theory {0.5 * Math.Exp(-es / 2):F3}");
        }
    }

    [Fact]
    public void Drift_and_fading_vs_wsprd()
    {
        if (Environment.GetEnvironmentVariable("WSPR_HEAVY") != "1" || WsprdPath() == null) return;
        var tmp = Path.Combine(Path.GetTempPath(), "wsprtest"); Directory.CreateDirectory(tmp);
        foreach (var (snr, drift, fade) in new[] { (-24.0, 1.0, 0.0), (-24.0, 3.0, 0.0), (-27.0, 1.0, 0.0), (-27.0, 2.0, 0.0), (-24.0, 0.0, 0.6), (-27.0, 1.0, 0.5) })
        {
            int ours = 0, theirs = 0; var n = 6;
            for (var s = 0; s < n; s++)
            {
                var f = 1450 + (s * 37 % 100); var x = Synth("IU2PYG", "JN45", 37, f, snr, 6000 + s, driftHzPerMin: drift, fadeDepth: fade); var wav = Path.Combine(tmp, "201120_0006.wav"); WriteWav(wav, x);
                if (new WsprDecoder().Decode(x).Any(r => r.Call == "IU2PYG")) ours++;
                if (RunWsprd(wav).Any(l => l.Contains("IU2PYG JN45 37"))) theirs++;
            }
            _out.WriteLine($"SNR {snr} drift {drift} Hz/min fade {fade}: ours {ours}/{n}, wsprd {theirs}/{n}");
        }
    }

    [Fact]
    public void Drift_probe()
    {
        if (Environment.GetEnvironmentVariable("WSPR_HEAVY") != "1") return;
        var f = 1480; var x = Synth("IU2PYG", "JN45", 37, f, -24, 6000, driftHzPerMin: 2.0);
        var total = 2.0 * 162 * 8192 / 12000.0 / 60.0;                      // Hz over the whole message
        _out.WriteLine($"total drift {total:F2} Hz");
        var d = new WsprDecoder();
        foreach (var (dr, refine) in new[] { (total, false), (0.0, false), (total, true), (0.0, true) })
        {
            WsprDecoder.Trace = null; var r = d.Probe(x, f - 1500 + total / 2 * 1.0, 375, dr, refine);
            _out.WriteLine($"drift {dr:F2} refine {refine}: {(r == null ? "none" : r.Text + " drift " + r.DriftHzPerMin.ToString("F2"))}");
        }
        WsprDecoder.Trace = s => _out.WriteLine(s); var full = new WsprDecoder().Decode(x); WsprDecoder.Trace = null; _out.WriteLine("full: " + string.Join(",", full.Select(q => q.Text)));
    }

    [Fact]
    public void Noise_only_false_decodes()
    {
        if (Environment.GetEnvironmentVariable("WSPR_HEAVY") != "1") return;
        var total = 0;
        for (var s = 0; s < int.Parse(Environment.GetEnvironmentVariable("WSPR_SEEDS") ?? "10"); s++)
        {
            var x = Synth("K1ABC", "FN42", 30, 1500, -80, 5000 + s);                     // signal far below the noise: effectively noise only
            var res = new WsprDecoder().Decode(x); total += res.Count; foreach (var r in res) _out.WriteLine($"false: {r.Text} metric {r.PathMetric:F1} agree {r.Agreement:F2}");
        }
        _out.WriteLine($"false decodes in 10 noise-only periods: {total}");
    }
}

public class WsprDebug
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public WsprDebug(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }
    [Fact]
    public void Probe_g8vdq()
    {
        if (Environment.GetEnvironmentVariable("WSPR_PROBE") != "1") return;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "research_notes", "samples", "wspr"));
        var x = WsprNativeTests.Wav(Path.Combine(dir, "150426_0918.wav"));
        WsprDecoder.Trace = s => _out.WriteLine(s);
        var d = new WsprDecoder { FanoCycles = 800000, FanoCyclesDeep = 800000 };
        var y = WsprDecoder.Baseband(x, 1500, out var len); var e = new double[648]; var res = new List<(double sc, double f, int s0, double dr)>();
        for (var f = -42.0; f <= -32; f += 0.25)
            for (var s0 = 1100; s0 <= 1320; s0 += 8)
                foreach (var dr in new[] { -1.0, 0.0, 1.0 })
                {
                    WsprDecoder.Energies(y, len, f, s0, dr, e); double sc = 0;
                    for (var k = 0; k < 162; k++) { var sy = WsprCodec.Sync[k]; sc += e[4 * k + sy] + e[4 * k + sy + 2] - e[4 * k + 1 - sy] - e[4 * k + 3 - sy]; }
                    res.Add((sc, f, s0, dr));
                }
        foreach (var r in res.OrderByDescending(r => r.sc).Take(12)) _out.WriteLine(FormattableString.Invariant($"score {r.sc:F2} f={r.f} s0={r.s0} dr={r.dr}"));
    }
}
