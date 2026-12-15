using SDRCrew.Web.Services.Modes;
using Xunit;

namespace SDRCrew.Web.Tests;

public class QpskTests
{
    internal static string Decode(short[] audio, double baud, bool qpsk)
    {
        var d = new PskDecoder(baud, qpsk); var sb = new System.Text.StringBuilder(); d.Text += t => sb.Append(t);
        for (var i = 0; i < audio.Length; i += 800) d.Feed(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
        return sb.ToString();
    }

    internal static short[] AddNoise(short[] a, double snrDbIn2500, int seed)
    {
        // noise power so that signal power / noise power in 2500 Hz = snr
        double p = 0; foreach (var s in a) p += (double)s * s; p /= a.Length; var nPow = p / Math.Pow(10, snrDbIn2500 / 10) * (4000.0 / 2500.0);
        var rnd = new Random(seed); var o = new short[a.Length]; var sd = Math.Sqrt(nPow);
        for (var i = 0; i < a.Length; i++) { var g = Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble()); o[i] = (short)Math.Clamp(a[i] + g * sd, -32768, 32767); }
        return o;
    }

    [Theory]
    [InlineData(31.25, 1500)] [InlineData(62.5, 1000)] [InlineData(125, 2000)] [InlineData(250, 1200)]
    public void QpskCleanSignalDecodes(double baud, double carrier)
    {
        var text = "CQ CQ DE IU2PYG QPSK TEST 73";
        var audio = PskTx.Generate(text + "  ", baud, carrier, true, idleSymbols: (int)(baud * 2), tailSymbols: 64);
        var got = Decode(audio, baud, true);
        Assert.True(got.Contains(text), "got: [" + got + "]");
    }

    [Theory]
    [InlineData(31.25)] [InlineData(125)]
    public void QpskWithNoiseDecodes(double baud)
    {
        var text = "THE QUICK BROWN FOX JUMPS OVER THE LAZY DOG 0123456789";
        var audio = AddNoise(PskTx.Generate(text + "  ", baud, 1500, true, idleSymbols: (int)(baud * 2)), 12, 5);
        var got = Decode(audio, baud, true);
        Assert.Contains("QUICK BROWN FOX JUMPS", got);
    }

    [Fact]
    public void BpskStillDecodesFromTheSharedTransmitter()
    {
        var text = "CQ TEST DE IU2PYG";
        var got = Decode(PskTx.Generate(text + "  ", 31.25, 1400, false, idleSymbols: 64), 31.25, false);
        Assert.Contains(text, got);
    }
}

public class FecViterbiTests
{
    [Theory]
    [InlineData(5, 0x17, 0x19, 8)] [InlineData(7, 0x6d, 0x4f, 4)] [InlineData(13, 0x1D31, 0x15F7, 4)]
    public void DecodesWhatTheEncoderSent(int k, int p1, int p2, int chunk)
    {
        var rnd = new Random(1); var bits = Enumerable.Range(0, 2000).Select(_ => rnd.Next(2)).ToArray();
        var enc = new FecEncoder(k, p1, p2); var vit = new FecViterbi(k, p1, p2); vit.SetChunkSize(chunk); var outBits = new List<int>();
        foreach (var b in bits)
        {
            var o = enc.Encode(b); var c = vit.Decode((byte)((o & 1) != 0 ? 255 : 0), (byte)((o & 2) != 0 ? 255 : 0), out _);
            if (c >= 0) for (var i = chunk - 1; i >= 0; i--) outBits.Add((c >> i) & 1);
        }
        // the decoded stream is the input delayed by the traceback depth
        var best = 0; for (var d = 0; d < 200; d++) { var ok = 0; for (var i = 300; i < 1500; i++) if (i - d >= 0 && i < outBits.Count && outBits[i] == bits[i - d]) ok++; best = Math.Max(best, ok); }
        Assert.True(best > 1190, $"matching bits {best} of 1200");
    }
}

public class QpskVersusFldigi
{
    // our transmitter's audio decoded by the real fldigi (tools/fldigi): proves the transmitter, and with it our receiver, follow the same protocol as fldigi
    [Theory]
    [InlineData(31.25, 72, 1500)] [InlineData(62.5, 73, 1500)] [InlineData(125, 74, 1500)]
    public void FldigiDecodesOurQpsk(double baud, int modem, double carrier)
    {
        var ff = AacRepo.Find("tools", "fldigi", "fldigi.exe"); if (ff == null) return;
        var text = "CQ CQ DE IU2PYG THIS IS A QPSK TEST 73";
        var audio = PskTx.Generate(text + "  ", baud, carrier, true, idleSymbols: (int)(baud * 2), tailSymbols: 96);
        var dir = Path.Combine(Path.GetTempPath(), "qpsk_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var wav = Path.Combine(dir, "a.wav");
            using (var fs = File.Create(wav))
            {
                var bw = new BinaryWriter(fs); var n = audio.Length * 2;
                bw.Write("RIFF"u8.ToArray()); bw.Write(36 + n); bw.Write("WAVEfmt "u8.ToArray()); bw.Write(16); bw.Write((short)1); bw.Write((short)1); bw.Write(8000); bw.Write(16000); bw.Write((short)2); bw.Write((short)16); bw.Write("data"u8.ToArray()); bw.Write(n);
                foreach (var s in audio) bw.Write(s);
            }
            var home = Path.Combine(dir, "home"); Directory.CreateDirectory(home); var outp = Path.Combine(dir, "o.txt");
            var psi = new System.Diagnostics.ProcessStartInfo(ff) { WorkingDirectory = Path.GetDirectoryName(ff)!, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var a in new[] { "--home-dir", home, "--benchmark-modem", modem.ToString(), "--benchmark-frequency", ((int)carrier).ToString(), "--benchmark-afc", "1", "--benchmark-squelch", "1", "--benchmark-squelch-level", "0", "--benchmark-input", wav, "--benchmark-output", outp }) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi)!; _ = p.StandardOutput.ReadToEndAsync(); _ = p.StandardError.ReadToEndAsync();
            Assert.True(p.WaitForExit(60000), "fldigi did not finish");
            var got = File.Exists(outp) ? File.ReadAllText(outp) : "";
            Assert.True(got.Contains("QPSK TEST 73"), "fldigi decoded: [" + got + "]");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
