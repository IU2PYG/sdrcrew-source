using SDRCrew.Web.Services.Sonde.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native Lockheed Martin LMS6 on a real recording (research data, not in the repository)
public class Lms6Tests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public Lms6Tests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    private static string? Sample(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        { var p = Path.Combine(new[] { dir, "research_notes", "samples", "radiosonde" }.Concat(parts).ToArray()); if (File.Exists(p)) return p; }
        return null;
    }

    private static float[] Fm(string file)
    {
        var b = File.ReadAllBytes(file); var n = b.Length / 8; var re = new float[n]; var im = new float[n];
        for (var i = 0; i < n; i++) { re[i] = BitConverter.ToSingle(b, 8 * i); im[i] = BitConverter.ToSingle(b, 8 * i + 4); }
        var fm = new float[n]; new FmDiscriminator().Process(re, im, fm); return fm;
    }

    private static List<Lms6Frame> Run(float[] fm, int chunk = 4096)
    {
        var rx = new Lms6Receiver(96000); var frames = new List<Lms6Frame>(); rx.FrameReceived += f => frames.Add(f);
        for (var i = 0; i < fm.Length; i += chunk) rx.Process(fm.AsSpan(i, Math.Min(chunk, fm.Length - i)));
        return frames;
    }

    [Fact] public void RealRecording_Lms6()
    {
        var path = Sample("lms6", "lms6-400_96k_float_first12MB.bin"); if (path == null) return;
        var frames = Run(Fm(path)); _out.WriteLine($"{frames.Count} frames");
        foreach (var f in frames.Take(3)) _out.WriteLine($"{f.Serial} #{f.Sequence} tow {f.GpsTowMs} {f.TimeUtc:s} {f.Latitude:0.00000} {f.Longitude:0.00000} {f.AltitudeM:0.00} vH {f.SpeedHorizontal:0.0} hd {f.Heading:0.0} vV {f.SpeedVertical:0.0} rs {f.ReedSolomonErrors}");
        Assert.True(frames.Count >= 13, $"only {frames.Count}");                           // the reference decoder reads 15
        Assert.All(frames, f => Assert.Equal(8097164u, f.SerialNumber));                   // published serial
        Assert.Equal(404, frames[0].Sequence);                                   // the first frame (403) starts right at the beginning of the file, where the filters are still settling
        Assert.InRange(frames[0].Latitude, 37.777, 37.779); Assert.InRange(frames[0].Longitude, -77.610, -77.608); Assert.InRange(frames[0].AltitudeM, 79.9, 80.2);
    }

    [Fact] public void RealRecording_Lms6_ChunkSizeDoesNotMatter()
    {
        var path = Sample("lms6", "lms6-400_96k_float_first12MB.bin"); if (path == null) return;
        var fm = Fm(path); Assert.Equal(Run(fm, 4096).Count, Run(fm, 100000).Count);
    }

    [Fact] public void Noise_GivesNoFrames()
    {
        var rnd = new Random(5); var fm = new float[300000]; for (var i = 0; i < fm.Length; i++) fm[i] = (float)(rnd.NextDouble() - 0.5);
        Assert.Empty(Run(fm));
    }
}
