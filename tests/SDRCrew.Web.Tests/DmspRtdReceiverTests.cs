using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DmspRtdReceiverTests
{
    /// <summary>Our own transmitter: 1.024 Msym/s BPSK with a root-raised-cosine pulse (0.5) at 4 MS/s, carrier offset and a little noise, 16-bit I/Q.</summary>
    private static (byte[] Iq, List<byte[]> Frames) Transmit(int frames, double carrierHz, double noise, int seed)
    {
        var rnd = new Random(seed); var bits = new List<byte>(); var sent = new List<byte[]>();
        for (var f = 0; f < frames; f++)
        {
            var fb = new byte[150]; for (var i = 0; i < 13; i++) fb[i] = (byte)((0x159F >> (12 - i)) & 1);
            for (var i = 13; i < 150; i++) fb[i] = (byte)rnd.Next(2);
            bits.AddRange(fb);
            var packed = new byte[19]; for (var k = 0; k < 150; k++) if (fb[k] != 0) packed[k >> 3] |= (byte)(0x80 >> (k & 7));
            packed[18] >>= 2; sent.Add(packed);
        }
        const double fs = 4e6, baud = 1.024e6; var n = (int)(bits.Count * fs / baud) + 100; var iq = new byte[n * 4];
        for (var s = 0; s < n; s++)
        {
            var t = s * baud / fs; var k0 = (int)Math.Floor(t); double v = 0;
            for (var k = Math.Max(0, k0 - 6); k <= Math.Min(bits.Count - 1, k0 + 6); k++) v += (bits[k] == 0 ? -1 : 1) * BpskIq.Rrc(t - k, 0.5);
            var ph = 2 * Math.PI * carrierHz * s / fs; var a = 6000 * v;
            var re = a * Math.Cos(ph) + noise * (rnd.NextDouble() - 0.5) * 2; var im = a * Math.Sin(ph) + noise * (rnd.NextDouble() - 0.5) * 2;
            BitConverter.GetBytes((short)Math.Clamp(re, -32768, 32767)).CopyTo(iq, 4 * s); BitConverter.GetBytes((short)Math.Clamp(im, -32768, 32767)).CopyTo(iq, 4 * s + 2);
        }
        return (iq, sent);
    }

    [Fact]
    public void Baseband_of_our_own_transmitter_gives_the_frames_back()
    {
        var (iq, sent) = Transmit(3000, 180_000, 2500, 5);
        var path = Path.Combine(Path.GetTempPath(), "dmsp_test_" + Guid.NewGuid().ToString("N") + ".frm");
        try
        {
            using var ms = new MemoryStream(iq);
            var r = DmspRtdReceiver.DecodeFile(ms, 4e6, path, wavHeader: false, segSec: 0.5);
            var got = File.ReadAllBytes(path); var have = new HashSet<string>();
            for (var i = 0; i + 19 <= got.Length; i += 19) have.Add(Convert.ToHexString(got, i, 19));
            var ok = sent.Count(f => have.Contains(Convert.ToHexString(f)));
            Assert.True(ok >= sent.Count * 0.9, $"{ok} of {sent.Count} frames recovered");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Deframe_needs_a_second_marker_one_frame_away()
    {
        var bits = new byte[1000]; var rnd = new Random(1);
        for (var i = 0; i < bits.Length; i++) bits[i] = (byte)rnd.Next(2);
        void Put(int p) { for (var i = 0; i < 13; i++) bits[p + i] = (byte)((0x159F >> (12 - i)) & 1); }
        Put(100); Put(250); Put(400); Put(700); Put(850); // 100, 250, 400 chain; 700 and 850 are only a pair
        var frames = DmspRtdReceiver.Deframe(bits, out var first);
        Assert.Equal(100, first);
        Assert.Equal(3, frames.Count);
        Assert.All(frames, f => { Assert.Equal(19, f.Length); Assert.Equal(0xAC, f[0]); });
    }
}
