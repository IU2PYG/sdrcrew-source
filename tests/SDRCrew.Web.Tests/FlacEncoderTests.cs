using System.Diagnostics;
using SDRCrew.Web.Services.Codec;
using Xunit;

namespace SDRCrew.Web.Tests;

public class FlacEncoderTests
{
    private static string? Ffmpeg() { for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent) { var p = Path.Combine(d.FullName, "tools", "ffmpeg", "ffmpeg.exe"); if (File.Exists(p)) return p; } return null; }

    private static byte[] Signal(int frames, int ch, int seed)
    {
        var rnd = new Random(seed); var b = new byte[frames * ch * 2];
        for (var i = 0; i < frames; i++) for (var c = 0; c < ch; c++)
        {
            double v = 9000 * Math.Sin(i * 0.031 * (c + 1)) + 3000 * Math.Sin(i * 0.4) + rnd.Next(-200, 200);
            if (i > frames / 2 && i < frames / 2 + 700) v = 0;                 // silence stretch
            if (i % 5000 == 4999) v = c == 0 ? 32767 : -32768;                // extremes
            var s = (short)Math.Clamp(v, -32768, 32767); b[(i * ch + c) * 2] = (byte)s; b[(i * ch + c) * 2 + 1] = (byte)(s >> 8);
        }
        return b;
    }

    [Theory]
    [InlineData(1, 8000, 4096)] [InlineData(2, 48000, 10000)] [InlineData(2, 48000, 4096 * 3)] [InlineData(1, 44100, 1)] [InlineData(2, 22050, 100)] [InlineData(2, 48000, 0)]
    public void RoundTripsThroughFfmpegDecoder(int ch, int rate, int frames)
    {
        var ff = Ffmpeg(); if (ff == null) return;
        var pcm = Signal(frames, ch, 7); var dir = Path.Combine(Path.GetTempPath(), "flactest_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var flac = Path.Combine(dir, "a.flac");
            using (var fs = File.Create(flac))
            {
                var enc = new FlacEncoder(fs, rate, ch);
                // awkward chunk sizes, including ones that split a sample
                var pos = 0; var step = 1; while (pos < pcm.Length) { var n = Math.Min(step, pcm.Length - pos); enc.Write(pcm, pos, n); pos += n; step = step * 3 + 1; if (step > 9000) step = 1; }
                enc.Finish();
            }
            if (frames == 0) return;
            var psi = new ProcessStartInfo(ff, $"-v error -err_detect crccheck+bitstream+explode -i \"{flac}\" -f s16le \"{Path.Combine(dir, "o.raw")}\" -y") { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!; var err = p.StandardError.ReadToEnd(); p.WaitForExit();
            Assert.True(err.Trim().Length == 0, err);
            Assert.Equal(pcm, File.ReadAllBytes(Path.Combine(dir, "o.raw")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
