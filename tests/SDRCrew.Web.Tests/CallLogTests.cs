using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests;

public class CallLogTests
{
    private static readonly DateTime T = new(2026, 11, 29, 14, 15, 0);

    [Fact]
    public void Dmr_name_carries_talkgroup_radio_colour_code_slot_and_callsign()
    {
        Assert.Equal("DMR_TG222_RID2229545_CC1_TS2_IU2PYG_20261129_141500", CallLog.DmrBase(T, "222", "2229545", "1", "2", "IU2PYG"));
        Assert.Equal("DMR_TG9_RID1_20261129_141500", CallLog.DmrBase(T, "9", "1", "", "", ""));
    }

    [Fact]
    public void Tetra_name_carries_network_and_addresses()
    {
        Assert.Equal("TETRA_MCC222_MNC1_SSI1001-1002_20261129_141500", CallLog.TetraBase(T, 222, 1, new long[] { 1001, 1002, 1001 }));
        Assert.Equal("TETRA_20261129_141500", CallLog.TetraBase(T, 0, 0, Array.Empty<long>()));
    }

    [Fact]
    public void Names_never_hold_characters_a_file_cannot_have()
    {
        var n = CallLog.DmrBase(T, "a/b", "c:d", "", "", "X*Y?");
        Assert.DoesNotContain(n, c => Path.GetInvalidFileNameChars().Contains(c));
    }

    [Fact]
    public void Existing_file_gets_a_counter_and_the_log_gets_a_header_once()
    {
        var dir = Path.Combine(Path.GetTempPath(), "calllog_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "a.wav"), "x");
            Assert.EndsWith("a_2.wav", CallLog.UniquePath(dir, "a", "wav"));
            CallLog.AppendActivity(dir, "DMR", T, "H", CallLog.ActivityLine(T, 12.4, "222", "x\ty"));
            CallLog.AppendActivity(dir, "DMR", T, "H", CallLog.ActivityLine(T, 3, "9"));
            var lines = File.ReadAllLines(Path.Combine(dir, "SDRCrew_DMR_activity_20261129.txt"));
            Assert.Equal(new[] { "H", "2026-11-29 14:15:00\t222\tx y\t12 s", "2026-11-29 14:15:00\t9\t3 s" }, lines);
        }
        finally { Directory.Delete(dir, true); }
    }
}
