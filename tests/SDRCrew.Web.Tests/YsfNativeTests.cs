using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native Yaesu System Fusion receiver: Golay, convolutional code, CRC, FICH, and (where present) a real recording.
public class YsfNativeTests
{
    [Fact] public void Golay24_RoundTripAndCorrectsThreeErrors()
    {
        foreach (var d in new[] { 0, 1, 0x5A5, 0xABC, 0xFFF })
        {
            var w = YsfFec.GolayEncode24(d); Assert.Equal(d, YsfFec.GolayDecode24(w));
            Assert.Equal(d, YsfFec.GolayDecode24(w ^ (1 << 3) ^ (1 << 11) ^ (1 << 20)));
        }
    }

    [Fact] public void ConvolutionalCode_RoundTripWithErrors()
    {
        var rnd = new Random(5); var bits = new byte[100]; for (var i = 0; i < 96; i++) bits[i] = (byte)rnd.Next(2);
        var coded = YsfFec.ConvEncode(bits); coded[10] ^= 1; coded[77] ^= 1; coded[150] ^= 1;
        var dec = YsfFec.ConvDecode(coded, out var cost); Assert.Equal(bits, dec); Assert.Equal(3, cost);
    }

    /// <summary>Builds the 200 FICH bits the way the transmitter does (CRC, four Golay words, convolution, interleave).</summary>
    private static byte[] BuildFrameBits(int fi, int dt, int fn, int ft)
    {
        var f = new byte[6]; f[0] = (byte)((fi << 6) | (1 << 2)); f[1] = (byte)((fn << 3) | ft); f[2] = (byte)dt; f[3] = 0;
        var crc = YsfFec.Crc16(f, 4); f[4] = (byte)(crc >> 8); f[5] = (byte)crc;
        var b0 = (f[0] << 4) | (f[1] >> 4); var b1 = ((f[1] & 0xF) << 8) | f[2]; var b2 = (f[3] << 4) | (f[4] >> 4); var b3 = ((f[4] & 0xF) << 8) | f[5];
        var info = new byte[100]; var at = 0;
        foreach (var b in new[] { b0, b1, b2, b3 }) { var w = YsfFec.GolayEncode24(b); for (var i = 23; i >= 0; i--) info[at++] = (byte)((w >> i) & 1); }
        var coded = YsfFec.ConvEncode(info); var bits = new byte[960];
        for (var i = 0; i < 100; i++) { var n = 40 + YsfFec.Fich[i]; bits[n] = coded[2 * i]; bits[n + 1] = coded[2 * i + 1]; }
        return bits;
    }

    [Fact] public void Fich_EncodeThenDecode()
    {
        var bits = BuildFrameBits(1, 2, 5, 7); bits[60] ^= 1; bits[100] ^= 1;
        var fr = YsfReceiver.DecodeFich(bits, out _); Assert.NotNull(fr);
        Assert.Equal(1, fr!.Fi); Assert.Equal(2, fr.Dt); Assert.Equal(5, fr.Fn); Assert.Equal(7, fr.Ft); Assert.Equal(1, fr.Cm);
    }

    private static string? Find(string rel) { var d = AppContext.BaseDirectory; for (var i = 0; i < 8 && d != null; i++, d = Path.GetDirectoryName(d)) { var f = Path.Combine(d, rel); if (File.Exists(f)) return f; } return null; }

    // The recording (Signal Identification Wiki, discriminator audio of a Yaesu System Fusion transmission, licence not stated) is kept out of the repository:
    // the test only runs where research_notes/samples/ysf/Yaesu_sys_fusion.wav exists.
    [Fact] public void RealRecording_Frames_CallsignsAndVoice()
    {
        var path = Find(Path.Combine("research_notes", "samples", "ysf", "Yaesu_sys_fusion.wav")); if (path == null) return;
        var wr = File.ReadAllBytes(path); var rate = BitConverter.ToInt32(wr, 24); var ch = BitConverter.ToInt16(wr, 22); var n = (wr.Length - 44) / (2 * ch);
        var x = new double[n]; for (var k = 0; k < n; k++) x[k] = BitConverter.ToInt16(wr, 44 + 2 * ch * k);
        var taps = new double[65]; for (var k = 0; k < 65; k++) { var t = k - 32; var h = t == 0 ? 2 * 2800.0 / rate : Math.Sin(2 * Math.PI * 2800.0 / rate * t) / (Math.PI * t); taps[k] = h * (0.54 - 0.46 * Math.Cos(2 * Math.PI * k / 64)); }
        var y = new double[n]; for (var k = 32; k < n - 32; k++) { double a = 0; for (var j = 0; j < 65; j++) a += taps[j] * x[k + j - 32]; y[k] = a; }
        var sps = rate / 4800.0; long best = -1; YsfReceiver? bestRx = null; var bestVoice = 0; var bestRms = 0.0;
        for (var off = 0.0; off < sps; off += 0.5)
        {
            var lv = new List<float>(); for (var p = off + 40; p < n - 40; p += sps) lv.Add((float)y[(int)p]);
            var sc = (float)(2.0 / lv.Average(v => Math.Abs(v))); for (var k = 0; k < lv.Count; k++) lv[k] *= sc;
            var rx = new YsfReceiver(); var voice = 0; double rms = 0; rx.VoiceReceived += v => { voice++; rms = Math.Max(rms, Math.Sqrt(v.Pcm.Select(s => (double)s * s).Average())); };
            rx.Process(lv); if (rx.Frames > best) { best = rx.Frames; bestRx = rx; bestVoice = voice; bestRms = rms; }
        }
        Assert.True(best >= 35); Assert.Equal(0, bestRx!.FichErrors);
        Assert.Equal("N8KDR-TERY", bestRx.Call.Source); Assert.Equal("W8USA", bestRx.Call.Downlink);
        Assert.True(bestVoice >= 170); Assert.True(bestRms > 3000);
    }
}
