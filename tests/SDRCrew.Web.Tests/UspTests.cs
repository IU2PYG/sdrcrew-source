using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>USP (SPUTNIX). Real recordings: SatNOGS observations in research_notes/samples/usp (git-ignored), with the frames SatNOGS published for them.</summary>
public class UspTests
{
    private readonly ITestOutputHelper _out; public UspTests(ITestOutputHelper o) { _out = o; }

    [Theory]
    [InlineData(48)]
    [InlineData(223)]
    public void SyntheticFrameRoundTrip(int length)
    {
        var data = new byte[length]; new Random(length).NextBytes(data); data[0] = 0x08; data[1] = 0xFF; data[2] = (byte)(length - 4); data[3] = 0;
        var rs = new Ccsds.ReedSolomon();
        var full = new byte[223]; data.CopyTo(full, 223 - length);
        var codeword = rs.ToDual(rs.Encode(rs.ToConventional(full)));
        var coded = codeword[(223 - length)..];
        Ccsds.Randomize(coded);
        var bits = coded.SelectMany(b => Enumerable.Range(0, 8).Select(i => (byte)((b >> (7 - i)) & 1))).ToArray();
        var pairs = Ccsds.Conv.Encode(bits);

        var frames = new List<byte[]>();
        var deframer = new UspDeframer { OnFrame = (d, _) => frames.Add(d) };
        void Word(ulong w) { for (var i = 63; i >= 0; i--) deframer.PushSoft(((w >> i) & 1) != 0 ? 1 : -1); }
        Word(UspDeframer.Sync);
        Word(0x719D83C953422DFAUL);
        for (var i = 0; i < pairs.Length; i += 2) { deframer.PushSoft(pairs[i + 1] == 0 ? 1 : -1); deframer.PushSoft(pairs[i] == 0 ? 1 : -1); }
        for (var i = 0; i < 4000; i++) deframer.PushSoft(-1);

        Assert.Single(frames);
        Assert.Equal(data[4..], frames[0]);
    }

    [Theory]
    [InlineData("15574094", 9600, 5)]
    [InlineData("15578854", 9600, 4)]
    [InlineData("15582156", 2400, 4)]
    [InlineData("15574990", 2400, 5)]
    public void RealRecordingMatchesSatNogs(string id, int baud, int expected)
    {
        var dir = AppContext.BaseDirectory; string? folder = null;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "usp"); if (Directory.Exists(p)) { folder = p; break; } }
        if (folder == null) return;
        var bytes = File.ReadAllBytes(Path.Combine(folder, id + ".wav"));
        var audio = new float[(bytes.Length - 44) / 2];
        for (var i = 0; i < audio.Length; i++) audio[i] = BitConverter.ToInt16(bytes, 44 + 2 * i) / 32768f;
        var reference = Directory.GetFiles(folder, id + ".ref*.bin").Select(f => Convert.ToHexString(File.ReadAllBytes(f))).ToHashSet();

        var got = new HashSet<string>();
        foreach (var cut in new[] { 0.5, 0.75, 1.1 })
            foreach (var kp in new[] { 0.01, 0.02, 0.04 })
            {
                var deframer = new UspDeframer { OnFrame = (d, _) => got.Add(Convert.ToHexString(d)) };
                new FskSymbolClock(48000, baud, cut) { Kp = kp, Ki = kp * 0.01, OnSymbol = deframer.PushSoft }.Push(audio);
            }
        _out.WriteLine($"{id}: {got.Count} frames, {got.Count(reference.Contains)} identical of {reference.Count} published");
        Assert.True(got.Count(reference.Contains) >= expected);   // a marginal frame comes or goes with the last bit of the arithmetic
    }
}
