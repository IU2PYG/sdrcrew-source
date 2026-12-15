using SDRCrew.Web.Services.Sonde.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native InterMet iMet-54 on a real recording (research data, not in the repository)
public class Imet54Tests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public Imet54Tests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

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

    private static List<Imet54Frame> Run(float[] fm, int chunk = 4096)
    {
        var rx = new Imet54Receiver(96000); var frames = new List<Imet54Frame>(); rx.FrameReceived += f => frames.Add(f);
        for (var i = 0; i < fm.Length; i += chunk) rx.Process(fm.AsSpan(i, Math.Min(chunk, fm.Length - i)));
        return frames;
    }

    [Fact] public void RealRecording_Imet54()
    {
        var path = Sample("imet", "imet54_96k_float_first12MB.bin"); if (path == null) return;
        var frames = Run(Fm(path)); _out.WriteLine($"{frames.Count} frames, {frames.Count(f => f.CrcOk)} with CRC");
        foreach (var f in frames.Take(3)) _out.WriteLine($"{f.Serial} {f.Subtype} {f.TimeOfDaySeconds:0.000} {f.Latitude:0.00000} {f.Longitude:0.00000} {f.AltitudeM:0.0} T {f.TemperatureC:0.0} RH {f.HumidityPercent:0} st {f.Status:X4}");
        Assert.True(frames.Count >= 14, $"only {frames.Count}");                          // the reference decoder reads 16 (15 with a valid CRC)
        Assert.All(frames, f => Assert.Equal(55064062u, f.SerialNumber));
        Assert.InRange(frames[0].Latitude, -25.91, -25.90); Assert.InRange(frames[0].Longitude, 28.33, 28.34); Assert.InRange(frames[0].AltitudeM, 1517, 1519);
        Assert.InRange(frames[0].TemperatureC!.Value, 16.5, 16.7);
        Assert.Equal(23 * 3600 + 58 * 60, frames[0].TimeOfDaySeconds, 0.01);
    }

    [Fact] public void RealRecording_Imet54_ChunkSizeDoesNotMatter()
    {
        var path = Sample("imet", "imet54_96k_float_first12MB.bin"); if (path == null) return;
        var fm = Fm(path); var a = Run(fm, 4096); var b = Run(fm, 100000);
        Assert.Equal(a.Count, b.Count);
    }

    [Fact] public void Noise_GivesNoFrames()
    {
        var rnd = new Random(5); var fm = new float[300000]; for (var i = 0; i < fm.Length; i++) fm[i] = (float)(rnd.NextDouble() - 0.5);
        Assert.Empty(Run(fm));
    }

    [Fact] public async Task Engine_Playback_DecodesTheImet()
    {
        var path = Sample("imet", "imet54_96k_float_first12MB.bin"); if (path == null) return;
        var b = File.ReadAllBytes(path); var n = b.Length / 8; double peak = 0;
        for (var i = 0; i < n; i++) peak = Math.Max(peak, Math.Max(Math.Abs(BitConverter.ToSingle(b, 8 * i)), Math.Abs(BitConverter.ToSingle(b, 8 * i + 4))));
        var o = new byte[n * 4];
        for (var i = 0; i < n; i++)
        {
            var vi = (short)Math.Clamp(BitConverter.ToSingle(b, 8 * i) / peak * 20000, -32767, 32767); var vq = (short)Math.Clamp(BitConverter.ToSingle(b, 8 * i + 4) / peak * 20000, -32767, 32767);
            o[4 * i] = (byte)vi; o[4 * i + 1] = (byte)(vi >> 8); o[4 * i + 2] = (byte)vq; o[4 * i + 3] = (byte)(vq >> 8);
        }
        var tmp = Path.Combine(Path.GetTempPath(), "sonde_test_403.000MHz.iq16"); File.WriteAllBytes(tmp, o);
        var engine = new SDRCrew.Web.Services.Sonde.SondeEngine(); var frames = new List<SDRCrew.Web.Services.Sonde.SondeFrame>();
        engine.FrameDecoded += f => { lock (frames) frames.Add(f); };
        try
        {
            await engine.StartFromFileAsync(tmp);
            for (var i = 0; i < 200 && engine.IsRunning; i++) await Task.Delay(100);
            lock (frames)
            {
                _out.WriteLine($"{frames.Count} frames");
                Assert.True(frames.Count >= 5); Assert.All(frames, f => { Assert.Equal("IMET54", f.Type); Assert.Equal("IMET5-55064062", f.Id); }); Assert.InRange(frames[0].Latitude!.Value, -25.91, -25.90);
            }
        }
        finally { engine.Stop(); try { File.Delete(tmp); } catch { } }
    }
}
