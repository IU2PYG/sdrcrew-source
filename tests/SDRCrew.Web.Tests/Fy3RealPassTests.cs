using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>Real FengYun-3 AHRPT frames (Sat Archive, CC BY-SA 4.0, receiver DD1US; research_notes/samples/fy3, git-ignored): the VIRR pictures must come out.</summary>
public class Fy3RealPassTests
{
    private readonly ITestOutputHelper _out; public Fy3RealPassTests(ITestOutputHelper o) { _out = o; }

    private static string? Sample(string name)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "fy3", name); if (File.Exists(p)) return p; }
        return null;
    }

    private static IEnumerable<byte[]> Frames(string path)
    {
        using var f = File.OpenRead(path); var buf = new byte[1024];
        while (f.Read(buf, 0, 1024) == 1024) { if (buf[0] != 0x1A || buf[1] != 0xCF || buf[2] != 0xFC || buf[3] != 0x1D) continue; yield return buf.AsSpan(4, 892).ToArray(); }
    }

    [Theory]
    [InlineData("FY3B_2018-03-23_111513.cadu", 1138)]
    [InlineData("FY3C_2018-03-17_092101.cadu", 4854)]
    public void Virr_pictures_from_a_real_pass(string file, int lines)
    {
        var path = Sample(file); if (path == null) return;
        var tmp = Path.Combine(Path.GetTempPath(), "fy3_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
        try
        {
            var r = Fy3Virr.Assemble(Frames(path), tmp, m => _out.WriteLine(m));
            _out.WriteLine($"{file}: {r.Vcdus} VCDU, {r.Lines} lines, {r.Images.Count} pictures");
            var keep = Path.Combine(Path.GetDirectoryName(path)!, "out_" + Path.GetFileNameWithoutExtension(file)); Directory.CreateDirectory(keep);
            foreach (var im in r.Images) File.Copy(im, Path.Combine(keep, Path.GetFileName(im)), true);
            Assert.Equal(lines, r.Lines); Assert.Equal(10, r.Images.Count);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }
}
