using SDRCrew.Web.Services.Modes;
using Xunit;

namespace SDRCrew.Web.Tests;

public class FldigiFallbackTests
{
    // fldigi is no longer shipped: every mode in its catalogue must be served by a native decoder
    [Fact]
    public void EveryFldigiModeHasANativeDecoder()
    {
        var missing = new List<string>();
        foreach (var m in FldigiDecoder.Modes)
        {
            using var d = ModeCatalog.Create(m.Id);
            if (d == null) missing.Add(m.Id);
        }
        Assert.True(missing.Count == 0, "still on fldigi: " + string.Join(", ", missing));
    }
}
