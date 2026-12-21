using System;
using System.Linq;
using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests;

public class FusionRepeaterDirectoryTests
{
    private const string Sample = """
    [
      {"id":1,"callsign":"IR1DH","latitude":44.9,"longitude":8.3,"city":"Montaldo Scarampi (AT)","group":"ik2ane","mode":"YSF","encode":"67.0","frequency":145287000,"offset":-600000,"description":"x","operational":1},
      {"id":2,"callsign":"IR1G","city":"Arona (NO)","group":"ik2ane","mode":"YSF/FM ","encode":"","frequency":145700000,"offset":-600000,"operational":1},
      {"id":3,"callsign":"KC1NOC","city":"Sherman, ME","group":"","mode":"YSF/FM","frequency":443200000,"offset":5000000,"operational":0},
      {"id":4,"callsign":"IW2XYZ","city":"Milano","group":"","mode":"FM","frequency":145600000,"offset":-600000,"description":"Ponte con WIRES-X","operational":1},
      {"id":5,"callsign":"DB0AAA","city":"Berlin","group":"","mode":"DMR","frequency":439000000,"offset":-7600000,"operational":1},
      {"id":6,"callsign":"IR1DH","city":"dup","group":"","mode":"YSF","frequency":145287000,"offset":-600000,"operational":1}
    ]
    """;

    [Fact]
    public void KeepsOnlyFusionRepeatersOnTheAir_WithoutDuplicates()
    {
        var list = FusionRepeaterDirectory.ParseHearham(Sample);
        Assert.Equal(new[] { "IR1DH", "IR1G", "IW2XYZ" }, list.Select(r => r.Callsign).OrderBy(c => c).ToArray());
    }

    [Fact]
    public void ItalianListEntriesGetItalyAndTheSourceCredit()
    {
        var r = FusionRepeaterDirectory.ParseHearham(Sample).First(x => x.Callsign == "IR1DH");
        Assert.Equal(145_287_000, r.FrequencyHz);
        Assert.Equal(-600_000, r.OffsetHz);
        Assert.Equal("IK2ANE", r.Source);
        Assert.Equal(67.0, r.ToneHz);
        Assert.Equal("Italy", r.Country);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("", 0)]
    [InlineData("-600 kHz", -600_000)]
    [InlineData("+5.0 MHz", 5_000_000)]
    [InlineData("+5.0MHz", 5_000_000)]
    [InlineData("-7.6 MHz", -7_600_000)]
    [InlineData("+1.6 MHz", 1_600_000)]
    public void ShiftTextBecomesHertz(string text, long hz) => Assert.Equal(hz, FusionRepeaterDirectory.ParseShift(text));

    // IK2ANE's real list (13/12/2026), kept with the other sample recordings (not published): the hotspot of a friend of Juri,
    // IW9HMQ at Gravina di Catania, is in it as a WIRES-X C4FM hotspot on 144.8625 MHz.
    [Fact]
    public void Ik2aneExcelList_IsReadWithItsC4fmHotspotsAndNodes()
    {
        string? path = null;
        for (var dir = AppContext.BaseDirectory; dir != null && path == null; dir = System.IO.Path.GetDirectoryName(dir))
        {
            var p = System.IO.Path.Combine(dir, "research_notes", "samples", "ik2ane", "pontixls_2026-12-13.xls");
            if (System.IO.File.Exists(p)) path = p;
        }
        if (path == null) return; // sample not present on this machine
        var list = FusionRepeaterDirectory.ParseIk2ane(System.IO.File.ReadAllBytes(path));
        Assert.InRange(list.Count, 200, 400);
        var r = Assert.Single(list, x => x.Callsign == "IW9HMQ");
        Assert.Equal(144_862_500, r.FrequencyHz);
        Assert.Equal(0, r.OffsetHz);
        Assert.Equal("Gravina di Catania (CT)", r.City);
        Assert.Equal("WIRES-X", r.Network);
        Assert.Equal("Italy", r.Country);
        // a repeater with shift, tone and a node number
        var rep = list.First(x => x.Node.Length > 0 && x.OffsetHz != 0);
        Assert.True(rep.FrequencyHz > 100_000_000);
        Assert.Contains(list, x => x.OffsetHz == 5_000_000);
    }
}
