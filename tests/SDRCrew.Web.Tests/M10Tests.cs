using SDRCrew.Web.Services.Sonde.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native Meteomodem M10 / M20 on real recordings (research data, not in the repository)
public class M10Tests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public M10Tests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    private static string? Sample(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        { var p = Path.Combine(new[] { dir, "research_notes", "samples", "radiosonde" }.Concat(parts).ToArray()); if (File.Exists(p)) return p; }
        return null;
    }

    private static List<M10Frame> Run(string file)
    {
        var b = File.ReadAllBytes(file); var n = b.Length / 8; var re = new float[n]; var im = new float[n];
        for (var i = 0; i < n; i++) { re[i] = BitConverter.ToSingle(b, 8 * i); im[i] = BitConverter.ToSingle(b, 8 * i + 4); }
        var fm = new float[n]; new FmDiscriminator().Process(re, im, fm);
        var rx = new M10Receiver(96000); var frames = new List<M10Frame>(); rx.FrameReceived += f => frames.Add(f);
        for (var i = 0; i < n; i += 4096) rx.Process(fm.AsSpan(i, Math.Min(4096, n - i)));
        return frames;
    }

    [Fact] public void RealRecording_M20_Adelaide()
    {
        var path = Sample("m10", "m20_96k_float_first12MB.bin"); if (path == null) return;
        var frames = Run(path); _out.WriteLine($"{frames.Count} frames");
        foreach (var f in frames.Take(2)) _out.WriteLine($"{f.Serial} seq {f.Sequence} {f.TimeUtc:s} {f.Latitude:0.00000} {f.Longitude:0.00000} {f.AltitudeM:0.0} T {f.TemperatureC:0.0} v {f.SpeedHorizontal:0.00} hd {f.Heading:0}");
        Assert.True(frames.Count >= 8, $"only {frames.Count}");
        Assert.All(frames, f => Assert.Equal("M20-911-2-00269", f.Serial));          // the reference decoder reads the same serial
        Assert.InRange(frames[0].Latitude!.Value, -34.73, -34.71); Assert.InRange(frames[0].Longitude!.Value, 138.68, 138.70); Assert.InRange(frames[0].AltitudeM!.Value, 85, 100);
        Assert.InRange(frames[0].TemperatureC!.Value, 18, 22);                         // reference: 19.7 C
        Assert.Equal(2022, frames[0].TimeUtc!.Value.Year);
    }

    [Fact] public void RealRecording_M10_WithoutFix()
    {
        var path = Sample("m10", "m10_96k_float_first12MB.bin"); if (path == null) return;
        var frames = Run(path); _out.WriteLine($"{frames.Count} frames");
        foreach (var f in frames.Take(2)) _out.WriteLine($"{f.Serial} sats {f.Satellites} T {f.TemperatureC:0.0} RH {f.HumidityPercent:0} batt {f.BatteryV:0.00}");
        Assert.True(frames.Count >= 8, $"only {frames.Count}");
        Assert.All(frames, f => Assert.Equal("M10-803-2-10732", f.Serial));          // the reference decoder reads the same serial (no GPS fix in this recording)
        Assert.All(frames, f => Assert.False(f.HasPosition));
        Assert.InRange(frames[0].TemperatureC!.Value, 21, 26);                         // reference: 23.6 C
    }

    [Fact] public void Crc_RejectsACorruptedFrame_AndAcceptsAnIntactOne()
    {
        // a frame built by the model: length byte 4 (length, type, one data byte... plus 2 CRC), type 0x20 is not parsed here: only the CRC rule is checked
        var f = new byte[104]; f[3] = 6; f[4] = 0x9F; f[5] = 1; f[6] = 2; f[7] = 3;
        int crc = 0; for (var i = 3; i < 3 + 6 - 1; i++) { var b = f[i]; b = (byte)((b >> 1) | ((b & 1) << 7)); b ^= (byte)(b >> 2); var c1 = crc & 0xFF; var t6 = (crc & 1) ^ ((crc >> 2) & 1) ^ ((crc >> 4) & 1); var t7 = ((crc >> 1) & 1) ^ ((crc >> 3) & 1) ^ ((crc >> 5) & 1); var t = (crc & 0x3F) | (t6 << 6) | (t7 << 7); var s = (crc >> 7) & 0xFF; s ^= (s >> 2) & 0xFF; crc = ((c1 << 8) | (b ^ t ^ s)) & 0xFFFF; }
        f[3 + 6 - 1] = (byte)(crc >> 8); f[3 + 6] = (byte)crc;
        Assert.True(M10Receiver.CrcOk(f)); f[5] ^= 0x10; Assert.False(M10Receiver.CrcOk(f));
    }
}
