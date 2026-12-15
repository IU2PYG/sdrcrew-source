using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests;

public class TetraPersonalListTests
{
    [Fact]
    public void Parse_reads_ssi_and_network_and_skips_junk()
    {
        var e = TetraPersonalList.Parse(new[]
        {
            "# comment", "", "ssi,1234,Pattuglia 1", "gssi,99,Gruppo, con virgola",
            "network,222,1,Rete Test", "network,abc,1,Bad", "ssi,xx,Bad", "ssi,5",
        });
        Assert.Equal(3, e.Count);
        Assert.Equal(new TetraPersonalList.Entry("issi", 1234, 0, "Pattuglia 1"), e[0]);
        Assert.Equal("Gruppo, con virgola", e[1].Name);
        Assert.Equal("gssi", e[1].Kind);
        Assert.Equal(new TetraPersonalList.Entry("network", 222, 1, "Rete Test"), e[2]);
    }

    [Fact]
    public void Parse_reads_icon_rules()
    {
        var e = TetraPersonalList.Parse(new[] { "icon,118,🚑", "icon,12x,bad", "icon,1230808,🚓" });
        Assert.Equal(2, e.Count);
        Assert.Equal(new TetraPersonalList.Entry("icon", 0, 0, "🚑", "118"), e[0]);
        Assert.True(TetraPersonalList.IconCatalog.Length >= 30);
    }
}
