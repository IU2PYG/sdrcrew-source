using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SDRCrew.Web.Services.Modes;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class OliviaNativeTests
{
    private readonly ITestOutputHelper _out;
    public OliviaNativeTests(ITestOutputHelper o) { _out = o; }
    private const string Text = "CQ CQ CQ DE IU2PYG IU2PYG PSE K. THE QUICK BROWN FOX JUMPS OVER THE LAZY DOG 0123456789";

    internal static string RunNative(OliviaParams p, float[] x, double centre, double threshold = 5.0)
    {
        var rx = new OliviaReceiver(p, centre) { SyncThreshold = threshold }; var sb = new StringBuilder();
        void Drain() { while (rx.TryGetChar(out var c)) if (c > 7 && c < 127) sb.Append((char)c); else if (c == 13) sb.Append('\n'); }
        for (var i = 0; i < x.Length; i += 1024) { rx.Process(x.Skip(i).Take(1024).Select(v => (double)v).ToArray()); Drain(); }
        rx.Flush(); Drain();
        return sb.ToString();
    }

    private static int Errors(string text, string truth)
    {
        var a = new string(text.Where(c => c >= 32 && c < 127).ToArray()); var b = truth; var best = b.Length;
        var prev = new int[b.Length + 1]; var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = 0;
            for (var j = 1; j <= b.Length; j++) cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            best = Math.Min(best, cur[b.Length]); (prev, cur) = (cur, prev);
        }
        return best;
    }

    [Fact]
    public void Noiseless_round_trip()
    {
        foreach (var id in new[] { "olivia8-500", "olivia16-500", "olivia32-1000", "contestia8-250", "contestia16-500" })
        {
            var p = OliviaParams.Find(id)!; var x = OliviaTransmitter.Generate(p, Text, 1500);
            var sw = System.Diagnostics.Stopwatch.StartNew(); var text = RunNative(p, x, 1500);
            _out.WriteLine($"{id}: {sw.Elapsed.TotalSeconds:0.0} s: {text.Replace((char)10, (char)124)}");
            Assert.True(Errors(text, p.Contestia ? Text : Text) <= 3, id);
        }
    }

    [Fact]
    public void Fldigi_reads_our_transmitter()
    {
        if (Js8NativeTests.RepoFile("tools", "fldigi", "fldigi.exe") == null) return;
        foreach (var id in new[] { "olivia8-500", "olivia32-1000", "contestia8-250", "contestia16-500" })
        {
            var p = OliviaParams.Find(id)!; var x = OliviaTransmitter.Generate(p, Text, 1500);
            var theirs = MfskNativeTests.RunFldigi(x, p.FldigiModem, 1500); _out.WriteLine($"{id} fldigi: {theirs.Replace((char)10, (char)124)}");
            Assert.True(Errors(theirs, Text) <= 3, id + ": " + theirs);
        }
    }

    [Fact]
    public void Weak_signals_against_fldigi()
    {
        if (Environment.GetEnvironmentVariable("OLIVIA_HEAVY") != "1") return;
        var id = Environment.GetEnvironmentVariable("OLIVIA_ID") ?? "olivia8-500"; var p = OliviaParams.Find(id)!;
        var clean = OliviaTransmitter.Generate(p, Text, 1500);
        foreach (var snr in (Environment.GetEnvironmentVariable("OLIVIA_SNR") ?? "-8,-10,-12,-14").Split(',').Select(double.Parse))
        {
            int en = 0, ef = 0; const int Runs = 4;
            for (var seed = 1; seed <= Runs; seed++)
            {
                var x = MfskNativeTests.AddNoise(clean, snr, 8000, seed, 2500);
                en += Errors(RunNative(p, x, 1500), Text); ef += Errors(MfskNativeTests.RunFldigi(x, p.FldigiModem, 1500), Text);
            }
            _out.WriteLine($"{id} SNR {snr} dB (2500 Hz): errors native {en}, fldigi {ef} (over {Runs} runs of {Text.Length} characters)");
        }
    }

    [Fact]
    public void Streaming_decoder_finds_the_band_and_reads_the_text()
    {
        foreach (var (id, centre, snr) in new[] { ("olivia8-500", 1420.0, -2.0), ("olivia16-500", 1580.0, -2.0), ("olivia32-1000", 1500.0, 0.0), ("contestia8-250", 1250.0, -2.0), ("olivia4-250", 1700.0, -2.0) })
        {
            var p = OliviaParams.Find(id)!; var x = OliviaTransmitter.Generate(p, Text, centre);
            var noisy = MfskNativeTests.AddNoise(x, snr, 8000, 5, 2500); var peak = noisy.Max(Math.Abs);
            var pcm = noisy.Select(v => (short)Math.Clamp(v / peak * 12000, -32768, 32767)).ToList(); pcm.AddRange(new short[8000 * 25]);
            var dec = new OliviaDecoder(p); var sb = new StringBuilder(); dec.Text += t => sb.Append(t); string info = ""; dec.Info += i => info = i;
            var arr = pcm.ToArray(); for (var i = 0; i < arr.Length; i += 1000) dec.Feed(arr.AsSpan(i, Math.Min(1000, arr.Length - i)));
            _out.WriteLine($"{id} @ {centre}: [{info}] {sb.ToString().Replace((char)10, (char)124)}");
            Assert.True(Errors(sb.ToString(), Text) <= 8, $"{id}: {Errors(sb.ToString(), Text)} errors");
        }
    }
}
