using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class MsgSeviriTests
{
    private readonly ITestOutputHelper _out; public MsgSeviriTests(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void Ten_bit_words_unpack_four_in_five_bytes()
    {
        // 0x3FF, 0x000, 0x155, 0x2AA packed MSB first: 1111111111 0000000000 0101010101 1010101010
        var bits = "1111111111000000000001010101011010101010"; var b = new byte[5];
        for (var i = 0; i < 40; i++) if (bits[i] == '1') b[i / 8] |= (byte)(0x80 >> (i % 8));
        var d = new ushort[4]; MsgSeviri.Unpack10(b, 0, 4, d, 0);
        Assert.Equal(new ushort[] { 0x3FF, 0x000, 0x155, 0x2AA }, d);
    }

    [Fact]
    public void Looks_refuses_other_files()
    {
        var p = Path.Combine(Path.GetTempPath(), "msg_not_" + Guid.NewGuid().ToString("N") + ".bin"); File.WriteAllBytes(p, new byte[MsgSeviri.FrameBytes * 200]);
        try { Assert.False(MsgSeviri.Looks(p)); } finally { File.Delete(p); }
    }

    /// <summary>A real Meteosat-9 recording (Sat Archive, receiver Digitelektro; research_notes/samples/msg, git-ignored): the pictures of the first 1500 rotations.</summary>
    [Fact]
    public void Real_meteosat_9_recording_gives_pictures()
    {
        var dir = AppContext.BaseDirectory; string? path = null;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "msg", "Meteosat9-07-22-112947-115427.cadu"); if (File.Exists(p)) { path = p; break; } }
        if (path == null) return;
        Assert.True(MsgSeviri.Looks(path));
        var tmp = Path.Combine(Path.GetTempPath(), "msg_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
        try
        {
            var r = MsgSeviri.Decode(path, tmp, 0, 1500, hrv: false, log: m => _out.WriteLine(m));
            _out.WriteLine($"frames {r.Frames} packets {r.Packets} lost {r.Lost} rotations {r.Rotations} scid {r.Scid}");
            var keep = Path.Combine(Path.GetDirectoryName(path)!, "out"); Directory.CreateDirectory(keep);
            foreach (var im in r.Images) File.Copy(im, Path.Combine(keep, Path.GetFileName(im)), true);
            Assert.Equal(322, r.Scid); Assert.Equal(38932, r.Packets); Assert.Equal(0, r.Lost); Assert.Equal(1500, r.Rotations); Assert.Equal(13, r.Images.Count);   // 11 channels + 2 colour composites
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }
}
