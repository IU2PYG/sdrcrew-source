using System.Numerics;
using SDRCrew.Web.Services.Drm;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class DrmFrontEndTests
{
    private readonly ITestOutputHelper _out;
    public DrmFrontEndTests(ITestOutputHelper o) { _out = o; }

    internal static string? SamplesDir()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        {
            var p = Path.Combine(dir, "research_notes", "samples", "drm");
            if (Directory.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>16-bit stereo WAV as complex baseband (left = I, right = Q).</summary>
    internal static (Complex[] x, int rate) ReadIq(string path)
    {
        var b = File.ReadAllBytes(path); var rate = BitConverter.ToInt32(b, 24); var ch = BitConverter.ToInt16(b, 22);
        var pos = 12; var dataPos = 0; var dataLen = 0;
        while (pos + 8 <= b.Length) { var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4); if (id == "data") { dataPos = pos + 8; dataLen = Math.Min(len, b.Length - dataPos); break; } pos += 8 + len + (len & 1); }
        var n = dataLen / 2 / ch; var x = new Complex[n];
        for (var i = 0; i < n; i++) x[i] = new Complex(BitConverter.ToInt16(b, dataPos + 2 * ch * i), ch == 2 ? BitConverter.ToInt16(b, dataPos + 2 * ch * i + 2) : 0);
        if (ch == 1) x = Analytic(x);           // a real intermediate-frequency recording: make it a complex signal with a Hilbert filter
        return (x, rate);
    }

    internal static Complex[] Analytic(Complex[] x)
    {
        const int half = 127; var h = new double[2 * half + 1];
        for (var k = -half; k <= half; k++) h[k + half] = (k & 1) == 0 ? 0 : 2.0 / (Math.PI * k) * (0.54 + 0.46 * Math.Cos(Math.PI * k / (half + 1)));
        var y = new Complex[x.Length];
        for (var i = 0; i < x.Length; i++)
        {
            double q = 0; var lo = Math.Max(0, i - half); var hi = Math.Min(x.Length - 1, i + half);
            for (var j = lo; j <= hi; j++) q += x[j].Real * h[i - j + half];
            var d = i - half; y[i] = new Complex(i >= half ? x[i - half].Real : 0, 0) + Complex.ImaginaryOne * 0; y[i] = new Complex(x[i].Real, q);   // zero-delay form: the Hilbert filter is centred
        }
        return y;
    }

    [Theory]
    [InlineData(112)] [InlineData(176)] [InlineData(224)] [InlineData(256)] [InlineData(288)] [InlineData(352)] [InlineData(512)] [InlineData(576)]
    public void Fft_matches_the_plain_dft(int n)
    {
        var rnd = new Random(n); var x = Enumerable.Range(0, n).Select(_ => new Complex(rnd.NextDouble() - .5, rnd.NextDouble() - .5)).ToArray(); var y = new Complex[n];
        new DrmFft(n).Forward(x, 0, y);
        for (var k = 0; k < n; k += 7)
        {
            Complex s = 0; for (var t = 0; t < n; t++) s += x[t] * Complex.FromPolarCoordinates(1, -2 * Math.PI * k * t / n);
            Assert.True((s - y[k]).Magnitude < 1e-9, $"bin {k}: {s} vs {y[k]}");
        }
    }

    [Theory]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav", DrmMode.B)]
    [InlineData("good/DRM_6030.000_iq.wav", DrmMode.B)]
    [InlineData("good/FMGold_DRM_iq.wav", DrmMode.A)]
    [InlineData("good/CRN1_13825kHz_iq.wav", DrmMode.B)]
    public void Recording_is_recognised(string file, DrmMode mode)
    {
        var dir = SamplesDir(); if (dir == null) return;
        var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var (x, rate) = ReadIq(path);
        var acq = DrmFrontEnd.DetectMode(x, 0, Math.Min(x.Length, rate * 3), rate, out var all);
        _out.WriteLine(string.Join("  ", all.Select(a => $"{a.mode}: {a.coherence:0.000}")));
        var full = DrmFrontEnd.Acquire(x, rate);
        _out.WriteLine(file + ": " + full);
        Assert.Equal(mode, acq.Mode);
        Assert.True(acq.Coherence > 0.1);
    }
}
