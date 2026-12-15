using SDRCrew.Web.Services.Aac.Usac;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class UsacDecoderTests
{
    private readonly ITestOutputHelper _out;
    public UsacDecoderTests(ITestOutputHelper o) { _out = o; }

    private static string? Dir()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "xheaac"); if (Directory.Exists(p)) return p; }
        return null;
    }

    private static short[] ReadWav(string path) { var b = File.ReadAllBytes(path); var s = new short[(b.Length - 44) / 2]; Buffer.BlockCopy(b, 44, s, 0, s.Length * 2); return s; }

    [Fact]
    public void Crn1_decodes_end_to_end_like_libxaac()
    {
        var d = Dir(); if (d == null || !File.Exists(Path.Combine(d, "crn1.raw")) || !File.Exists(Path.Combine(d, "crn1_ref.wav"))) return;
        var st = UsacSbrTestData.Load(Path.Combine(d, "crn1.raw"), Path.Combine(d, "crn1.meta"))!;
        var dec = new UsacDecoder(st.Config, st.OutputRate); var reference = ReadWav(Path.Combine(d, "crn1_ref.wav"));
        double worst = 0, sum = 0; var n = 0;
        for (var a = 0; a < st.AccessUnits.Count; a++)
        {
            var o = dec.DecodeAccessUnit(st.AccessUnits[a]); if (a == 0 || (a + 1) * o.Length > reference.Length) continue;
            double e = 0, r = 0; for (var i = 0; i < o.Length; i++) { var rv = (double)reference[a * o.Length + i]; var dv = Math.Round(o[i]) - rv; e += dv * dv; r += rv * rv; }
            if (r < 1e6) continue; var rel = Math.Sqrt(e / r); worst = Math.Max(worst, rel); sum += rel; n++;
        }
        _out.WriteLine($"crn1: {n} access units compared, worst relative RMS error {worst:0.0e+0}, mean {sum / Math.Max(1, n):0.0e+0}, decoder errors {dec.Errors} {dec.LastError}");
        Assert.True(n > 100 && worst < 1e-2 && dec.Errors == 0);
    }

    [Fact]
    public void Crn1_whole_recording_from_the_receiver_decodes_like_libxaac()
    {
        var d = Dir(); if (d == null || !File.Exists(Path.Combine(d, "crn1_full.raw")) || !File.Exists(Path.Combine(d, "crn1_full_ref.wav"))) return;
        var st = UsacSbrTestData.Load(Path.Combine(d, "crn1_full.raw"), Path.Combine(d, "crn1_full.meta"))!;
        var dec = new UsacDecoder(st.Config, st.OutputRate); var reference = ReadWav(Path.Combine(d, "crn1_full_ref.wav"));
        double worst = 0, sum = 0; var n = 0;
        for (var a = 0; a < st.AccessUnits.Count; a++)
        {
            var o = dec.DecodeAccessUnit(st.AccessUnits[a]); if (a == 0 || (a + 1) * o.Length > reference.Length) continue;
            double e = 0, r = 0; for (var i = 0; i < o.Length; i++) { var rv = (double)reference[a * o.Length + i]; var dv = Math.Round(o[i]) - rv; e += dv * dv; r += rv * rv; }
            if (r < 1e6) continue; var rel = Math.Sqrt(e / r); worst = Math.Max(worst, rel); sum += rel; n++;
        }
        _out.WriteLine($"crn1 whole: {n} access units compared, worst {worst:0.0e+0}, mean {sum / Math.Max(1, n):0.0e+0}, errors {dec.Errors}");
        Assert.True(n > 600 && worst < 2e-2 && dec.Errors == 0);
    }
}
