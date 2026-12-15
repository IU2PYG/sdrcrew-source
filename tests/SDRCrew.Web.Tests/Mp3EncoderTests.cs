using System.Diagnostics;
using SDRCrew.Web.Services.Codec;
using Xunit;

namespace SDRCrew.Web.Tests;

public class Mp3EncoderTests
{
    private static string? Ffmpeg() => AacRepo.Find("tools", "ffmpeg", "ffmpeg.exe");

    private static short[] Signal(int frames, int ch, int rate)
    {
        var rnd = new Random(3); var s = new short[frames * ch];
        for (var i = 0; i < frames; i++)
            for (var c = 0; c < ch; c++)
            {
                var t = i / (double)rate;
                var v = 6000 * Math.Sin(2 * Math.PI * (330 + 110 * c) * t) + 3000 * Math.Sin(2 * Math.PI * 1760 * t) * Math.Sin(2 * Math.PI * 3 * t) + 1500 * Math.Sin(2 * Math.PI * 5200 * t) + rnd.Next(-300, 300);
                s[i * ch + c] = (short)v;
            }
        return s;
    }

    [Theory]
    [InlineData(44100, 2, 128)] [InlineData(48000, 2, 192)] [InlineData(48000, 1, 128)] [InlineData(22050, 1, 64)] [InlineData(32000, 2, 128)] [InlineData(8000, 1, 32)]
    public void EncodedFileDecodesBackInFfmpeg(int rate, int ch, int kbps)
    {
        var ff = Ffmpeg(); if (ff == null) return;
        var frames = rate * 4; var pcm = Signal(frames, ch, rate); var bytes = new byte[pcm.Length * 2]; Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
        var dir = Path.Combine(Path.GetTempPath(), "mp3test_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var mp3 = Path.Combine(dir, "a.mp3");
            using (var fs = File.Create(mp3))
            {
                var enc = new Mp3Encoder(fs, rate, ch, kbps);
                for (var p = 0; p < bytes.Length; p += 1999) enc.Write(bytes, p, Math.Min(1999, bytes.Length - p));   // odd chunk size on purpose
                enc.Finish();
            }
            var raw = Path.Combine(dir, "o.raw");
            var psi = new ProcessStartInfo(ff, $"-v error -y -i \"{mp3}\" -f s16le \"{raw}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            using (var p = Process.Start(psi)!) { var err = p.StandardError.ReadToEnd(); p.WaitForExit(); Assert.True(err.Trim().Length == 0, err); }
            var o = File.ReadAllBytes(raw); var dec = new short[o.Length / 2]; Buffer.BlockCopy(o, 0, dec, 0, o.Length);
            // the decoder output starts after the encoder + decoder delay (1105 samples for the usual layout): find it
            var best = -999.0; var bestLag = 0;
            for (var lag = 0; lag < 3000; lag++)
            {
                double s = 0, e = 0; var n = Math.Min(rate * ch, pcm.Length - 20000);
                for (var i = 10000; i < 10000 + n; i += 7) { var j = i + lag * ch; if (j >= dec.Length) break; s += (double)pcm[i] * pcm[i]; e += (double)(dec[j] - pcm[i]) * (dec[j] - pcm[i]); }
                var snr = 10 * Math.Log10(s / Math.Max(e, 1)); if (snr > best) { best = snr; bestLag = lag; }
            }
            Console.Error.WriteLine($"{rate} Hz {ch} ch {kbps} kbps: SNR {best:0.0} dB lag {bestLag}, {new FileInfo(mp3).Length} bytes");
            Assert.True(best > 18, $"SNR {best:0.0} dB at lag {bestLag}");
            Assert.InRange(new FileInfo(mp3).Length, (long)(kbps * 125.0 * 4 * 0.9), (long)(kbps * 125.0 * 4 * 1.15));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
