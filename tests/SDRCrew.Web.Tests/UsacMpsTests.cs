using SDRCrew.Web.Services.Aac.Usac;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class UsacMpsTests
{
    private readonly ITestOutputHelper _out;
    public UsacMpsTests(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void Hybrid_filterbank_reconstructs_the_qmf_bands()
    {
        var cfg = new SDRCrew.Web.Services.Drm.DrmXheaacConfig { Stereo = true, StereoConfigIndex = 1, BsFreqRes = 4, CoreSbrFrameLengthIndex = 4 };
        var m = new UsacMps212(cfg, 64, 16, 6); var e = m.HybridRoundTrip(4, 1); Assert.All(e, v => Assert.True(v < 1e-3));
        _out.WriteLine("round trip error per QMF band: " + string.Join(" ", e.Select(v => v.ToString("0.000"))));
    }

    private static string? Dir()
    {
        foreach (var d0 in new[] { @"F:\Source\SdrHub\research_notes\xheaac" }) if (Directory.Exists(d0)) return d0;
        return null;
    }

    private static short[] ReadWav(string path) { var b = File.ReadAllBytes(path); var s = new short[(b.Length - 44) / 2]; Buffer.BlockCopy(b, 44, s, 0, s.Length * 2); return s; }

    /// <summary>Decodes the xHE-AAC stereo (MPS212) recording of FM Gold and compares it with the output of libxaac, channel by channel, with a lag search.</summary>
    [Fact]
    public void Fmgold_stereo_compared_with_libxaac()
    {
        var d = Dir(); if (d == null || !File.Exists(Path.Combine(d, "fmgold_full.raw")) || !File.Exists(Path.Combine(d, "fmgold_ref.wav"))) return;
        var st = UsacSbrTestData.Load(Path.Combine(d, "fmgold_full.raw"), Path.Combine(d, "fmgold_full.meta"))!;
        var dec = new UsacDecoder(st.Config, st.OutputRate); Assert.Equal(2, dec.Channels);
        var o = new List<float>(); var bad = 0; var ends = new List<int>();
        var failing = new List<string>(); for (var a = 0; a < st.AccessUnits.Count; a++) { var before = dec.StereoErrors; var errs0 = dec.Errors; o.AddRange(dec.DecodeAccessUnit(st.AccessUnits[a])); ends.Add(dec.MpsEndBit); if (dec.StereoErrors != before || dec.Errors != errs0) failing.Add($"{a}:{(dec.Errors != errs0 ? "core" : "mps")}(end {dec.MpsEndBit}/{st.AccessUnits[a].Length * 8})"); }
        _out.WriteLine("failing AUs: " + string.Join(" ", failing));
        bad = dec.StereoErrors;
        var reference = ReadWav(Path.Combine(d, "fmgold_ref.wav")); // interleaved L,R
        var nOur = o.Count / 2; var nRef = reference.Length / 2;
        _out.WriteLine($"our {nOur} frames, reference {nRef}, decoder errors {dec.Errors}, MPS parse errors {bad}, first MPS end bits {string.Join(",", ends.Take(6))} of {st.AccessUnits[1].Length * 8} bits");
        double bestScore = -1; var bestLag = 0;
        for (var lag = -2000; lag <= 2000; lag += 1)
        {
            double sxy = 0, sxx = 0, syy = 0;
            for (var i = 20000; i < Math.Min(nOur, nRef) - 4000 && i < 60000; i++)
            {
                var j = i + lag; if (j < 0 || j >= nRef) continue;
                double x = o[2 * i], y = reference[2 * j]; sxy += x * y; sxx += x * x; syy += y * y;
            }
            var sc = sxy / Math.Sqrt(sxx * syy + 1e-9); if (sc > bestScore) { bestScore = sc; bestLag = lag; }
        }
        _out.WriteLine($"best lag {bestLag} (L correlation {bestScore:0.0000})");
        for (var ch = 0; ch < 2; ch++)
        {
            double e = 0, r = 0, sxy = 0, sxx = 0;
            for (var i = 20000; i < Math.Min(nOur, nRef) - 4000; i++)
            {
                var j = i + bestLag; if (j < 0 || j >= nRef) continue;
                double x = o[2 * i + ch], y = reference[2 * j + ch]; e += (x - y) * (x - y); r += y * y; sxy += x * y; sxx += x * x;
            }
            Assert.True(Math.Sqrt(e / r) < 0.03, $"channel {ch} differs from libxaac by {Math.Sqrt(e / r):0.000}");
            _out.WriteLine($"channel {ch}: relative RMS error {Math.Sqrt(e / r):0.000}, correlation {sxy / Math.Sqrt(sxx * r):0.0000}, level ratio {Math.Sqrt(sxx / r):0.000}");
        }
        // inter-channel relation: L/R level ratio and correlation, ours against the reference
        double ol = 0, or2 = 0, olr = 0, rl = 0, rr = 0, rlr = 0;
        for (var i = 20000; i < Math.Min(nOur, nRef) - 4000; i++)
        {
            var j = i + bestLag; if (j < 0 || j >= nRef) continue;
            double a1 = o[2 * i], a2 = o[2 * i + 1], b1 = reference[2 * j], b2 = reference[2 * j + 1];
            ol += a1 * a1; or2 += a2 * a2; olr += a1 * a2; rl += b1 * b1; rr += b2 * b2; rlr += b1 * b2;
        }
        double me = 0, mr = 0, se = 0, sr2 = 0;
        for (var i = 20000; i < Math.Min(nOur, nRef) - 4000; i++)
        {
            var j = i + bestLag; if (j < 0 || j >= nRef) continue;
            double om = o[2 * i] + o[2 * i + 1], os = o[2 * i] - o[2 * i + 1], rm = reference[2 * j] + reference[2 * j + 1], rs = reference[2 * j] - reference[2 * j + 1];
            me += (om - rm) * (om - rm); mr += rm * rm; se += (os - rs) * (os - rs); sr2 += rs * rs;
        }
        _out.WriteLine($"mid relative error {Math.Sqrt(me / mr):0.000}, side relative error {Math.Sqrt(se / sr2):0.000}, side/mid level {Math.Sqrt(sr2 / mr):0.000}");
        var errs = new List<double>(); var blk = 2048;
        for (var i0 = 20000; i0 + blk < Math.Min(nOur, nRef) - 4000; i0 += blk)
        {
            double e = 0, r = 0; for (var i = i0; i < i0 + blk; i++) { var j = i + bestLag; if (j < 0 || j >= nRef) continue; double x = o[2 * i], y = reference[2 * j]; e += (x - y) * (x - y); r += y * y; }
            errs.Add(Math.Sqrt(e / (r + 1)));
        }
        errs.Sort(); _out.WriteLine($"per-block L error: median {errs[errs.Count / 2]:0.000}, p10 {errs[errs.Count / 10]:0.000}, p90 {errs[errs.Count * 9 / 10]:0.000}, max {errs[^1]:0.000}, blocks {errs.Count}");
        {
            const int nf = 4096; var edges = new[] { 0, 250, 500, 750, 1000, 1500, 2000, 3000, 4000, 6000, 8000, 12000, 16000 }; var ee = new double[edges.Length - 1]; var rr2 = new double[edges.Length - 1];
            for (var i0 = 20000; i0 + nf < Math.Min(nOur, nRef) - 4000 && i0 < 400000; i0 += nf)
            {
                var re = new double[nf]; var im = new double[nf]; var re2 = new double[nf]; var im2 = new double[nf];
                for (var i = 0; i < nf; i++) { var j = i0 + i + bestLag; var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / nf); re[i] = (o[2 * (i0 + i)] - reference[2 * j]) * w; re2[i] = reference[2 * j] * w; }
                SDRCrew.Web.Services.Modes.ModeDsp.Fft(re, im); SDRCrew.Web.Services.Modes.ModeDsp.Fft(re2, im2);
                for (var k = 1; k < nf / 2; k++) { var f = k * 32000.0 / nf; for (var b = 0; b < ee.Length; b++) if (f >= edges[b] && f < edges[b + 1]) { ee[b] += re[k] * re[k] + im[k] * im[k]; rr2[b] += re2[k] * re2[k] + im2[k] * im2[k]; } }
            }
            _out.WriteLine("L relative error by band (Hz): " + string.Join("  ", Enumerable.Range(0, ee.Length).Select(b => $"{edges[b]}-{edges[b + 1]}:{Math.Sqrt(ee[b] / (rr2[b] + 1e-9)):0.000}")));
        }
        {
            // high-pass (second difference, strongly emphasising > 4 kHz) correlation against lag
            double[] Hp(Func<int, double> g, int len) { var y = new double[len]; for (var i = 3; i < len; i++) y[i] = g(i) - 3 * g(i - 1) + 3 * g(i - 2) - g(i - 3); return y; }
            var ho = Hp(i => o[2 * i], nOur); var hr = Hp(i => reference[2 * i], nRef); double bs = -1; var bl = 0;
            for (var lag = -4000; lag <= 4000; lag++)
            {
                double sxy = 0, sxx = 0, syy = 0;
                for (var i = 20000; i < 60000; i++) { var j = i + lag; if (j < 0 || j >= nRef) continue; sxy += ho[i] * hr[j]; sxx += ho[i] * ho[i]; syy += hr[j] * hr[j]; }
                var sc = sxy / Math.Sqrt(sxx * syy + 1e-9); if (sc > bs) { bs = sc; bl = lag; }
            }
            _out.WriteLine($"high-pass best lag {bl} correlation {bs:0.0000}");
        }
        _out.WriteLine($"L/R energy ratio ours {ol / or2:0.000} reference {rl / rr:0.000}; L-R correlation ours {olr / Math.Sqrt(ol * or2):0.000} reference {rlr / Math.Sqrt(rl * rr):0.000}");
    }
}
