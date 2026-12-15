using SDRCrew.Web.Services.Codec;
using SDRCrew.Web.Services.Modes;
using Xunit;

namespace SDRCrew.Web.Tests;

public class IfkTests
{
    internal static short[] To8k(float[] x, int rate, double gain = 12000)
    {
        var y = rate == 8000 ? x : new PcmResampler(rate, 8000).Process(x);
        return y.Select(v => (short)Math.Clamp(v * gain, -32768, 32767)).ToArray();
    }

    internal static string Run(IfkParams p, short[] audio)
    {
        var d = new IfkDecoder(p); var sb = new System.Text.StringBuilder(); d.Text += t => sb.Append(t);
        for (var i = 0; i < audio.Length; i += 800) d.Feed(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
        return sb.ToString();
    }

    [Theory]
    [InlineData("domino16")] [InlineData("domino11")] [InlineData("domino8")] [InlineData("domino22")] [InlineData("domino4")] [InlineData("domino44")]
    [InlineData("thor16")] [InlineData("thor11")] [InlineData("thor8")] [InlineData("thor22")] [InlineData("thor4")] [InlineData("thor25x4")] [InlineData("thor50x1")] [InlineData("thor50x2")] [InlineData("thor100")]
    public void CleanSignalDecodes(string id)
    {
        var p = IfkParams.Find(id)!; var text = "CQ CQ DE IU2PYG TEST 73 THE QUICK BROWN FOX";
        var audio = To8k(IfkTx.Generate(p, text, 1500, idleChars: Math.Max(10, (int)(8.0 * p.SampleRate / p.SymLen / 2))), p.SampleRate);
        var got = Run(p, audio);
        Assert.True(got.Contains("QUICK BROWN") || got.Contains("IU2PYG"), $"{id}: [{got}]");
    }
}

public class IfkVersusFldigi
{
    internal static string RunFldigi(string ff, short[] audio, int rate, int modem, int freq, int afc = 1, int squelch = 1)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ifk_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var wav = Path.Combine(dir, "a.wav");
            using (var fs = File.Create(wav))
            {
                var bw = new BinaryWriter(fs); var n = audio.Length * 2;
                bw.Write("RIFF"u8.ToArray()); bw.Write(36 + n); bw.Write("WAVEfmt "u8.ToArray()); bw.Write(16); bw.Write((short)1); bw.Write((short)1); bw.Write(rate); bw.Write(rate * 2); bw.Write((short)2); bw.Write((short)16); bw.Write("data"u8.ToArray()); bw.Write(n);
                foreach (var s in audio) bw.Write(s);
            }
            var home = Path.Combine(dir, "home"); Directory.CreateDirectory(home); var outp = Path.Combine(dir, "o.txt");
            var psi = new System.Diagnostics.ProcessStartInfo(ff) { WorkingDirectory = Path.GetDirectoryName(ff)!, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var a in new[] { "--home-dir", home, "--benchmark-modem", modem.ToString(), "--benchmark-frequency", freq.ToString(), "--benchmark-afc", afc.ToString(), "--benchmark-squelch", squelch.ToString(), "--benchmark-squelch-level", "0", "--benchmark-input", wav, "--benchmark-output", outp }) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi)!; _ = p.StandardOutput.ReadToEndAsync(); _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(90000)) { try { p.Kill(true); } catch { } return ""; }
            return File.Exists(outp) ? File.ReadAllText(outp, System.Text.Encoding.Latin1) : "";
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Theory]
    [InlineData("domino16", 28)] [InlineData("thor16", 122)] [InlineData("thor11", 121)] [InlineData("thor8", 120)] [InlineData("thor25x4", 128)] [InlineData("thor50x1", 129)] [InlineData("thor50x2", 130)] [InlineData("thor100", 131)]
    public void FldigiDecodesOurSignal(string id, int modem)
    {
        var ff = AacRepo.Find("tools", "fldigi", "fldigi.exe"); if (ff == null) return;
        var p = IfkParams.Find(id)!; var text = "CQ CQ DE IU2PYG THIS IS A TEST 73";
        var f = IfkTx.Generate(p, text, 1500, idleChars: 8); var audio = f.Select(v => (short)(v * 12000)).ToArray();
        var found = "";
        // fldigi's DominoEX wants its frequency about 500 Hz above the middle of the tones (THOR wants it at the middle), as already seen on real recordings
        foreach (var freq in new[] { 1500, 2000, 2200, (int)(1500 + p.Bandwidth / 2) })
        {
            var got = RunFldigi(ff, audio, p.SampleRate, modem, freq);
            if (got.Contains("THIS IS A TEST")) { found = $"{freq}"; break; }
        }
        Assert.True(found != "", "fldigi did not decode our " + id);
    }

    [Fact]
    public void FastThorSymbolsMatch()
    {
        if (Environment.GetEnvironmentVariable("IFK_EXPLORE") == null) return;
        var p = IfkParams.Find(Environment.GetEnvironmentVariable("IFK_ID") ?? "thor50x1")!; var log = new List<int>();
        var audio = IfkTests.To8k(IfkTx.Generate(p, "CQ CQ DE IU2PYG THIS IS A TEST 73", 1500, idleChars: 200, symbolLog: log), 8000);
        var rx = new IfkReceiver(p); rx.Frequency = 1500; var got = new List<int>(); var prev = 0;
        rx.Symbol += (curr, prev1, sb) => { var fd = (double)(curr - prev1) / p.Doubled / 5; var c = (int)Math.Floor(fd + .5) - 2; if (c < 0) c += 18; got.Add(c); };
        foreach (var s in audio) rx.Feed(s);
        var best = 0; var bestOff = 0;
        for (var off = -5; off < 40; off++) { var ok = 0; for (var i = 300; i < log.Count - 10; i++) { var j = i + off; if (j >= 0 && j < got.Count && got[j] == log[i]) ok++; } if (ok > best) { best = ok; bestOff = off; } }
        // where does the match break down?
        var bad = new List<int>(); for (var i = 300; i < log.Count - 10; i++) { var j = i + bestOff; if (j < got.Count && got[j] != log[i]) bad.Add(i); }
        Assert.Fail($"tx symbols {log.Count}, rx symbols {got.Count}, best {best} at offset {bestOff}; first mismatches at {string.Join(",", bad.Take(15))} of {bad.Count}");
    }


    [Fact]
    public void ThorLockInfo()
    {
        if (Environment.GetEnvironmentVariable("IFK_EXPLORE") == null) return;
        var p = IfkParams.Find(Environment.GetEnvironmentVariable("IFK_ID") ?? "thor100")!; var audio = IfkTests.To8k(IfkTx.Generate(p, "CQ CQ DE IU2PYG THIS IS A TEST 73", 1500, idleChars: 60), 8000);
        var d = new IfkDecoder(p); var info = new List<string>(); d.Info += i => info.Add(i);
        for (var i = 0; i < audio.Length; i += 800) d.Feed(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
        Assert.Fail("info: " + string.Join(" | ", info));
    }

    [Fact]
    public void FastThorTextLayerOnPerfectSymbols()
    {
        if (Environment.GetEnvironmentVariable("IFK_EXPLORE") == null) return;
        var res = new List<string>();
        foreach (var id in new[] { "thor16", "thor25x4", "thor50x1" })
        {
            var p = IfkParams.Find(id)!; var log = new List<int>(); IfkTx.Generate(p, "CQ CQ DE IU2PYG THIS IS A TEST 73", 1500, idleChars: 200, symbolLog: log);
            var layer = new IfkTextThor(p.InterleaveDepth, p.K15); var sb = new System.Text.StringBuilder(); layer.Char += ch => sb.Append(ch); layer.Score = 1;
            // the receiver turns tone steps into 0..15: here the transmitted symbols are those already
            foreach (var sym in log) layer.Nibble(sym, false);
            res.Add(id + "=[" + sb + "]");
        }
        Assert.Fail(string.Join(" ", res));
    }

    // which fldigi modem number is which fast THOR: try them all with our transmitter
    [Fact]
    public void FindFastThorModemIds()
    {
        var ff = AacRepo.Find("tools", "fldigi", "fldigi.exe"); if (ff == null || Environment.GetEnvironmentVariable("IFK_EXPLORE") == null) return;
        var res = new List<string>();
        foreach (var id in new[] { "thor25x4", "thor50x1", "thor50x2", "thor100" })
        {
            var p = IfkParams.Find(id)!; var audio = IfkTx.Generate(p, "CQ CQ DE IU2PYG THIS IS A TEST 73", 1500, idleChars: 20).Select(v => (short)(v * 12000)).ToArray();
            var hits = new List<int>();
            var theirs = RunFldigi(ff, audio, 8000, id switch { "thor25x4" => 128, "thor50x1" => 129, "thor50x2" => 130, _ => 131 }, 1500);
            res.Add(id + " fldigi=[" + theirs.Replace((char)10, (char)32) + "] ours=[" + IfkTests.Run(p, audio) + "]");
        }
        Assert.Fail(string.Join(" ", res));
    }
}
