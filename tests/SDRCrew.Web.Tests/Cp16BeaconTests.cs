using System;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class Cp16BeaconTests
{
    // A real CP16 (SAL-E) frame received through the SatNOGS network on 2026-12-11 (239 bytes: AX.25 + IPv4/UDP + 194-byte block).
    private const string Frame = "9c6c86a040400296966c9092a80d03cc450000df000040000111848681419345e0000001c350000200cbaa7101c2c0c730859468086d0000000055ff87001dffa58801870060ffe21cff88050000ea1cff1dff1dff94000007f36f000000b70004c7c2007daff701666571397f000007cc0000002c00006c10000eb800000425f00004b0980039948001e4750891130000069a001f001300122c684c8ec8d000000000016300000000000000024e36435020203100000000000000000000000000000000000000000000000000000000003800000000000000ffff00000000000000000002fc09f701e3f9fb000001";

    private static byte[] Bytes(string hex) => Enumerable.Range(0, hex.Length / 2).Select(i => Convert.ToByte(hex.Substring(2 * i, 2), 16)).ToArray();

    [Fact]
    public void Real_frame_is_decoded_to_the_known_values()
    {
        var text = string.Join("\n", SatBinaryBeacons.Describe(Bytes(Frame)));
        Assert.Contains("CP16", text);
        Assert.Contains("11368", text);                  // beacon counter
        Assert.Contains("N6CP", text);                   // the team's ground station, heard by the satellite
        Assert.Contains("521071 / 183 / 313282 / 8237047", text);   // CPU times
    }

    [Fact]
    public void A_truncated_frame_gives_no_lines() => Assert.Empty(SatBinaryBeacons.Describe(Bytes(Frame)[..120]));
}
