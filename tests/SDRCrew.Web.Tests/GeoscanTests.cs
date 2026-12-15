using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>Geoscan framing. Real recordings: SatNOGS observations in research_notes/samples/geoscan (git-ignored), with the frames SatNOGS published for them.</summary>
public class GeoscanTests
{
    private readonly ITestOutputHelper _out; public GeoscanTests(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void SyntheticFrameChecksItsCrc()
    {
        var data = new byte[72]; new Random(1).NextBytes(data);
        var crc = SatBits.Crc16(data, 0x8005, 0xFFFF, false, 0);
        var block = data.Concat(new[] { (byte)(crc >> 8), (byte)crc }).ToArray();
        var w = SatBits.Pn9Bytes(block.Length);
        var air = block.Select((b, i) => (byte)(b ^ w[i])).ToArray();

        Assert.Equal(data, SatFrames.Geoscan(air, 72));
        air[10] ^= 1;
        Assert.Null(SatFrames.Geoscan(air, 72));
    }

    [Theory]
    [InlineData("15475477", 339)]
    [InlineData("15531427", 24)]
    public void RealRecordingMatchesSatNogs(string id, int expected)
    {
        var dir = AppContext.BaseDirectory; string? folder = null;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "geoscan"); if (Directory.Exists(p)) { folder = p; break; } }
        if (folder == null) return;
        var bytes = File.ReadAllBytes(Path.Combine(folder, id + ".wav"));
        var audio = new float[(bytes.Length - 44) / 2];
        for (var i = 0; i < audio.Length; i++) audio[i] = BitConverter.ToInt16(bytes, 44 + 2 * i) / 32768f;
        var reference = Directory.GetFiles(folder, id + ".ref*.bin").Select(f => Convert.ToHexString(File.ReadAllBytes(f))).ToHashSet();

        var got = new HashSet<string>();
        var live = SatHamLive.ForAudio(48000);
        live.FrameDecoded += f => { if (f.Satellite == "Geoscan") got.Add(Convert.ToHexString(f.Data)); };
        for (var i = 0; i < audio.Length; i += 4800) live.ProcessAudio(new ReadOnlySpan<float>(audio, i, Math.Min(4800, audio.Length - i)));
        live.Flush();

        _out.WriteLine($"{id}: {got.Count} frames, {got.Count(reference.Contains)} identical of {reference.Count} published");
        Assert.True(got.Count(reference.Contains) >= expected - 2);   // a marginal frame comes or goes with the last bit of the arithmetic
    }
}
