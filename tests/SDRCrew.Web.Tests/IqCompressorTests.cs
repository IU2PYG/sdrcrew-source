using System;
using System.IO;
using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests;

public class IqCompressorTests
{
    [Fact]
    public void Round_trip_is_identical_and_silence_shrinks()
    {
        var d = Path.Combine(Path.GetTempPath(), "iqc_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d);
        try
        {
            var src = Path.Combine(d, "a_IQ.wav"); var b = new byte[3_000_000]; Array.Fill(b, (byte)127); new Random(1).NextBytes(b.AsSpan(0, 200_000)); File.WriteAllBytes(src, b);
            var z = src + IqCompressor.Extension; var n = IqCompressor.Compress(src, z);
            Assert.True(IqCompressor.IsCompressed(z)); Assert.False(IqCompressor.IsCompressed(src)); Assert.True(n < b.Length / 5);
            var back = Path.Combine(d, "back.wav"); IqCompressor.Decompress(z, back); Assert.Equal(b, File.ReadAllBytes(back));
            var p = IqCompressor.PrepareForPlayback(z); Assert.Equal(b.Length, new FileInfo(p).Length); File.Delete(p);
            Assert.Equal(src, IqCompressor.PrepareForPlayback(src));
        }
        finally { Directory.Delete(d, true); }
    }

    [Fact]
    public void Foreign_and_truncated_files_are_refused()
    {
        var d = Path.Combine(Path.GetTempPath(), "iqc_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d);
        try
        {
            var f = Path.Combine(d, "x.sbr"); File.WriteAllBytes(f, new byte[100]);
            Assert.Throws<InvalidDataException>(() => IqCompressor.Decompress(f, Path.Combine(d, "o")));
            var src = Path.Combine(d, "s.wav"); File.WriteAllBytes(src, new byte[1_000_000]); var z = src + ".sbr"; IqCompressor.Compress(src, z);
            var cut = File.ReadAllBytes(z); File.WriteAllBytes(z, cut[..(cut.Length / 2 + 8)]);
            Assert.ThrowsAny<Exception>(() => IqCompressor.Decompress(z, Path.Combine(d, "o2")));
        }
        finally { Directory.Delete(d, true); }
    }
}
