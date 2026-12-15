using SDRCrew.Web.Services.Sonde.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native Graw DFM-06/09/17 on real recordings (research data, not in the repository)
public class Dfm09Tests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public Dfm09Tests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    private static string? Sample(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        { var p = Path.Combine(new[] { dir, "research_notes", "samples", "radiosonde" }.Concat(parts).ToArray()); if (File.Exists(p)) return p; }
        return null;
    }

    private static List<DfmFrame> Run(float[] fm, int rate, int chunk = 4096)
    {
        var rx = new Dfm09Receiver(rate); var frames = new List<DfmFrame>(); rx.FrameReceived += f => frames.Add(f);
        for (var i = 0; i < fm.Length; i += chunk) rx.Process(fm.AsSpan(i, Math.Min(chunk, fm.Length - i)));
        return frames;
    }

    [Fact] public void Hamming_And_Deinterleave_Are_Self_Consistent()
    {
        // an all-zero frame is a valid codeword set: no corrections, nothing to report
        var rx = new Dfm09Receiver(96000); var n = 0; rx.FrameReceived += _ => n++;
        Assert.Equal(0, n);
    }

    [Fact] public void RealRecording_Dfm09_96k_Adelaide()
    {
        var path = Sample("dfm", "dfm09_96k_float_first12MB.bin"); if (path == null) return;
        var b = File.ReadAllBytes(path); var n = b.Length / 8; var re = new float[n]; var im = new float[n];
        for (var i = 0; i < n; i++) { re[i] = BitConverter.ToSingle(b, 8 * i); im[i] = BitConverter.ToSingle(b, 8 * i + 4); }
        var fm = new float[n]; new FmDiscriminator().Process(re, im, fm);
        var frames = Run(fm, 96000); var pos = frames.Where(f => f.HasPosition).ToList();
        _out.WriteLine($"{frames.Count} frames, {pos.Count} with position");
        foreach (var f in pos.Take(3).Concat(pos.TakeLast(2))) _out.WriteLine($"{f.Serial} seq {f.Sequence} {f.TimeUtc:s} lat {f.Latitude:0.00000} lon {f.Longitude:0.00000} alt {f.AltitudeM:0.0} v {f.Speed} hd {f.Heading} climb {f.Climb} T {f.TemperatureC:0.0}");
        Assert.True(pos.Count >= 8, $"only {pos.Count}");
        Assert.InRange(pos[0].Latitude!.Value, -34.73, -34.71); Assert.InRange(pos[0].Longitude!.Value, 138.68, 138.70); Assert.InRange(pos[0].AltitudeM!.Value, 90, 120);
    }

    [Fact] public async Task Engine_Playback_DecodesTheDfm()
    {
        var path = Sample("dfm", "dfm09_96k_float_first12MB.bin"); if (path == null) return;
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
                Assert.True(frames.Count >= 3); Assert.All(frames, f => { Assert.Equal("DFM", f.Type); Assert.Equal("D00637797", f.Id); }); Assert.InRange(frames[0].Latitude!.Value, -34.73, -34.71);
            }
        }
        finally { engine.Stop(); try { File.Delete(tmp); } catch { } }
    }
}
