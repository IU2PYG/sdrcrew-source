using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>AX.25 (BPSK and FSK) in the amateur-satellite bank. Real SatNOGS observations in research_notes/samples/ax25live (git-ignored) with the published frames.</summary>
public class SatHamAx25Tests
{
    private readonly ITestOutputHelper _out; public SatHamAx25Tests(ITestOutputHelper o) { _out = o; }

    [Theory]
    [InlineData("bpsk9600_15573666", 6)]      // TEVEL, BPSK 9600 G3RUH, SSB audio with the carrier at 12 kHz
    [InlineData("fsk4800_15503188", 7)]       // listed by SatNOGS as 4800, on air at 1200: FSK, FM audio
    [InlineData("1200_15586517", 17)]         // GomSpace AX100, 1200
    [InlineData("4800_15510990", 38)]         // GomSpace AX100, 4800 (39 of 40 when written)
    [InlineData("ax100_9600_15542767", 4)]    // GomSpace AX100, 9600
    [InlineData("ax100_9600_15488046", 31)]   // GomSpace AX100, 9600 (31 of 39 when written)
    [InlineData("usp4800_15499013", 8)]       // SPUTNIX USP, 4800
    [InlineData("bpskax_14000410", 16)]       // AX.25 G3RUH on BPSK 1200
    public void RealRecordingMatchesSatNogs(string id, int expected)
    {
        var dir = AppContext.BaseDirectory; string? folder = null;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "ax25live"); if (Directory.Exists(p)) { folder = p; break; } }
        if (folder == null) return;
        var bytes = File.ReadAllBytes(Path.Combine(folder, id + ".wav"));
        var audio = new float[(bytes.Length - 44) / 2];
        for (var i = 0; i < audio.Length; i++) audio[i] = BitConverter.ToInt16(bytes, 44 + 2 * i) / 32768f;
        var reference = Directory.GetFiles(folder, id + ".ref*.bin").Select(f => Convert.ToHexString(File.ReadAllBytes(f))).ToHashSet();

        var got = new HashSet<string>();
        var live = SatHamLive.ForAudio(48000);
        live.FrameDecoded += f => got.Add(Convert.ToHexString(f.Data));
        for (var i = 0; i < audio.Length; i += 4800) live.ProcessAudio(new ReadOnlySpan<float>(audio, i, Math.Min(4800, audio.Length - i)));
        live.Flush();

        _out.WriteLine($"{id}: {got.Count} frames, {got.Count(reference.Contains)} identical of {reference.Count} published");
        Assert.True(got.Count(reference.Contains) >= expected);
    }

    [Fact]
    public void NoiseGivesNoFrames()
    {
        var random = new Random(7); var live = SatHamLive.ForAudio(48000); var frames = new List<string>();
        live.FrameDecoded += f => frames.Add(f.Text);
        var block = new float[4800];
        for (var n = 0; n < 600; n++)           // a minute of noise
        {
            for (var i = 0; i < block.Length; i++) block[i] = (float)(random.NextDouble() - 0.5);
            live.ProcessAudio(block);
        }
        Assert.Empty(frames);
    }
}
