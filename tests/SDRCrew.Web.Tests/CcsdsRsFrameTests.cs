using System;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class CcsdsRsFrameTests
{
    private static byte[] Wire(byte[] data223, bool dual, int errors, int seed)
    {
        var rs = new Ccsds.ReedSolomon(); var cw = dual ? rs.ToDual(rs.Encode(rs.ToConventional(data223))) : rs.Encode(data223);   // dual basis: the data bytes on the wire are the dual form of the conventional ones
        var pn = SatBits.CcsdsPn(255); var w = new byte[255]; for (var i = 0; i < 255; i++) w[i] = (byte)(cw[i] ^ pn[i]);
        var r = new Random(seed); for (var e = 0; e < errors; e++) w[r.Next(255)] ^= (byte)(1 + r.Next(255));
        return w;
    }

    [Theory]
    [InlineData(false, 0)] [InlineData(false, 12)] [InlineData(true, 0)] [InlineData(true, 10)]
    public void Frame_is_recovered_in_both_bases(bool dual, int errors)
    {
        var d = new byte[223]; new Random(3).NextBytes(d);
        Assert.Equal(d, SatFrames.CcsdsRsFrame(Wire(d, dual, errors, 9)));
    }

    [Fact]
    public void Too_many_errors_give_null_and_framer_finds_the_frame_after_the_marker()
    {
        var d = new byte[223]; new Random(4).NextBytes(d);
        Assert.Null(SatFrames.CcsdsRsFrame(Wire(d, false, 40, 1)));
        var fmt = Array.Find(SatFrames.Formats, x => x.Name.StartsWith("CCSDS RS"))!; byte[]? got = null;
        var fr = new SyncFramer(fmt.Sync, fmt.SyncBits, fmt.MaxErrors, fmt.TakeBytes, fmt.Decode) { OnFrame = f => got = f };
        var wire = Wire(d, true, 6, 2); var all = new byte[40 + 4 + 255 + 8]; new Random(8).NextBytes(all.AsSpan(0, 40));
        all[40] = 0x1A; all[41] = 0xCF; all[42] = 0xFC; all[43] = 0x1D; Array.Copy(wire, 0, all, 44, 255);
        foreach (var b in all) for (var k = 7; k >= 0; k--) fr.PushBit((b >> k & 1) != 0);
        Assert.Equal(d, got);
    }
}
