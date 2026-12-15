using System.Numerics;
using SDRCrew.Web.Services.Sonde.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native Vaisala RS41: Reed-Solomon, frame blocks, and the whole receiver on real recordings (the recordings are research data, not part of the repository).
public class Rs41Tests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public Rs41Tests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    private static string? Sample(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        { var p = Path.Combine(new[] { dir, "research_notes", "samples", "radiosonde" }.Concat(parts).ToArray()); if (File.Exists(p)) return p; }
        return null;
    }

    [Fact] public void ReedSolomon_Generator_MatchesThePublishedPolynomial()
    {
        // X^24 + 7A X^23 + 76 X^22 + A9 X^21 + 46 X^20 + B2 X^19 + ED X^18 + D8 X^17 + 66 X^16 + 73 X^15 + 96 X^14 + E5 X^13 + 49 X^12 + 82 X^11 + 48 X^10 + 3D X^9 + 2B X^8 + CE X^7 + 01 X^6 + ED X^5 + F7 X^4 + 7F X^3 + D9 X^2 + 90 X + 75
        var expected = new byte[] { 0x75, 0x90, 0xD9, 0x7F, 0xF7, 0xED, 0x01, 0xCE, 0x2B, 0x3D, 0x48, 0x82, 0x49, 0xE5, 0x96, 0x73, 0x66, 0xD8, 0xED, 0xB2, 0x46, 0xA9, 0x76, 0x7A, 0x01 };
        Assert.Equal(expected, Rs41Rs.Generator());
    }

    [Theory] [InlineData(0)] [InlineData(1)] [InlineData(5)] [InlineData(12)]
    public void ReedSolomon_RoundTrip_CorrectsUpToTwelveBytes(int errors)
    {
        var rnd = new Random(7 + errors);
        for (var t = 0; t < 30; t++)
        {
            var data = new byte[132]; rnd.NextBytes(data); var cw = Rs41Rs.Parity(data).Concat(data).ToArray();
            Assert.Equal(0, Rs41Rs.Decode((byte[])cw.Clone()));
            var bad = (byte[])cw.Clone();
            foreach (var p in Enumerable.Range(0, bad.Length).OrderBy(_ => rnd.Next()).Take(errors)) bad[p] ^= (byte)(1 + rnd.Next(255));
            Assert.Equal(errors, Rs41Rs.Decode(bad)); Assert.Equal(cw, bad);
        }
    }

    [Fact] public void ReedSolomon_ThirteenErrors_AreRefused()
    {
        var rnd = new Random(3); var refused = 0;
        for (var t = 0; t < 30; t++)
        {
            var data = new byte[132]; rnd.NextBytes(data); var bad = Rs41Rs.Parity(data).Concat(data).ToArray();
            foreach (var p in Enumerable.Range(0, bad.Length).OrderBy(_ => rnd.Next()).Take(13)) bad[p] ^= (byte)(1 + rnd.Next(255));
            if (Rs41Rs.Decode(bad) < 0) refused++;
        }
        Assert.True(refused >= 25);
    }

    [Fact] public void Crc_BlockCheck_IsCcittFalse()
    {
        Assert.Equal((ushort)0x29B1, Rs41Parser.Crc(System.Text.Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact] public void RealDescrambledFrames_FromTheSgmExample_PassReedSolomonAndCrc()
    {
        var path = Sample("rs41", "sgm", "RS41-SGM_N5140102_Zilog.txt"); if (path == null) return;
        var frames = 0; var last = -1;
        foreach (var line in File.ReadLines(path))
        {
            var h = line.Trim(); if (h.Length < 640 || !h.StartsWith("8635F440", StringComparison.OrdinalIgnoreCase)) continue;
            var f = Convert.FromHexString(h[..640]);
            Assert.True(Rs41Rs.CorrectFrame(f, 320) >= 0);
            var r = Rs41Parser.Parse(f, 320);
            Assert.True(r.StatusOk); Assert.Equal("N5140102", r.Serial); if (last >= 0) Assert.Equal(last + 1, r.FrameNumber); last = r.FrameNumber; frames++;
        }
        Assert.True(frames >= 20);
    }

    // ---- the receiver on real recordings ----

    private static (float[] Samples, int Rate) ReadWav8(string path)
    {
        var b = File.ReadAllBytes(path); var ch = BitConverter.ToInt16(b, 22); var fs = BitConverter.ToInt32(b, 24); var bits = BitConverter.ToInt16(b, 34);
        var at = 12; while (at + 8 < b.Length && System.Text.Encoding.ASCII.GetString(b, at, 4) != "data") at += 8 + BitConverter.ToInt32(b, at + 4);
        at += 8; var bytes = bits / 8; var n = (b.Length - at) / (bytes * ch); var s = new float[n];
        for (var i = 0; i < n; i++) s[i] = bits == 8 ? (b[at + i * ch] - 128) / 128f : BitConverter.ToInt16(b, at + i * ch * 2) / 32768f;
        return (s, fs);
    }

    private static List<Rs41Frame> Run(float[] fm, int rate, int chunk = 4096)
    {
        var rx = new Rs41Receiver(rate); var frames = new List<Rs41Frame>(); rx.FrameReceived += f => frames.Add(f);
        for (var i = 0; i < fm.Length; i += chunk) rx.Process(fm.AsSpan(i, Math.Min(chunk, fm.Length - i)));
        return frames;
    }

    [Fact] public void RealRecording_Fm48k_2014_Zagreb()
    {
        var path = Sample("rs41", "20140717_402MHz.wav"); if (path == null) return;
        var (fm, rate) = ReadWav8(path); var frames = Run(fm, rate);
        var good = frames.Where(f => f.GpsPosOk && f.StatusOk && f.GpsInfoOk).ToList();
        _out.WriteLine($"{frames.Count} frames, {good.Count} with status+gps, {frames.Count(f => f.ReedSolomonOk)} reed-solomon ok");
        Assert.True(good.Count >= 60, $"only {good.Count} complete frames");
        Assert.All(good, f => Assert.Equal("K1930308", f.Serial));
        var first = good.OrderBy(f => f.FrameNumber).First();
        Assert.Equal(1801, first.GpsWeek); Assert.InRange(first.Latitude!.Value, 45.6, 45.7); Assert.InRange(first.Longitude!.Value, 15.8, 15.9); Assert.InRange(first.AltitudeM!.Value, 28000, 29500);
        Assert.Equal(new DateTime(2014, 7, 17), first.TimeUtc!.Value.Date);
        // the same recording read by the reference decoder (rs1729 rs41mod, output of 2026-11-18): position, velocity and sensors agree on every frame (checked offline on all 119); here the first and the last
        Assert.Equal(5047, first.FrameNumber); Assert.Equal(45.66939, first.Latitude!.Value, 5); Assert.Equal(15.87963, first.Longitude!.Value, 5); Assert.Equal(28527.16665, first.AltitudeM!.Value, 1);
        Assert.Equal(9.82977, first.SpeedHorizontal!.Value, 3); Assert.Equal(251.83638, first.Heading!.Value, 2); Assert.Equal(6.13892, first.SpeedVertical!.Value, 3); Assert.Equal(9, first.Satellites); Assert.Equal(2.7, first.BatteryV!.Value, 1);
        Assert.Equal(new DateTime(2014, 7, 17, 12, 31, 57, 999), first.TimeUtc!.Value.AddMilliseconds(0));        // GPS time 12:32:13.999 less the 16 leap seconds of 2014 (the reference decoder prints the GPS time before 2017)
        var f5165 = good.Single(f => f.FrameNumber == 5165); Assert.Equal(45.66836, f5165.Latitude!.Value, 5); Assert.Equal(15.85873, f5165.Longitude!.Value, 5); Assert.Equal(29339.96589, f5165.AltitudeM!.Value, 1); Assert.Equal(-40.7, f5165.TemperatureC!.Value, 1);
        // after 51 frames the calibration table is complete: temperature and pressure at 28 km must be physical
        var withT = good.Where(f => f.TemperatureC.HasValue).ToList();
        _out.WriteLine($"{withT.Count} frames with temperature; first {withT.FirstOrDefault()?.TemperatureC:0.0} C, {withT.FirstOrDefault()?.PressureHpa:0.0} hPa, {withT.FirstOrDefault()?.HumidityPercent:0.0} %");
        Assert.True(withT.Count >= 40);
        Assert.All(withT, f => Assert.InRange(f.TemperatureC!.Value, -65, -30));
        Assert.All(withT.Where(f => f.PressureHpa.HasValue), f => Assert.InRange(f.PressureHpa!.Value, 10, 24));
    }

    [Fact] public void RealRecording_Fm48k_2015_WithPreamble()
    {
        var path = Sample("rs41", "rs41pre_20150802.wav"); if (path == null) return;
        var (fm, rate) = ReadWav8(path); var frames = Run(fm, rate);
        var good = frames.Where(f => f.GpsPosOk && f.StatusOk).ToList();
        _out.WriteLine($"{frames.Count} frames, {good.Count} complete");
        Assert.True(good.Count >= 35, $"only {good.Count}");
        Assert.All(good, f => Assert.Equal("L1830070", f.Serial)); Assert.InRange(good[0].Latitude!.Value, 46.0, 46.05); Assert.InRange(good[0].Longitude!.Value, 16.3, 16.4);
        var withT = good.Where(f => f.TemperatureC.HasValue).ToList();
        _out.WriteLine($"{withT.Count} with temperature; {withT.FirstOrDefault()?.TemperatureC:0.0} C {withT.FirstOrDefault()?.PressureHpa:0.0} hPa {withT.FirstOrDefault()?.HumidityPercent:0.0} % at {good[0].AltitudeM:0} m");
        if (withT.Count > 0) { Assert.InRange(withT[0].TemperatureC!.Value, -70, -35); if (withT[0].PressureHpa.HasValue) Assert.InRange(withT[0].PressureHpa!.Value, 100, 190); }
    }

    [Fact] public void RealRecording_Iq96k_Adelaide_ThroughTheDiscriminator()
    {
        var path = Sample("rs41", "rs41_96k_float_first12MB.bin"); if (path == null) return;
        var b = File.ReadAllBytes(path); var n = b.Length / 8; var re = new float[n]; var im = new float[n];
        for (var i = 0; i < n; i++) { re[i] = BitConverter.ToSingle(b, 8 * i); im[i] = BitConverter.ToSingle(b, 8 * i + 4); }
        var fm = new float[n]; new FmDiscriminator().Process(re, im, fm);
        foreach (var chunk in new[] { 1000, 4096, 24000, 100000 }) _out.WriteLine($"chunk {chunk}: {Run(fm, 96000, chunk).Count} frames");
        var frames = Run(fm, 96000); var good = frames.Where(f => f.GpsPosOk && f.StatusOk).ToList();
        _out.WriteLine($"{frames.Count} frames, {good.Count} complete");
        Assert.True(good.Count >= 8, $"only {good.Count}");
        Assert.All(good, f => Assert.Equal("N3920808", f.Serial)); Assert.InRange(good[0].Latitude!.Value, -34.75, -34.70); Assert.InRange(good[0].Longitude!.Value, 138.65, 138.75);
    }

    [Fact] public void RealRecording_SigidwikiIq_75k_StereoAndOffsetCarrier()
    {
        var path = Sample("rs41", "sigidwiki", "RS41.wav"); if (path == null) return;
        var b = File.ReadAllBytes(path); var fs = BitConverter.ToInt32(b, 24);
        var at = 12; while (at + 8 < b.Length && System.Text.Encoding.ASCII.GetString(b, at, 4) != "data") at += 8 + BitConverter.ToInt32(b, at + 4);
        at += 8; var n = (b.Length - at) / 2; var re = new float[n]; var im = new float[n];
        for (var i = 0; i < n; i++) { re[i] = (b[at + 2 * i] - 127.5f) / 128f; im[i] = (b[at + 2 * i + 1] - 127.5f) / 128f; }
        // a little low-pass in front of the discriminator (the recording is wider than the signal)
        for (var i = n - 1; i >= 2; i--) { re[i] = (re[i] + re[i - 1] + re[i - 2]) / 3; im[i] = (im[i] + im[i - 1] + im[i - 2]) / 3; }
        var fm = new float[n]; new FmDiscriminator().Process(re, im, fm);
        var frames = Run(fm, fs); var good = frames.Where(f => f.GpsPosOk && f.StatusOk).ToList();
        _out.WriteLine($"{frames.Count} frames, {good.Count} complete");
        Assert.True(good.Count >= 5, $"only {good.Count}");
        Assert.All(good, f => Assert.Equal("U4345245", f.Serial));
    }

    // the module itself: a recording written the way the "save the raw signal" option does (16 bit IQ, 96 kS/s) played back through SondeEngine
    [Fact] public async Task Engine_PlaybackOfAnIq16Recording_DecodesTheSonde()
    {
        var path = Sample("rs41", "rs41_96k_float_first12MB.bin"); if (path == null) return;
        var b = File.ReadAllBytes(path); var n = b.Length / 8; double peak = 0;
        for (var i = 0; i < n; i++) peak = Math.Max(peak, Math.Max(Math.Abs(BitConverter.ToSingle(b, 8 * i)), Math.Abs(BitConverter.ToSingle(b, 8 * i + 4))));
        var o = new byte[n * 4];
        for (var i = 0; i < n; i++)
        {
            var vi = (short)Math.Clamp(BitConverter.ToSingle(b, 8 * i) / peak * 20000, -32767, 32767); var vq = (short)Math.Clamp(BitConverter.ToSingle(b, 8 * i + 4) / peak * 20000, -32767, 32767);
            o[4 * i] = (byte)vi; o[4 * i + 1] = (byte)(vi >> 8); o[4 * i + 2] = (byte)vq; o[4 * i + 3] = (byte)(vq >> 8);
        }
        var tmp = Path.Combine(Path.GetTempPath(), "sonde_test_402.500MHz.iq16"); File.WriteAllBytes(tmp, o);
        var engine = new SDRCrew.Web.Services.Sonde.SondeEngine(); var frames = new List<SDRCrew.Web.Services.Sonde.SondeFrame>();
        engine.FrameDecoded += f => { lock (frames) frames.Add(f); };
        try
        {
            await engine.StartFromFileAsync(tmp);
            for (var i = 0; i < 200 && engine.IsRunning; i++) await Task.Delay(100);
            Assert.False(engine.IsRunning);
            lock (frames)
            {
                _out.WriteLine($"{frames.Count} frames");
                Assert.True(frames.Count >= 8); Assert.All(frames, f => Assert.Equal("N3920808", f.Id)); Assert.All(frames, f => Assert.Equal("RS41", f.Type));
                Assert.InRange(frames[0].Latitude!.Value, -34.75, -34.70); Assert.InRange(frames[0].FrequencyMHz, 402.4, 402.6);
            }
        }
        finally { engine.Stop(); try { File.Delete(tmp); } catch { } }
    }

    [Fact] public void Receiver_Noise_GivesNoFramesAndNoExceptions()
    {
        var rnd = new Random(11); var fm = new float[300000]; for (var i = 0; i < fm.Length; i++) fm[i] = (float)(rnd.NextDouble() - 0.5);
        Assert.Empty(Run(fm, 96000));
        // the same recording with strong noise added: fewer frames at most, never a wrong serial
        var path = Sample("rs41", "20140717_402MHz.wav"); if (path == null) return;
        var (a, rate) = ReadWav8(path); for (var i = 0; i < a.Length; i++) a[i] += (float)(rnd.NextDouble() - 0.5) * 0.5f;
        var frames = Run(a, rate); _out.WriteLine($"with noise: {frames.Count} frames, {frames.Count(f => f.StatusOk && f.ReedSolomonOk)} corrected ok");
        Assert.All(frames.Where(f => f.StatusOk && f.ReedSolomonOk), f => Assert.Equal("K1930308", f.Serial));
    }
}
