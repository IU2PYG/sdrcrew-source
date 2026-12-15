using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class IqRecorderCompressTests
{
    private readonly ITestOutputHelper _out; public IqRecorderCompressTests(ITestOutputHelper o) { _out = o; }

    private static byte[] Noise(int bytes, double sigma)
    {
        var r = new Random(3); var d = new byte[bytes];
        for (var i = 0; i < bytes; i++)
            d[i] = (byte)Math.Clamp(Math.Round(127.5 + sigma * Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble())), 0, 255);
        return d;
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(20.0)]
    public void CompressedRecordingRestoresTheSameSamples(double sigma)
    {
        var dir = Directory.CreateTempSubdirectory("iqrec").FullName;
        try
        {
            var data = Noise(8_000_000, sigma);
            using var rec = new IqRecorder { Compress = true };
            var path = rec.Start(dir, 100_000_000, 2_048_000);
            for (var i = 0; i < data.Length; i += 262144) { rec.Write(data.AsSpan(i, Math.Min(262144, data.Length - i)).ToArray(), Math.Min(262144, data.Length - i)); System.Threading.Thread.Sleep(2); }
            rec.Stop();
            Assert.Null(rec.Error); Assert.Equal(0, rec.DroppedBytes);
            Assert.EndsWith("_IQ.wav.sbr", path); Assert.True(IqCompressor.IsCompressed(path));
            var wav = Path.Combine(dir, "out.wav"); IqCompressor.Decompress(path, wav);
            var b = File.ReadAllBytes(wav);
            Assert.Equal(216 + data.Length, b.Length);
            Assert.Equal(data.Length, BitConverter.ToInt32(b, 212));
            Assert.True(b.AsSpan(216).SequenceEqual(data));
            _out.WriteLine($"noise sigma {sigma} LSB: {new FileInfo(path).Length * 100.0 / data.Length:0}% of the size");

            // cut off as after a crash: what is there comes back, with matching sizes
            var cut = Path.Combine(dir, "cut_IQ.wav.sbr"); File.WriteAllBytes(cut, File.ReadAllBytes(path).Take((int)(new FileInfo(path).Length / 2)).ToArray());
            var wav2 = Path.Combine(dir, "cut.wav"); IqCompressor.Decompress(cut, wav2);
            var c = File.ReadAllBytes(wav2);
            _out.WriteLine($"half file gives {(c.Length - 216) * 100.0 / data.Length:0}% of the samples");
            Assert.InRange(c.Length - 216, data.Length / 5, data.Length - 2);
            Assert.Equal(c.Length - 216, BitConverter.ToInt32(c, 212));
            Assert.True(c.AsSpan(216).SequenceEqual(data.AsSpan(0, c.Length - 216)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CompressionKeepsUpWithTheDongle()
    {
        var data = Noise(20_000_000, 8);                                  // 5 s at 2.048 MS/s
        var w = System.Diagnostics.Stopwatch.StartNew();
        using (var br = new System.IO.Compression.BrotliStream(Stream.Null, System.IO.Compression.CompressionLevel.Fastest))
            for (var i = 0; i < data.Length; i += 65536) br.Write(data, i, Math.Min(65536, data.Length - i));
        _out.WriteLine($"{data.Length / 1e6 / w.Elapsed.TotalSeconds:0} MB/s (needed: about 4)");
        Assert.True(w.Elapsed.TotalSeconds < 2.5);
    }
}
