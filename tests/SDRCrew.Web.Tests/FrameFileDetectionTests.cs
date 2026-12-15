using System;
using System.IO;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class FrameFileDetectionTests
{
    [Fact]
    public void Frame_files_are_told_from_baseband_by_marker_and_extension()
    {
        var d = Path.Combine(Path.GetTempPath(), "ffd_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d);
        try
        {
            var asm = Path.Combine(d, "a.frm"); var b = new byte[4096]; b[0] = 0x1A; b[1] = 0xCF; b[2] = 0xFC; b[3] = 0x1D; File.WriteAllBytes(asm, b);
            var iq = Path.Combine(d, "b.bin"); File.WriteAllBytes(iq, new byte[4096]);
            var wrongExt = Path.Combine(d, "c.wav"); File.WriteAllBytes(wrongExt, b);
            Assert.True(SatelliteEngine.LooksLikeFrameFile(asm)); Assert.False(SatelliteEngine.LooksLikeFrameFile(iq));
            Assert.False(SatelliteEngine.LooksLikeFrameFile(wrongExt)); Assert.False(SatelliteEngine.LooksLikeFrameFile(Path.Combine(d, "none.cadu")));
        }
        finally { Directory.Delete(d, true); }
    }
}
