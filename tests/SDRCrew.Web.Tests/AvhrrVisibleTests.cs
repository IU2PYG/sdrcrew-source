using System;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class AvhrrVisibleTests
{
    [Fact]
    public void The_two_gain_lines_meet_at_the_break_for_every_coefficient_set()
    {
        // a coefficient typed wrongly would leave a step in the picture at the break count: the two lines must give the same albedo there
        foreach (var (scid, set) in AvhrrVisible.Sets)
            foreach (var (name, g) in new[] { ("ch1", set.Ch1), ("ch2", set.Ch2), ("ch3a", set.Ch3A) })
                Assert.True(g.Mismatch < 0.8, $"{set.Name} {name}: lines differ by {g.Mismatch:0.00} albedo points at count {g.Break}");
    }

    [Fact]
    public void Albedo_is_zero_at_the_dark_count_and_rises_with_counts()
    {
        var g = AvhrrVisible.Sets[11].Ch1;
        Assert.Equal(0, g.Albedo(30)); Assert.InRange(g.Albedo(40), 0, 0.2);                 // the dark count of Metop-B channel 1 is about 39.4
        Assert.InRange(g.Albedo(500), 25, 28); Assert.InRange(g.Albedo(1000), 110, 114);        // full scale a little above 100 %
        double prev = -1; for (var c = 0; c <= 1023; c += 7) { var a = g.Albedo(c); Assert.True(a >= prev - 1e-9); prev = a; }
    }

    [Fact]
    public void Sun_overhead_at_the_equinox_noon_and_below_the_horizon_at_midnight()
    {
        var noon = new DateTime(2024, 3, 20, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(AvhrrVisible.CosZenith(noon, 0, 0) > 0.99);                                  // equator, Greenwich, noon
        Assert.True(AvhrrVisible.CosZenith(noon, 0, 180) < -0.99);                               // the other side of the Earth
        Assert.InRange(AvhrrVisible.CosZenith(noon, 45, 0), 0.69, 0.72);                         // 45 degrees north at the equinox: cos(45)
        Assert.True(AvhrrVisible.CosZenith(new DateTime(2024, 3, 20, 6, 0, 0, DateTimeKind.Utc), 0, 90) > 0.99);   // solar noon is 6 h earlier at 90 E
        // June solstice: the Sun is overhead at the Tropic of Cancer at local noon
        Assert.True(AvhrrVisible.CosZenith(new DateTime(2024, 6, 20, 12, 0, 0, DateTimeKind.Utc), 23.4, 0) > 0.99);
    }

    [Fact]
    public void Earth_sun_distance_follows_the_seasons()
    {
        var jan = AvhrrVisible.Sun(new DateTime(2024, 1, 3, 12, 0, 0, DateTimeKind.Utc)).DistanceAu; var jul = AvhrrVisible.Sun(new DateTime(2024, 7, 5, 12, 0, 0, DateTimeKind.Utc)).DistanceAu;
        Assert.InRange(jan, 0.982, 0.985); Assert.InRange(jul, 1.015, 1.018);
    }

    /// <summary>A real Metop-B daytime pass (Sat Archive, research_notes/samples/avhrr, git-ignored): the albedo of ocean, land and cloud must come out in believable ranges.</summary>
    [Fact]
    public void Real_metop_b_pass_gives_believable_albedo()
    {
        var dir = AppContext.BaseDirectory; string? path = null;
        for (var i = 0; i < 8 && dir != null; i++, dir = System.IO.Path.GetDirectoryName(dir)) { var p = System.IO.Path.Combine(dir, "research_notes", "samples", "avhrr", "metop_ahrpt.cadu"); if (System.IO.File.Exists(p)) { path = p; break; } }
        if (path == null) return;
        System.Collections.Generic.IEnumerable<byte[]> Frames()
        {
            using var f = System.IO.File.OpenRead(path); var buf = new byte[1024];
            while (f.Read(buf, 0, 1024) == 1024) { if (buf[0] != 0x1A || buf[1] != 0xCF || buf[2] != 0xFC || buf[3] != 0x1D) continue; yield return buf.AsSpan(4, 892).ToArray(); }
        }
        var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "avhrr_vis_" + Guid.NewGuid().ToString("N")); System.IO.Directory.CreateDirectory(tmp);
        try
        {
            System.Collections.Generic.IReadOnlyList<AvhrrLine>? lines = null;
            AhrptNative.Assemble(Frames(), tmp, null, l => lines = l);
            Assert.NotNull(lines); Assert.True(lines!.Count > 4000);
            var files = AvhrrVisible.Write(lines, tmp, null);
            Assert.Equal(3, files.Count(f => f.EndsWith("_albedo.png")));
            var txt = System.IO.File.ReadAllText(System.IO.Path.Combine(tmp, "avhrr_albedo.txt"));
            var l1 = txt.Split('\n').First(x => x.StartsWith("ch1")); var vals = System.Text.RegularExpressions.Regex.Matches(l1, @"\d+,\d|\d+\.\d").Select(m => double.Parse(m.Value.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            // 5 %, 50 %, 95 %, maximum: dark ocean at the bottom, bright cloud and snow at the top, nothing absurd above full scale
            Assert.InRange(vals[0], 1, 8); Assert.InRange(vals[1], 8, 30); Assert.InRange(vals[2], 25, 70); Assert.True(vals[3] < 125, txt);
        }
        finally { try { System.IO.Directory.Delete(tmp, true); } catch { } }
    }
}
