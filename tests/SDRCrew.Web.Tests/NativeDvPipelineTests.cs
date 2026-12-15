using SDRCrew.Web.Services.DigitalVoice;
using Xunit;

namespace SDRCrew.Web.Tests;

// The auto-detect pipeline of the Digital Voice tab on real recordings (see TestData/NOTICE.txt): it must report calls and hand on audio.
public class NativeDvPipelineTests
{
    private static (float[] i, float[] q) Load(string name, bool cs16)
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", name)); var n = raw.Length / (cs16 ? 4 : 8); var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k++)
        {
            if (cs16) { i[k] = BitConverter.ToInt16(raw, 4 * k) / 32768f; q[k] = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f; }
            else { i[k] = BitConverter.ToSingle(raw, 8 * k); q[k] = BitConverter.ToSingle(raw, 8 * k + 4); }
        }
        return (i, q);
    }

    private static (List<string> lines, int dmrActivity, int audioSamples, NativeDvPipeline pipe) Run(string file, bool cs16)
    {
        var (i, q) = Load(file, cs16); var lines = new List<string>(); var act = 0; var audio = 0;
        var pipe = new NativeDvPipeline(lines.Add, (_, _, _) => act++, p => audio += p.Length);
        for (var k = 0; k < i.Length; k += 4800) { var c = Math.Min(4800, i.Length - k); pipe.Process(i.AsSpan(k, c), q.AsSpan(k, c)); }
        return (lines, act, audio, pipe);
    }

    [Fact] public void Dmr_DirectMode_ReportsCallAndAudio()
    {
        var (_, act, audio, pipe) = Run("dmr_direct_keyup_48k.cs16", true);
        Assert.True(pipe.DmrFrames > 0); Assert.True(act > 0); Assert.True(audio >= 8000 / 4);
    }

    [Fact] public void Nxdn_Recording_ReportsCallAndAudio()
    {
        var (lines, _, audio, pipe) = Run("nxdn96_voice_48k.cs16", true);
        Assert.True(pipe.NxdnFrames > 50); Assert.Contains(lines, l => l.StartsWith("NXDN")); Assert.True(audio > 8000);
    }

    [Fact] public void P25_ControlChannel_ReportsNetwork()
    {
        var (lines, _, _, pipe) = Run("p25_cc_a_48k.cf32", false);
        Assert.True(pipe.P25Frames > 10); Assert.Contains(lines, l => l.StartsWith("P25 NAC 164"));
    }

    [Fact] public void Event_lines_per_recording()
    {
        if (Environment.GetEnvironmentVariable("DV_LINES") != "1") return;
        foreach (var (f, cs) in new[] { ("dmr_direct_keyup_48k.cs16", true), ("dmr_direct_ptt2_48k.cs16", true), ("dmr_t3_cc_48k.cf32", false), ("dmr_voice_term_48k.cf32", false), ("nxdn96_voice_48k.cs16", true), ("p25_cc_a_48k.cf32", false) })
        {
            var (lines, act, _, _) = Run(f, cs);
            Console.WriteLine($"## {f}: {lines.Count} event lines, {act} DMR activity calls");
            foreach (var l in lines.GroupBy(x => x).OrderByDescending(g => g.Count()).Take(8)) Console.WriteLine($"   x{l.Count()} {l.Key}");
        }
        // noise only
        var rnd = new Random(5); var n = 48000 * 20; var i = new float[n]; var q = new float[n]; for (var k = 0; k < n; k++) { i[k] = (float)(rnd.NextDouble() - 0.5) * 0.2f; q[k] = (float)(rnd.NextDouble() - 0.5) * 0.2f; }
        var nl = new List<string>(); var pipe = new NativeDvPipeline(nl.Add, (_, _, _) => { }, _ => { });
        for (var k = 0; k < n; k += 4800) pipe.Process(i.AsSpan(k, 4800), q.AsSpan(k, 4800));
        Console.WriteLine($"## 20 s of noise: {nl.Count} event lines"); foreach (var l in nl.Take(5)) Console.WriteLine("   " + l);
    }

    [Fact] public void Dmr_with_a_tuning_offset()
    {
        if (Environment.GetEnvironmentVariable("DV_LINES") != "1") return;
        foreach (var file in new[] { "dmr_direct_keyup_48k.cs16", "dmr_direct_ptt2_48k.cs16" })
        {
            var (i0, q0) = Load(file, true);
            foreach (var off in new[] { 0.0, 500, 1000, 1500, 2000, 2500, 3000, 3500, 4000, 5000, -1500, -3000, -4000 })
            {
                var i = new float[i0.Length]; var q = new float[i0.Length];
                for (var k = 0; k < i0.Length; k++) { var ph = 2 * Math.PI * off * k / 48000.0; var c = (float)Math.Cos(ph); var s2 = (float)Math.Sin(ph); i[k] = i0[k] * c - q0[k] * s2; q[k] = i0[k] * s2 + q0[k] * c; }
                var act = 0; var pipe = new NativeDvPipeline(_ => { }, (_, _, _) => act++, _ => { });
                for (var k = 0; k < i.Length; k += 4800) { var n = Math.Min(4800, i.Length - k); pipe.Process(i.AsSpan(k, n), q.AsSpan(k, n)); }
                Console.WriteLine($"## {file} offset {off:+0;-0} Hz: DMR frames {pipe.DmrFrames}, call reports {act}");
            }
        }
    }

    [Fact] public void All_protocols_with_a_tuning_offset()
    {
        if (Environment.GetEnvironmentVariable("DV_LINES") != "1") return;
        foreach (var (file, cs) in new[] { ("p25_cc_a_48k.cf32", false), ("nxdn96_voice_48k.cs16", true), ("nxdn48_voice_48k.cs16", true), ("dmr_voice_term_48k.cf32", false) })
        {
            var (i0, q0) = Load(file, cs); var line = $"## {file}:";
            foreach (var off in new[] { 0.0, 1000, 2000, 3000, 4000, -2000, -4000 })
            {
                var i = new float[i0.Length]; var q = new float[i0.Length];
                for (var k = 0; k < i0.Length; k++) { var ph = 2 * Math.PI * off * k / 48000.0; var c = (float)Math.Cos(ph); var s2 = (float)Math.Sin(ph); i[k] = i0[k] * c - q0[k] * s2; q[k] = i0[k] * s2 + q0[k] * c; }
                var pipe = new NativeDvPipeline(_ => { }, (_, _, _) => { }, _ => { });
                for (var k = 0; k < i.Length; k += 4800) { var n = Math.Min(4800, i.Length - k); pipe.Process(i.AsSpan(k, n), q.AsSpan(k, n)); }
                line += $" [{off:+0;-0}: dmr {pipe.DmrFrames} p25 {pipe.P25Frames} nxdn {pipe.NxdnFrames}]";
            }
            Console.WriteLine(line);
        }
    }

    [Fact] public void Frame_counters_on_noise()
    {
        if (Environment.GetEnvironmentVariable("DV_LINES") != "1") return;
        foreach (var amp in new[] { 0.05f, 0.5f })
        {
            var rnd = new Random(7); var n = 48000 * 60; var i = new float[n]; var q = new float[n];
            for (var k = 0; k < n; k++) { i[k] = (float)(rnd.NextDouble() - 0.5) * amp; q[k] = (float)(rnd.NextDouble() - 0.5) * amp; }
            var pipe = new NativeDvPipeline(_ => { }, (_, _, _) => { }, _ => { });
            for (var k = 0; k < n; k += 4800) pipe.Process(i.AsSpan(k, 4800), q.AsSpan(k, 4800));
            Console.WriteLine($"## 60 s of noise amp {amp}: dmr {pipe.DmrFrames} p25 {pipe.P25Frames} nxdn {pipe.NxdnFrames} ysf {pipe.YsfFrames} dstar {pipe.DStarFrames} m17 {pipe.M17Frames}");
        }
    }
}
